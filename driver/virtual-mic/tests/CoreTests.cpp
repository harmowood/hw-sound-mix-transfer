// SPDX-License-Identifier: MS-PL
#include "../core/Microphone.h"
#include "../core/HardwareId.h"
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

using namespace hwmic;

static void check(bool passed, int line, const char* expression)
{
    if (!passed) {
        fprintf(stderr, "line %d: %s\n", line, expression);
        exit(1);
    }
}

#define CHECK(expr) check((expr), __LINE__, #expr)

static void wireLayout()
{
    CHECK(DeviceType == 0x8A5D);
    CHECK(Connect == 0x8A5DA004 && QueryStatus == 0x8A5D6008 && Write == 0x8A5DA00C);
    CHECK(sizeof(ConnectRequest) == 24 && sizeof(WriteHeader) == 12 && sizeof(Status) == 56);
    CHECK(offsetof(ConnectRequest, size) == 0);
    CHECK(offsetof(ConnectRequest, version) == 4);
    CHECK(offsetof(ConnectRequest, sampleRate) == 8);
    CHECK(offsetof(ConnectRequest, channels) == 12);
    CHECK(offsetof(ConnectRequest, bitsPerSample) == 16);
    CHECK(offsetof(ConnectRequest, reserved) == 20);
    CHECK(offsetof(WriteHeader, size) == 0);
    CHECK(offsetof(WriteHeader, frameCount) == 4);
    CHECK(offsetof(WriteHeader, captureGeneration) == 8);
    CHECK(offsetof(Status, size) == 0);
    CHECK(offsetof(Status, version) == 4);
    CHECK(offsetof(Status, capturing) == 8);
    CHECK(offsetof(Status, captureGeneration) == 12);
    CHECK(offsetof(Status, queuedFrames) == 16);
    CHECK(offsetof(Status, capacityFrames) == 20);
    CHECK(offsetof(Status, acceptedFrames) == 24);
    CHECK(offsetof(Status, reserved) == 28);
    CHECK(offsetof(Status, consumedFrames) == 32);
    CHECK(offsetof(Status, silenceFrames) == 40);
    CHECK(offsetof(Status, overrunFrames) == 48);
    CHECK(nextGeneration(UINT32_MAX - 1) == UINT32_MAX && nextGeneration(UINT32_MAX) == 1);
}

constexpr ConnectRequest format{24, 1, 48000, 1, 16, 0};

// Absolute time of the first tick at which n frames are complete.
static uint64_t ticks(uint64_t n) { return (n * 625 + 2) / 3; }

struct Fixture {
    Microphone mic;
    Capture stream;
    File file{&mic, 0};
    int16_t ring[9600];
    unsigned char storage[9615]{};
    unsigned char* buffer = storage + 1; // deliberately unaligned, input aliases output

    explicit Fixture(uint32_t frames = 9600, uint32_t packets = 0)
    {
        mic.startDevice();
        CHECK(mic.open(file, false, 3, 0) == Result::Success);
        memset(ring, 0x55, sizeof(ring));
        CHECK(stream.bind(mic, ring, bufferLayout(frames * 2, packets != 0, packets)));
        for (uint32_t i = 0; i < frames; ++i) CHECK(ring[i] == 0);
    }

    Status call(uint32_t code, uint32_t bytes, uint32_t out = 56)
    {
        uint32_t returned = 99;
        CHECK(mic.control(file, code, buffer, bytes, out, returned) == Result::Success);
        CHECK(returned == 56);
        Status s;
        memcpy(&s, buffer, sizeof(s));
        CHECK(s.size == 56 && s.version == 1 && s.capacityFrames == 9600 && s.reserved == 0);
        CHECK(code == Write || s.acceptedFrames == 0);
        return s;
    }

    Status status() { return call(QueryStatus, 0); }

    Status connect()
    {
        memcpy(buffer, &format, sizeof(format));
        return call(Connect, 24);
    }

    void start()
    {
        connect();
        CHECK(stream.run(mic, 0));
    }

