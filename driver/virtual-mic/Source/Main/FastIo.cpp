// SPDX-License-Identifier: MS-PL
#include "Control.h"

namespace hwmic {
namespace {

PFAST_IO_DISPATCH original;
FAST_IO_DISPATCH saved;
FAST_IO_DISPATCH routed;

bool ControlTarget(PDEVICE_OBJECT device)
{
    return device && device->DeviceType == DeviceType;
}

// Section callbacks only receive a file. Detach receives two devices.
bool ControlTarget(PFILE_OBJECT file)
{
    return file && ControlTarget(file->DeviceObject);
}

bool ControlTarget(PDEVICE_OBJECT source, PDEVICE_OBJECT target)
{
    return ControlTarget(source) || ControlTarget(target);
}

// Every other WDK callback has the destination as its final argument.
template<class First, class... Rest>
bool ControlTarget(First, Rest... rest)
{
    return ControlTarget(rest...);
}

template<class R> R Reject();
template<> BOOLEAN Reject<BOOLEAN>() { return FALSE; }
template<> NTSTATUS Reject<NTSTATUS>() { return STATUS_INVALID_DEVICE_REQUEST; }
template<> void Reject<void>() {}

// Derive each wrapper's exact signature from the WDK, without casting
// function pointers. An NTSTATUS callback must never return FALSE (success).
template<class Routine> struct Route;

template<class R, class... A>
struct Route<R (*)(A...)> {
    using Routine = R (*)(A...);

    template<Routine FAST_IO_DISPATCH::*Field>
    static R Invoke(A... args)
    {
        if (ControlTarget(args...)) return Reject<R>();
        return (saved.*Field)(args...);
    }
};

} // namespace

void InstallFastIo(PDRIVER_OBJECT driver)
{
    original = driver->FastIoDispatch;
    if (!original) return;

    // Older tables may end before the last entry. Never read beyond them
    // or advertise newer entries that we cannot intercept.
    const ULONG bytes = original->SizeOfFastIoDispatch < sizeof(saved)
        ? original->SizeOfFastIoDispatch : static_cast<ULONG>(sizeof(saved));
    RtlCopyMemory(&saved, original, bytes);
    routed.SizeOfFastIoDispatch = bytes;

#define ROUTE(field) \
    if (bytes >= RTL_SIZEOF_THROUGH_FIELD(FAST_IO_DISPATCH, field) && saved.field) \
        routed.field = Route<decltype(saved.field)>::Invoke<&FAST_IO_DISPATCH::field>

    ROUTE(FastIoCheckIfPossible);
    ROUTE(FastIoRead);
    ROUTE(FastIoWrite);
    ROUTE(FastIoQueryBasicInfo);
    ROUTE(FastIoQueryStandardInfo);
    ROUTE(FastIoLock);
    ROUTE(FastIoUnlockSingle);
    ROUTE(FastIoUnlockAll);
    ROUTE(FastIoUnlockAllByKey);
    ROUTE(FastIoDeviceControl);
    ROUTE(AcquireFileForNtCreateSection);
    ROUTE(ReleaseFileForNtCreateSection);
    ROUTE(FastIoDetachDevice);
    ROUTE(FastIoQueryNetworkOpenInfo);
    ROUTE(AcquireForModWrite);
    ROUTE(MdlRead);
    ROUTE(MdlReadComplete);
    ROUTE(PrepareMdlWrite);
    ROUTE(MdlWriteComplete);
    ROUTE(FastIoReadCompressed);
    ROUTE(FastIoWriteCompressed);
    ROUTE(MdlReadCompleteCompressed);
    ROUTE(MdlWriteCompleteCompressed);
    ROUTE(FastIoQueryOpen);
    ROUTE(ReleaseForModWrite);
    ROUTE(AcquireForCcFlush);
    ROUTE(ReleaseForCcFlush);
#undef ROUTE

    driver->FastIoDispatch = &routed;
}

void RestoreFastIo(PDRIVER_OBJECT driver)
{
    driver->FastIoDispatch = original;
}

} // namespace hwmic
