// SPDX-License-Identifier: MS-PL
#pragma once

extern "C" {
#include <wdm.h>
}
#include "../../core/Microphone.h"

namespace hwmic {

// Resident for the driver's lifetime. If both locks are needed, acquire
// the stream position lock first. Never call PortCls with either held.
struct MicSlot {
    KSPIN_LOCK queueLock;
    Microphone microphone;
    KMUTEX lifecycle; // PASSIVE_LEVEL only, never acquired by I/O or DPC
    PDEVICE_OBJECT ownerFdo;
    PDEVICE_OBJECT control; // publish under lifecycle + queueLock
    LONG adapterInstances;
    UNICODE_STRING deviceName;
    UNICODE_STRING linkName;
};

NTSTATUS SelectSlot(PDEVICE_OBJECT audio, const void* ids, ULONG bytes, MicSlot** selected);

NTSTATUS ToStatus(Result result);
void InstallDispatch(PDRIVER_OBJECT driver);
void RestoreDispatch(PDRIVER_OBJECT driver);
void InstallFastIo(PDRIVER_OBJECT driver);
void RestoreFastIo(PDRIVER_OBJECT driver);
NTSTATUS StartControl(PDEVICE_OBJECT audio, MicSlot* slot);
void StopControl(PDEVICE_OBJECT audio, bool remove);

} // namespace hwmic