    Status send(uint32_t count, int16_t base, uint32_t generation = 1)
    {
        CHECK(count <= 4800);
        const WriteHeader header{12, count, generation};
        memcpy(buffer, &header, sizeof(header));
        for (uint32_t i = 0; i < count; ++i) {
            const int16_t value = static_cast<int16_t>(base + static_cast<int>(i));
            memcpy(buffer + 12 + 2 * i, &value, 2);
        }
        return call(Write, 12 + 2 * count);
    }

    void error(File who, uint32_t code, uint32_t in, uint32_t out, Result expected)
    {
        unsigned char before[sizeof(storage)];
        memcpy(before, storage, sizeof(storage));
        uint32_t returned = 42;
        CHECK(mic.control(who, code, buffer, in, out, returned) == expected);
        CHECK(returned == 0 && memcmp(before, storage, sizeof(storage)) == 0);
    }

    void expectSamples(uint32_t offset, uint32_t count, int16_t base) const
    {
        for (uint32_t i = 0; i < count; ++i)
            CHECK(ring[offset + i] == base + static_cast<int>(i));
    }

    void expectSilence(uint32_t offset, uint32_t count) const
    {
        for (uint32_t i = 0; i < count; ++i) CHECK(ring[offset + i] == 0);
    }

    void packet(uint64_t expected)
    {
        uint64_t n = UINT64_MAX;
        CHECK(stream.readPacket(mic, n) == Result::Success && n == expected);
        CHECK(stream.readPacket(mic, n) == Result::DeviceNotReady);
    }
};

static void openAndRemoval()
{
    Microphone mic;
    File a{&mic, 0}, b{&a, 0};
    CHECK(mic.open(a, true, 0, 1) == Result::ObjectNameNotFound);
    CHECK(mic.open(a, false, 0, 1) == Result::DeviceRemoved);
    mic.startDevice();
    for (uint32_t access = 0; access < 3; ++access)
        CHECK(mic.open(a, false, access, 1) == Result::AccessDenied);
    CHECK(mic.open(a, false, 3, 1) == Result::InvalidParameter);
    CHECK(mic.open(a, false, 3, 2) == Result::InvalidParameter);
    CHECK(mic.open(a, false, 3, 4) == Result::InvalidParameter);
    File empty{};
    CHECK(mic.open(empty, false, 3, 0) == Result::InvalidParameter);
    CHECK(mic.open(a, false, 7, 0) == Result::Success);
    CHECK(mic.open(b, false, 3, 0) == Result::SharingViolation);

    Fixture f(8, 2);
    f.start();
    f.send(8, 100);
    f.stream.update(f.mic, ticks(4));
    const File old = f.file;
    f.mic.removeDevice();
    f.error(b, QueryStatus, 0, 56, Result::DeviceRemoved);
    f.error(old, QueryStatus, 0, 56, Result::DeviceRemoved);
    CHECK(!f.stream.takeNotification(f.mic));
    f.mic.startDevice();
    // Even if the FILE_OBJECT address is reused, the epoch must change.
    CHECK(f.mic.open(f.file, false, 3, 0) == Result::Success);
    CHECK(f.connect().queuedFrames == 0);
    f.error(old, 0, 0, 0, Result::DeviceRemoved);
    f.error(old, Write, 12, 56, Result::DeviceRemoved);
    f.mic.cleanup(old);
    CHECK(!f.stream.run(f.mic, 1));
    CHECK(f.status().capturing == 0);
    int16_t ring[8];
    Capture current;
    CHECK(current.bind(f.mic, ring, {8, 4}) && current.run(f.mic, 0));
    CHECK(f.send(4, 7, 2).acceptedFrames == 4);
    uint64_t packet = 0;
    CHECK(f.stream.readPacket(f.mic, packet) == Result::DeviceRemoved);
    f.stream.pause(f.mic, ticks(8));
    CHECK(f.status().capturing == 1 && f.status().queuedFrames == 4);
    current.update(f.mic, ticks(4));
    CHECK(ring[0] == 7 && ring[3] == 10);
}

