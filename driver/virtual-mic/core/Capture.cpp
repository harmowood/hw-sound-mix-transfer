// SPDX-License-Identifier: MS-PL
#include "Microphone.h"
#include <string.h>

namespace hwmic {

Layout bufferLayout(uint32_t requestedBytes, bool notify, uint32_t notifications)
{
    const uint32_t frames = requestedBytes / 2;
    if (!notify) return {frames, 0};
    if (!notifications || notifications > frames) return {};
    const uint32_t packet = frames / notifications;
    return {packet * notifications, packet};
}

bool Capture::bind(const Microphone& mic, int16_t* ring, Layout layout)
{
    if (!mic.active_ || running_ || !ring || !layout.frames ||
        layout.frames > UINT32_MAX / 2 ||
        (layout.packetFrames && layout.frames % layout.packetFrames)) return false;
    *this = Capture{};
    epoch_ = mic.epoch_;
    ring_ = ring;
    layout_ = layout;
    memset(ring_, 0, layout_.frames * sizeof(int16_t));
    return true;
}

bool Capture::run(Microphone& mic, uint64_t now)
{
    if (!ring_ || !mic.active_ || epoch_ != mic.epoch_) return false;
    if (running_) return true;
    if (mic.running_) return false;
    mic.clearQueue();
    mic.generation_ = nextGeneration(mic.generation_);
    lastTime_ = now;
    running_ = mic.running_ = true;
    return true;
}

void Capture::fill(Microphone& mic, uint64_t frames)
{
    // Bound work to one ring even after a very long delay.
    const uint32_t length = layout_.frames;
    if (frames > length) {
        const uint64_t skipped = frames - length;
        mic.consume(nullptr, skipped);
        written_ += skipped;
        frames = length;
    }
    const uint32_t offset = position();
    const uint32_t count = static_cast<uint32_t>(frames);
    const uint32_t first = count < length - offset ? count : length - offset;
    mic.consume(ring_ + offset, first);
    if (count > first) mic.consume(ring_, count - first);
    written_ += count;
}

void Capture::update(Microphone& mic, uint64_t now)
{
    if (!running_ || !mic.active_ || epoch_ != mic.epoch_ || now <= lastTime_) return;
    const uint64_t elapsed = now - lastTime_;
    lastTime_ = now;

    // 48000 / 10000000 = 3 / 625. Split before multiplying to avoid overflow.
    const uint32_t scaled = static_cast<uint32_t>(elapsed % 625) * 3 + fraction_;
    fraction_ = scaled % 625;
    const uint64_t frames = (elapsed / 625) * 3 + scaled / 625;
    if (!frames) return;
    const uint64_t previous = written_;
    fill(mic, frames);
    if (!layout_.packetFrames) return;

    // Only convert the distance to the latest packet (at most two packets).
    // A partial packet may have started before a pause, so keep its timestamp.
    const uint32_t packet = layout_.packetFrames;
    const uint64_t done = written_ / packet;
    const uint64_t tail = written_ % packet;
    if (done > completed_) {
        packetTime_ = (done - 1) * packet < previous
            ? partialTime_ : now - ((tail + packet) * 625 + fraction_) / 3;
        // Eligibility belongs to the instant of completion. A first WRITE,
        // pause or reconnect can occur between updates and GetReadPacket.
        if (connection_ != mic.connection_) {
            connection_ = mic.connection_;
            countedPending_ = 0;
        }
        latestCounted_ = mic.counting_;
        if (latestCounted_) countedPending_ += done - completed_;
        completed_ = done;
    }
    if (tail && tail <= frames)
        partialTime_ = now - (tail * 625 + fraction_) / 3;
}

void Capture::silencePending()
{
    const uint32_t length = layout_.frames;
    const uint32_t packet = layout_.packetFrames;
    if (!packet || written_ - next_ * packet >= length) {
        memset(ring_, 0, length * sizeof(int16_t));
        return;
    }
    // Preserve delivered packets. Clear unreported packets and the whole
    // partially written packet, even across the end of the ring.
    const uint32_t offset = static_cast<uint32_t>((next_ * packet) % length);
    const uint64_t end = completed_ + (written_ % packet != 0 ? 1u : 0u);
    const uint32_t count = static_cast<uint32_t>((end - next_) * packet);
    const uint32_t first = count < length - offset ? count : length - offset;
    if (first) memset(ring_ + offset, 0, first * sizeof(int16_t));
    if (count > first) memset(ring_, 0, (count - first) * sizeof(int16_t));
}

void Capture::pause(Microphone& mic, uint64_t now)
{
    if (!running_) return;
    update(mic, now);
    running_ = false;
    if (epoch_ == mic.epoch_) {
        mic.running_ = false;
        mic.clearQueue();
    }
    silencePending();
}

void Capture::stop(Microphone& mic, uint64_t now)
{
    pause(mic, now);
    countedPending_ = 0;
    latestCounted_ = false;
    if (ring_) memset(ring_, 0, layout_.frames * sizeof(int16_t));
    written_ = completed_ = next_ = notified_ = lastTime_ = 0;
    packetTime_ = partialTime_ = 0;
    fraction_ = 0;
}

bool Capture::takeNotification(const Microphone& mic)
{
    if (!mic.active_ || epoch_ != mic.epoch_ || !running_ || completed_ == notified_) return false;
    notified_ = completed_;
    return true;
}

Result Capture::readPacket(Microphone& mic, uint64_t& number)
{
    if (!mic.active_ || epoch_ != mic.epoch_) return Result::DeviceRemoved;
    if (!layout_.packetFrames) return Result::NotSupported;
    if (completed_ <= next_) return Result::DeviceNotReady;

    number = completed_ - 1;
    next_ = completed_;
    // The latest packet is returned, not skipped.
    if (connection_ == mic.connection_) {
        const uint64_t missed = countedPending_ - (latestCounted_ ? 1u : 0u);
        mic.overrun_ += missed * layout_.packetFrames;
    }
    countedPending_ = 0;
    latestCounted_ = false;
    return Result::Success;
}

} // namespace hwmic
