// SPDX-License-Identifier: MS-PL
#include "Microphone.h"
#include <string.h>

namespace hwmic {

void Microphone::clearQueue()
{
    head_ = queued_ = 0;
    counting_ = false;
}

void Microphone::startDevice()
{
    if (!active_) {
        ++epoch_;
        active_ = true;
    }
}

void Microphone::removeDevice()
{
    active_ = connected_ = running_ = false;
    owner_ = nullptr;
    clearQueue();
}

Result Microphone::open(File& file, bool hasSuffix, uint32_t desiredAccess, uint32_t share)
{
    constexpr uint32_t readWrite = 3; // FILE_READ_DATA | FILE_WRITE_DATA
    if (hasSuffix) return Result::ObjectNameNotFound;
    if (!active_) return Result::DeviceRemoved;
    if ((desiredAccess & readWrite) != readWrite) return Result::AccessDenied;
    if (share != 0 || !file.object) return Result::InvalidParameter;
    if (owner_) return Result::SharingViolation;
    file.epoch = epoch_;
    owner_ = file.object;
    return Result::Success;
}

void Microphone::cleanup(const File& file)
{
    if (file.epoch == epoch_ && file.object == owner_) {
        owner_ = nullptr;
        connected_ = false;
        clearQueue();
    }
}

static Result validateConnect(const void* buffer, uint32_t bytes)
{
    ConnectRequest request;
    if (bytes != sizeof(request)) return Result::InvalidBufferSize;
    memcpy(&request, buffer, sizeof(request));
    if (request.size != sizeof(request)) return Result::InvalidBufferSize;
    if (request.version != 1) return Result::RevisionMismatch;
    if (request.sampleRate != SampleRate || request.channels != 1 ||
        request.bitsPerSample != 16) return Result::NotSupported;
    if (request.reserved != 0) return Result::InvalidParameter;
    return Result::Success;
}

Result Microphone::control(const File& file, uint32_t code, void* buffer,
                           uint32_t inputBytes, uint32_t outputBytes, uint32_t& returned)
{
    returned = 0;
    if (!active_ || (file.epoch && file.epoch != epoch_)) return Result::DeviceRemoved;
    if (!file.epoch || !owner_ || file.object != owner_) return Result::InvalidDeviceState;
    if (code != Connect && code != QueryStatus && code != Write)
        return Result::InvalidDeviceRequest;
    if (outputBytes < sizeof(Status)) return Result::BufferTooSmall;
    if (!buffer) return Result::InvalidParameter;

    uint32_t accepted = 0;
    if (code == Connect) {
        const Result result = validateConnect(buffer, inputBytes);
        if (result != Result::Success) return result;
        if (connected_) return Result::InvalidDeviceState;
        connected_ = true;
        clearQueue();
        ++connection_;
        consumed_ = silence_ = overrun_ = 0;
    } else {
        if (!connected_) return Result::InvalidDeviceState;
        if (code == QueryStatus) {
            if (inputBytes != 0) return Result::InvalidBufferSize;
        } else {
            WriteHeader header;
            if (inputBytes < sizeof(header)) return Result::InvalidBufferSize;
            memcpy(&header, buffer, sizeof(header));
            if (header.size != sizeof(header)) return Result::InvalidBufferSize;
            if (header.frameCount == 0 || header.frameCount > MaxWrite)
                return Result::InvalidParameter;
            if (inputBytes != sizeof(header) + header.frameCount * sizeof(int16_t))
                return Result::InvalidBufferSize;
            if (running_ && header.captureGeneration == generation_) {
                accepted = enqueue(static_cast<const unsigned char*>(buffer) + sizeof(header),
                                   header.frameCount);
                if (accepted) counting_ = true;
            }
        }
    }

    // Only now may the reply overwrite the header and PCM bytes.
    const Status reply{sizeof(Status), 1, running_ ? 1u : 0u, generation_,
                       queued_, Capacity, accepted, 0, consumed_, silence_, overrun_};
    memcpy(buffer, &reply, sizeof(reply));
    returned = sizeof(reply);
    return Result::Success;
}

uint32_t Microphone::enqueue(const unsigned char* samples, uint32_t count)
{
    const uint32_t freeFrames = Capacity - queued_;
    const uint32_t accepted = count < freeFrames ? count : freeFrames;
    const uint32_t tail = (head_ + queued_) % Capacity;
    const uint32_t first = accepted < Capacity - tail ? accepted : Capacity - tail;
    if (first) memcpy(queue_ + tail, samples, first * sizeof(int16_t));
    if (accepted > first)
        memcpy(queue_, samples + first * sizeof(int16_t), (accepted - first) * sizeof(int16_t));
    queued_ += accepted;
    return accepted;
}

// A null destination advances past frames already overwritten by a later DMA lap.
void Microphone::consume(int16_t* destination, uint64_t frames)
{
    const uint32_t taken = frames < queued_ ? static_cast<uint32_t>(frames) : queued_;
    if (destination) {
        const uint32_t first = taken < Capacity - head_ ? taken : Capacity - head_;
        if (first) memcpy(destination, queue_ + head_, first * sizeof(int16_t));
        if (taken > first) memcpy(destination + first, queue_, (taken - first) * sizeof(int16_t));
        if (frames > taken)
            memset(destination + taken, 0, static_cast<size_t>(frames - taken) * sizeof(int16_t));
    }
    head_ = (head_ + taken) % Capacity;
    queued_ -= taken;
    consumed_ += taken;
    if (counting_) silence_ += frames - taken;
}

} // namespace hwmic