static void commandValidation()
{
    Fixture f;
    f.error(f.file, 0, 0, 0, Result::InvalidDeviceRequest);
    f.error(f.file, Connect, 0, 55, Result::BufferTooSmall);
    f.error(f.file, QueryStatus, 1, 56, Result::InvalidDeviceState);
    f.error(f.file, Write, 0, 56, Result::InvalidDeviceState);
    memcpy(f.buffer, &format, 24);
    f.error(f.file, Connect, 23, 56, Result::InvalidBufferSize);
    f.error(f.file, Connect, 25, 56, Result::InvalidBufferSize);
    f.buffer[56] = 0x5a;
    CHECK(f.call(Connect, 24, 57).captureGeneration == 0 && f.buffer[56] == 0x5a);
    CHECK(f.stream.run(f.mic, 0));
    f.send(1, -7);
    f.stream.update(f.mic, ticks(2));
    f.send(3, -123);
    const Status before = f.status();
    File other{&f, 0};
    CHECK(f.mic.open(other, true, 3, 0) == Result::ObjectNameNotFound);
    CHECK(f.mic.open(other, false, 1, 0) == Result::AccessDenied);
    CHECK(f.mic.open(other, false, 3, 1) == Result::InvalidParameter);
    CHECK(f.mic.open(other, false, 3, 0) == Result::SharingViolation);
    f.error(other, QueryStatus, 0, 56, Result::InvalidDeviceState);
    f.error(f.file, 0, 0, 56, Result::InvalidDeviceRequest);
    const auto badConnect = [&](ConnectRequest request, Result result) {
        memcpy(f.buffer, &request, 24);
        f.error(f.file, Connect, 24, 56, result);
    };
    badConnect({23, 2, 0, 0, 0, 1}, Result::InvalidBufferSize);
    badConnect({25, 1, 48000, 1, 16, 0}, Result::InvalidBufferSize);
    badConnect({24, 0, 48000, 1, 16, 0}, Result::RevisionMismatch);
    badConnect({24, 2, 0, 0, 0, 1}, Result::RevisionMismatch);
    badConnect({24, 1, 47999, 1, 16, 1}, Result::NotSupported);
    badConnect({24, 1, 48001, 1, 16, 0}, Result::NotSupported);
    badConnect({24, 1, 48000, 0, 16, 0}, Result::NotSupported);
    badConnect({24, 1, 48000, 2, 16, 0}, Result::NotSupported);
    badConnect({24, 1, 48000, 1, 15, 0}, Result::NotSupported);
    badConnect({24, 1, 48000, 1, 17, 0}, Result::NotSupported);
    badConnect({24, 1, 48000, 1, 16, 1}, Result::InvalidParameter);
    badConnect(format, Result::InvalidDeviceState);
    f.error(f.file, Connect, 23, 56, Result::InvalidBufferSize);
    f.error(f.file, Connect, 25, 56, Result::InvalidBufferSize);
    uint32_t returned = 99;
    CHECK(f.mic.control(f.file, Write, nullptr, 14, 56, returned) == Result::InvalidParameter);
    CHECK(returned == 0);
    f.error(f.file, QueryStatus, 1, 56, Result::InvalidBufferSize);
    f.error(f.file, QueryStatus, 0, 55, Result::BufferTooSmall);
    f.error(f.file, Write, 0, 55, Result::BufferTooSmall);
    f.error(f.file, Write, 11, 56, Result::InvalidBufferSize);
    const auto badWrite = [&](WriteHeader header, uint32_t bytes, Result result) {
        memcpy(f.buffer, &header, 12);
        f.error(f.file, Write, bytes, 56, result);
    };
    badWrite({11, 0, 1}, 12, Result::InvalidBufferSize);
    badWrite({13, 1, 1}, 14, Result::InvalidBufferSize);
    badWrite({12, 0, 1}, 12, Result::InvalidParameter);
    badWrite({12, 4801, 1}, 9614, Result::InvalidParameter);
    badWrite({12, UINT32_MAX, 1}, 12, Result::InvalidParameter);
    badWrite({12, 1, 1}, 13, Result::InvalidBufferSize);
    badWrite({12, 1, 1}, 15, Result::InvalidBufferSize);
    badWrite({12, 4800, 0}, 9611, Result::InvalidBufferSize);
    badWrite({12, 4800, 0}, 9613, Result::InvalidBufferSize);
    const Status after = f.status();
    CHECK(memcmp(&before, &after, 56) == 0);
    f.stream.update(f.mic, ticks(5));
    f.expectSamples(2, 3, -123);
}

