// SPDX-License-Identifier: MS-PL
#pragma once

extern "C" {
#include <wdm.h>
}
#include "../../core/Microphone.h"

namespace hwmic {

// Resident for the driver's lifetime. If both locks are needed, acquire
// the stream position lock first. Never call PortCls with either held.
extern KSPIN_LOCK queueLock;
extern Microphone microphone;

NTSTATUS ToStatus(Result result);
void InstallDispatch(PDRIVER_OBJECT driver);
void RestoreDispatch(PDRIVER_OBJECT driver);
void InstallFastIo(PDRIVER_OBJECT driver);
void RestoreFastIo(PDRIVER_OBJECT driver);
NTSTATUS StartControl(PDEVICE_OBJECT audio);
void StopControl(PDEVICE_OBJECT audio, bool remove);

} // namespace hwmic
