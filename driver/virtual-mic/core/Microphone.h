// SPDX-License-Identifier: MS-PL
#pragma once

#ifdef _KERNEL_MODE
// The WDK kernel CRT has no stdint.h. The Visual Studio one conflicts with it.
typedef short int16_t;
typedef unsigned int uint32_t;
typedef unsigned long long uint64_t;
#ifndef UINT32_MAX
#define UINT32_MAX 0xffffffffu
#endif
static_assert(sizeof(int16_t) == 2 && sizeof(uint32_t) == 4 && sizeof(uint64_t) == 8, "integer widths");
#else
#include <stdint.h>
#endif

namespace hwmic {

// M1 wire format on little-endian Windows. Use copies even for unaligned buffers.
constexpr uint32_t DeviceType = 0x8A5D;
constexpr uint32_t Connect = 0x8A5DA004;
constexpr uint32_t QueryStatus = 0x8A5D6008;
constexpr uint32_t Write = 0x8A5DA00C;
constexpr uint32_t Capacity = 9600;
constexpr uint32_t MaxWrite = 4800;
constexpr uint32_t SampleRate = 48000;

struct ConnectRequest {
    uint32_t size, version, sampleRate, channels, bitsPerSample, reserved;
};

struct WriteHeader {
    uint32_t size, frameCount, captureGeneration;
};

struct Status {
    uint32_t size, version, capturing, captureGeneration;
    uint32_t queuedFrames, capacityFrames, acceptedFrames, reserved;
    uint64_t consumedFrames, silenceFrames, overrunFrames;
};

static_assert(sizeof(ConnectRequest) == 24 && sizeof(WriteHeader) == 12 &&
              sizeof(Status) == 56, "M1 wire layout");

// The WDK adapter maps these names to the corresponding STATUS_* codes.
enum class Result {
    Success, ObjectNameNotFound, DeviceRemoved, AccessDenied, InvalidParameter,
    SharingViolation, InvalidDeviceState, InvalidDeviceRequest, BufferTooSmall,
    InvalidBufferSize, RevisionMismatch, NotSupported, DeviceNotReady
};

struct File {
    const void* object; // FILE_OBJECT, never dereferenced
    uint64_t epoch;     // retain in the file context through cleanup
};

constexpr uint32_t nextGeneration(uint32_t current)
{
    return current == UINT32_MAX ? 1 : current + 1;
}

// One zero-initialized, nonpaged instance per device, never on the kernel stack.
// Caller holds the queue lock across each operation, including reply construction.
// Complete IRPs after unlocking. Close has no state transition, only cleanup does.
class Microphone {
public:
    void startDevice();
    void removeDevice();
    uint64_t activeEpoch() const { return active_ ? epoch_ : 0; }
    Result open(File& file, bool hasSuffix, uint32_t desiredAccess, uint32_t share);
    void cleanup(const File& file);

    // METHOD_BUFFERED: buffer spans max(inputBytes, outputBytes).
    Result control(const File& file, uint32_t code, void* buffer,
                   uint32_t inputBytes, uint32_t outputBytes, uint32_t& returned);

private:
    friend class Capture;
    void clearQueue();
    uint32_t enqueue(const unsigned char* samples, uint32_t count);
    void consume(int16_t* destination, uint64_t frames);

    uint64_t epoch_ = 0;
    const void* owner_ = nullptr;
    bool active_ = false;
    bool connected_ = false;
    bool running_ = false;
    bool counting_ = false;
    uint32_t generation_ = 0;
    uint32_t head_ = 0;
    uint32_t queued_ = 0;
    int16_t queue_[Capacity]{};
    uint64_t consumed_ = 0;
    uint64_t silence_ = 0;
    uint64_t overrun_ = 0;
    uint64_t connection_ = 0;
};

struct Layout {
    uint32_t frames;
    uint32_t packetFrames; // zero for streams without notifications
};

Layout bufferLayout(uint32_t requestedBytes, bool notify, uint32_t notifications);

// One Capture per WaveRT stream. Caller holds position lock BEFORE queue lock.
// Bind the allocated, nonpaged DMA ring before RUN. Stop before freeing it.
// Times are monotonic 100 ns ticks. Pause also handles RUN -> ACQUIRE.
class Capture {
public:
    bool bind(const Microphone& mic, int16_t* ring, Layout layout);
    bool run(Microphone& mic, uint64_t now);
    void update(Microphone& mic, uint64_t now);
    void pause(Microphone& mic, uint64_t now);
    void stop(Microphone& mic, uint64_t now);
    Result readPacket(Microphone& mic, uint64_t& number);
    bool takeNotification(const Microphone& mic);

    uint64_t written() const { return written_; }
    uint32_t position() const { return ring_ ? static_cast<uint32_t>(written_ % layout_.frames) : 0; }
    uint64_t completed() const { return completed_; }
    uint64_t packetTime() const { return packetTime_; } // first sample of latest complete packet

private:
    void fill(Microphone& mic, uint64_t frames);
    void silencePending();

    uint64_t epoch_ = 0;
    int16_t* ring_ = nullptr;
    Layout layout_{};
    bool running_ = false;
    uint64_t lastTime_ = 0;
    uint32_t fraction_ = 0;
    uint64_t written_ = 0;
    uint64_t completed_ = 0;
    uint64_t packetTime_ = 0;
    uint64_t partialTime_ = 0;
    uint64_t next_ = 0;
    uint64_t notified_ = 0;
    uint64_t connection_ = 0;
    uint64_t countedPending_ = 0;
    bool latestCounted_ = false;
};

} // namespace hwmic