static void queueWrap()
{
    Fixture f(9596); // DMA wraps before the FIFO, so one read crosses the FIFO end.
    f.start();
    CHECK(f.send(4800, 1).acceptedFrames == 4800);
    f.send(4798, 4801);
    f.stream.update(f.mic, ticks(9596));
    f.expectSamples(0, 9596, 1);
    CHECK(f.send(7, 9599).queuedFrames == 9);
    f.stream.update(f.mic, ticks(9605));
    f.expectSamples(0, 9, 9597);
    CHECK(f.status().consumedFrames == 9605 && f.stream.position() == 9);
}

static void partialWrite()
{
    Fixture f;
    f.start();
    f.send(4800, 1);
    f.send(4799, 4801);
    const Status s = f.send(2, 9600);
    CHECK(s.queuedFrames == 9600 && s.acceptedFrames == 1);
    CHECK(f.send(1, 222).acceptedFrames == 0);
    f.stream.update(f.mic, ticks(9600));
    f.expectSamples(0, 9600, 1);
    CHECK(f.send(1, 9601).acceptedFrames == 1);
    f.stream.update(f.mic, ticks(9601));
    CHECK(f.ring[0] == 9601);
}

static void underrun()
{
    Fixture f(8);
    f.start();
    f.stream.update(f.mic, ticks(8));
    CHECK(f.status().silenceFrames == 0);
    f.send(8, 1);
    f.stream.update(f.mic, ticks(16));
    f.send(3, -32768);
    f.stream.update(f.mic, ticks(24));
    f.expectSamples(0, 3, -32768);
    f.expectSilence(3, 5);
    CHECK(f.status().silenceFrames == 5);
    f.stream.update(f.mic, ticks(32));
    f.expectSilence(0, 8);
    CHECK(f.status().consumedFrames == 11 && f.status().silenceFrames == 13);
}

static void restartGeneration()
{
    Fixture f(8);
    f.start();
    f.send(8, 1);
    f.stream.pause(f.mic, ticks(2));
    CHECK(f.status().queuedFrames == 0);
    CHECK(f.status().consumedFrames == 2 && f.status().capturing == 0);
    f.expectSilence(0, 8);
    CHECK(f.stream.run(f.mic, ticks(20)));
    const Status stale = f.send(2, 900);
    CHECK(stale.acceptedFrames == 0 && stale.captureGeneration == 2 && stale.capturing == 1);
    f.stream.update(f.mic, ticks(24));
    f.expectSilence(0, 8);
    CHECK(f.status().silenceFrames == 0);
    CHECK(f.send(1, -3, 2).acceptedFrames == 1);
    f.stream.update(f.mic, ticks(26));
    CHECK(f.ring[6] == -3 && f.status().consumedFrames == 3 && f.status().silenceFrames == 1);
}

static void inactiveWrite()
{
    Fixture f;
    f.connect();
    CHECK(f.send(1, 100, 0).acceptedFrames == 0);
    CHECK(f.stream.run(f.mic, 0));
    f.stream.stop(f.mic, ticks(1));
    const Status stopped = f.send(4800, 100);
    CHECK(!stopped.capturing && !stopped.queuedFrames && !stopped.acceptedFrames);
}

static void reconnect()
{
    Fixture f(12, 3);
    f.start();
    f.send(1, 7);
    f.stream.update(f.mic, ticks(12));
    f.packet(2);
    f.send(10, 900);
    const Status s = f.status();
    CHECK(s.consumedFrames == 1 && s.silenceFrames == 11 && s.overrunFrames == 8);
    const File old = f.file;
    f.mic.cleanup(old);
    f.stream.update(f.mic, ticks(24));
    f.expectSilence(0, 12);
    f.file = {&old, 0};
    CHECK(f.mic.open(f.file, false, 3, 0) == Result::Success);
    const Status reset = f.connect();
    CHECK(!reset.queuedFrames && !reset.silenceFrames && !reset.consumedFrames &&
          !reset.overrunFrames && reset.captureGeneration == 1 && reset.capturing == 1);
    f.send(4, 111);
    const WriteHeader delayed{12, 1, 1};
    memcpy(f.buffer, &delayed, sizeof(delayed));
    f.error(old, Write, 14, 56, Result::InvalidDeviceState);
    f.error(old, 0, 0, 0, Result::InvalidDeviceState);
    f.mic.cleanup(old);
    CHECK(f.status().queuedFrames == 4);
    f.stream.update(f.mic, ticks(28));
    f.packet(6);
    f.expectSamples(0, 4, 111);
    CHECK(f.status().overrunFrames == 0 && f.status().consumedFrames == 4);
}

static void layoutAndClock()
{
    CHECK(!bufferLayout(8, true, 0).frames);
    CHECK(!bufferLayout(7, true, 4).frames);
    CHECK(!bufferLayout(UINT32_MAX, true, UINT32_MAX).frames);
    CHECK(bufferLayout(8, true, 4).packetFrames == 1);
    CHECK(bufferLayout(23, true, 3).frames == 9 && bufferLayout(23, true, 3).packetFrames == 3);
    CHECK(bufferLayout(23, false, 0).frames == 11 && !bufferLayout(23, false, 0).packetFrames);
    Fixture f(14, 2);
    f.start();
    uint64_t n = 0;
    CHECK(f.stream.readPacket(f.mic, n) == Result::DeviceNotReady);
    for (uint64_t t = 1; t <= 100000; ++t) {
        f.stream.update(f.mic, t);
        CHECK(f.stream.written() == (t * 3) / 625);
        CHECK(f.stream.completed() == f.stream.written() / 7);
        const bool due = (t * 3) / (625 * 7) != ((t - 1) * 3) / (625 * 7);
        CHECK(f.stream.takeNotification(f.mic) == due);
    }
    CHECK(f.stream.written() == 480);
    Fixture plain(8);
    plain.start();
    plain.stream.update(plain.mic, ticks(99));
    CHECK(!plain.stream.completed() && !plain.stream.takeNotification(plain.mic));
    CHECK(plain.stream.readPacket(plain.mic, n) == Result::NotSupported);
}

static void pauseAndStop()
{
    Fixture f(12, 3);
    f.start();
    f.send(24, 1);
    CHECK(f.stream.run(f.mic, ticks(2)));
    CHECK(f.status().captureGeneration == 1 && f.status().queuedFrames == 24);
    f.stream.update(f.mic, ticks(8));
    f.packet(1);
    CHECK(f.status().overrunFrames == 4); // packet 0
    f.stream.pause(f.mic, ticks(14));
    CHECK(f.stream.written() == 14 && f.stream.completed() == 3);
    f.expectSilence(8, 4);
    f.expectSilence(0, 4);
    f.expectSamples(4, 4, 5);
    f.stream.update(f.mic, ticks(100));
    CHECK(f.stream.written() == 14 && !f.stream.takeNotification(f.mic));
    CHECK(f.stream.run(f.mic, 100000));
    f.send(8, -10, 2);
    f.stream.update(f.mic, 100000 + ticks(2));
    f.packet(3);
    CHECK(f.status().overrunFrames == 8); // packets 0 and 2
    f.expectSilence(0, 2);
    f.expectSamples(2, 2, -10);
    f.stream.stop(f.mic, 100000 + ticks(5) + 150);
    f.expectSilence(0, 12);
    CHECK(f.stream.position() == 0 && !f.stream.written() && !f.stream.completed());
    CHECK(f.stream.run(f.mic, 200000));
    f.stream.update(f.mic, 200100);
    CHECK(f.stream.written() == 0);
    f.stream.update(f.mic, 200000 + ticks(4));
    CHECK(f.stream.takeNotification(f.mic));
    f.packet(0);
    f.expectSilence(0, 12);
    CHECK(f.status().captureGeneration == 3 && f.status().overrunFrames == 8);
}

static void latePackets()
{
    for (uint32_t packets = 1; packets <= 5; ++packets) {
        for (uint32_t mode = 0; mode < 2; ++mode) {
            const uint32_t step = mode == 0 ? 1 : packets;
            Fixture f(12, 3);
            f.start();
            f.send(20, 1);
            for (uint32_t i = step; i <= packets; i += step)
                f.stream.update(f.mic, ticks(i * 4));
            CHECK(f.stream.written() == packets * 4 && f.stream.completed() == packets);
            CHECK(f.stream.takeNotification(f.mic) && !f.stream.takeNotification(f.mic));
            CHECK(f.status().overrunFrames == 0);
            f.packet(packets - 1);
            CHECK(f.status().overrunFrames == (packets - 1) * 4);
            for (uint32_t i = packets > 3 ? packets * 4 - 12 : 0; i < packets * 4; ++i)
                CHECK(f.ring[i % 12] == static_cast<int16_t>(i + 1));
        }
    }
}

static void countingBoundary()
{
    Fixture f(12, 3);
    f.start();
    f.stream.update(f.mic, ticks(18));
    CHECK(f.send(1, 1, 0).acceptedFrames == 0);
    f.stream.update(f.mic, ticks(22));
    f.send(2, 3);
    f.stream.update(f.mic, ticks(24));
    f.stream.update(f.mic, ticks(32));
    f.packet(7);
    CHECK(f.status().overrunFrames == 8 && f.status().silenceFrames == 8);
    f.stream.pause(f.mic, ticks(40));
    CHECK(f.stream.run(f.mic, 100000));
    f.stream.update(f.mic, 100000 + ticks(12));
    f.packet(12);
    CHECK(f.status().overrunFrames == 16 && f.status().silenceFrames == 16);
    f.send(1, 7, 2);
    f.stream.update(f.mic, 100000 + ticks(24));
    f.mic.cleanup(f.file);
    CHECK(f.mic.open(f.file, false, 3, 0) == Result::Success);
    f.connect();
    f.packet(15);
    CHECK(f.status().overrunFrames == 0);
}

static void pendingAcrossStopAndReconnect()
{
    Fixture f(12, 3);
    f.start();
    f.send(8, 1);
    f.stream.update(f.mic, ticks(8));
    f.stream.stop(f.mic, ticks(8));
    CHECK(f.stream.run(f.mic, 10000));
    f.send(12, 1, 2);
    f.stream.update(f.mic, 10000 + ticks(4));
    f.packet(0);
    CHECK(f.status().overrunFrames == 0);

    f.stream.update(f.mic, 10000 + ticks(12));
    f.mic.cleanup(f.file);
    CHECK(f.mic.open(f.file, false, 3, 0) == Result::Success);
    f.connect();
    CHECK(f.send(4, 77, 2).acceptedFrames == 4);
    f.stream.update(f.mic, 10000 + ticks(16));
    f.packet(3);
    CHECK(f.status().overrunFrames == 0 && f.status().consumedFrames == 4);
}

static void fullRingPause()
{
    for (uint32_t unread = 12; unread <= 21; ++unread) {
        Fixture f;
        f.ring[0] = 123;
        f.ring[13] = -123;
        CHECK(f.stream.bind(f.mic, f.ring + 1, {12, 4}));
        f.start();
        f.send(32, 1);
        f.stream.update(f.mic, ticks(4));
        f.packet(0);
        f.stream.update(f.mic, ticks(4 + unread));
        for (int i = 1; i <= 12; ++i) CHECK(f.ring[i] != 0);
        f.stream.pause(f.mic, ticks(4 + unread));
        f.expectSilence(1, 12);
        CHECK(f.ring[0] == 123 && f.ring[13] == -123);
    }
}

static void invalidStream()
{
    Fixture f;
    Capture second;
    int16_t ring[8];
    CHECK(!second.run(f.mic, 0));
    CHECK(!second.bind(f.mic, nullptr, {8, 4}));
    CHECK(!second.bind(f.mic, ring, {0, 0}));
    CHECK(!second.bind(f.mic, ring, {UINT32_MAX, 0}));
    CHECK(!second.bind(f.mic, ring, {8, 3}));
    CHECK(!second.bind(f.mic, ring, {8, 9}));
    CHECK(second.bind(f.mic, ring, {8, 4}));
    f.start();
    f.send(2, 5);
    CHECK(!second.run(f.mic, 0));
    CHECK(f.status().queuedFrames == 2 && f.status().captureGeneration == 1);
}

static void extremeClock()
{
    Fixture f(8, 2);
    f.start();
    f.send(8, 1);
    f.stream.update(f.mic, ticks(4));
    f.stream.update(f.mic, 0);
    CHECK(f.stream.written() == 4 && f.status().queuedFrames == 4);
    f.stream.update(f.mic, ticks(8));
    CHECK(f.stream.written() == 8);
    f.stream.update(f.mic, UINT64_MAX);
    constexpr uint64_t frames = UINT64_MAX / 625 * 3 + UINT64_MAX % 625 * 3 / 625;
    CHECK(f.stream.written() == frames && f.status().silenceFrames == frames - 8);
    f.packet(frames / 4 - 1);
    f.expectSilence(0, 8);
}

static void packetTimestamp()
{
    Fixture f(12, 3);
    f.start();
    f.stream.update(f.mic, ticks(14));
    CHECK(f.stream.packetTime() == ticks(8));
    f.stream.pause(f.mic, ticks(14));
    CHECK(f.stream.run(f.mic, ticks(14) + 50000));
    f.stream.update(f.mic, ticks(16) + 50000);
    CHECK(f.stream.packetTime() == ticks(12));
    f.stream.update(f.mic, ticks(23) + 50000);
    CHECK(f.stream.packetTime() == ticks(16) + 50000);
    f.stream.stop(f.mic, ticks(23) + 50000);
    CHECK(f.stream.packetTime() == 0);
}

static void longDelay()
{
    Fixture f(4, 4);
    f.start();
    f.send(4, 1);
    const uint64_t frames = (uint64_t{1} << 32) + 42;
    f.stream.update(f.mic, ticks(frames));
    CHECK(f.stream.written() == frames && f.stream.completed() == frames);
    f.packet(frames - 1);
    CHECK(f.status().overrunFrames == frames - 1 && f.status().silenceFrames == frames - 4);
    f.expectSilence(0, 4);
}

static void hardwareIds()
{
    constexpr char16_t first[] = u"ROOT\\HwSoundMixVirtualMic";
    constexpr char16_t second[] = u"ROOT\\HwSoundMixVirtualMic2";
    constexpr char16_t multi[] = u"root\\hwsoundmixvirtualmic2\0ROOT\\HwSoundMixVirtualMic\0";
    constexpr char16_t mixed[] = u"Root\\HWSoundMixVirtualMIC";
    constexpr char16_t third[] = u"ROOT\\HwSoundMixVirtualMic3";
    constexpr char16_t extra[] = u"ROOT\\HwSoundMixVirtualMic22";
    constexpr char16_t cut[] = u"ROOT\\HwSoundMixVirtualMi";
    CHECK(slotIndex(first, sizeof(first)) == 0);
    CHECK(slotIndex(second, sizeof(second)) == 1);
    CHECK(slotIndex(multi, sizeof(multi)) == 1);
    CHECK(slotIndex(mixed, sizeof(mixed)) == 0);
    CHECK(slotIndex(third, sizeof(third)) == -1);
    CHECK(slotIndex(extra, sizeof(extra)) == -1);
    CHECK(slotIndex(cut, sizeof(cut)) == -1);
    CHECK(slotIndex(nullptr, sizeof(first)) == -1);
    CHECK(slotIndex(u"", 2) == -1);
    CHECK(slotIndex(first, 0) == -1);
    CHECK(slotIndex(multi, sizeof(multi) - 1) == -1);
    CHECK(slotIndex(first, sizeof(first) - 2) == -1); // NUL outside span
    CHECK(slotIndex(second, sizeof(first) - 2) == -1); // '2' outside span
    CHECK(slotIndex(second, sizeof(second) - 2) == -1);
}

static void independentQueues()
{
    Fixture a(9596), b(9596);
    a.start();
    b.start();
    CHECK(a.file.epoch == b.file.epoch);
    a.send(4800, 1);
    b.send(4800, -20000);
    CHECK(a.send(4798, 4801).queuedFrames == 9598);
    CHECK(b.send(4800, -15200).queuedFrames == Capacity);
    CHECK(b.send(1, 1).acceptedFrames == 0);
    a.stream.update(a.mic, ticks(9596));
    CHECK(b.status().queuedFrames == Capacity && b.status().consumedFrames == 0);
    b.stream.update(b.mic, ticks(9596));
    a.expectSamples(0, 9596, 1);
    b.expectSamples(0, 9596, -20000);
    CHECK(a.send(7, 9599).queuedFrames == 9);
    CHECK(b.send(6, -10400).queuedFrames == 10);
    b.stream.update(b.mic, ticks(9606));
    a.stream.update(a.mic, ticks(9607));
    a.expectSamples(0, 9, 9597);
    a.expectSilence(9, 2);
    b.expectSamples(0, 10, -10404);
    CHECK(a.status().silenceFrames == 2 && b.status().silenceFrames == 0);
    CHECK(a.status().queuedFrames == 0 && b.status().queuedFrames == 0);
}

static void independentLifecycle()
{
    Fixture a, b;
    a.start();
    b.start();
    a.send(8, 1);
    b.send(8, -100);
    b.stream.update(b.mic, ticks(3));
    const auto unchanged = [&b]() {
        const Status s = b.status();
        CHECK(s.capturing && s.captureGeneration == 1 && s.queuedFrames == 5);
        CHECK(s.consumedFrames == 3 && !s.silenceFrames && !s.overrunFrames);
        CHECK(b.mic.activeEpoch() == b.file.epoch);
    };
    CHECK(a.file.epoch == b.file.epoch);
    a.mic.cleanup(a.file);
    unchanged();
    a.stream.stop(a.mic, ticks(1));
    unchanged();
    a.mic.removeDevice();
    unchanged();
    a.mic.startDevice();
    CHECK(a.mic.open(a.file, false, 3, 0) == Result::Success);
    CHECK(a.stream.bind(a.mic, a.ring, bufferLayout(sizeof(a.ring), false, 0)));
    a.start();
    CHECK(a.status().queuedFrames == 0);
    unchanged();
    b.stream.update(b.mic, ticks(8));
    b.expectSamples(0, 8, -100);
    CHECK(b.send(1, -92).acceptedFrames == 1);
}

int main()
{
#define RUN(test) do { test(); puts("PASS " #test); } while (false)
    RUN(hardwareIds);
    RUN(independentQueues);
    RUN(independentLifecycle);
    RUN(wireLayout);
    RUN(openAndRemoval);
    RUN(commandValidation);
    RUN(queueWrap);
    RUN(partialWrite);
    RUN(underrun);
    RUN(restartGeneration);
    RUN(inactiveWrite);
    RUN(reconnect);
    RUN(layoutAndClock);
    RUN(pauseAndStop);
    RUN(latePackets);
    RUN(countingBoundary);
    RUN(pendingAcrossStopAndReconnect);
    RUN(fullRingPause);
    RUN(invalidStream);
    RUN(extremeClock);
    RUN(packetTimestamp);
    RUN(longDelay);
    return 0;
}
