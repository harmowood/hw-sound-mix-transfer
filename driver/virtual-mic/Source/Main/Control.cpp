// SPDX-License-Identifier: MS-PL
#include "Control.h"
#include <wdmsec.h>

namespace hwmic {

KSPIN_LOCK queueLock;
Microphone microphone{};

NTSTATUS ToStatus(Result result)
{
    switch (result) {
    case Result::Success:              return STATUS_SUCCESS;
    case Result::ObjectNameNotFound:   return STATUS_OBJECT_NAME_NOT_FOUND;
    case Result::DeviceRemoved:        return STATUS_DEVICE_REMOVED;
    case Result::AccessDenied:         return STATUS_ACCESS_DENIED;
    case Result::InvalidParameter:     return STATUS_INVALID_PARAMETER;
    case Result::SharingViolation:     return STATUS_SHARING_VIOLATION;
    case Result::InvalidDeviceState:   return STATUS_INVALID_DEVICE_STATE;
    case Result::InvalidDeviceRequest: return STATUS_INVALID_DEVICE_REQUEST;
    case Result::BufferTooSmall:       return STATUS_BUFFER_TOO_SMALL;
    case Result::InvalidBufferSize:    return STATUS_INVALID_BUFFER_SIZE;
    case Result::RevisionMismatch:     return STATUS_REVISION_MISMATCH;
    case Result::NotSupported:         return STATUS_NOT_SUPPORTED;
    case Result::DeviceNotReady:       return STATUS_DEVICE_NOT_READY;
    }
    return STATUS_UNSUCCESSFUL;
}

namespace {

PDRIVER_DISPATCH saved[IRP_MJ_MAXIMUM_FUNCTION + 1];
KMUTEX lifecycle;            // PASSIVE_LEVEL only, never acquired by I/O or DPC
PDEVICE_OBJECT ownerFdo;     // protected by lifecycle
PDEVICE_OBJECT control;      // published under lifecycle + queueLock
UNICODE_STRING linkName = RTL_CONSTANT_STRING(L"\\DosDevices\\HwSoundMixMic1");
const GUID controlClass = {0xb501288e, 0xc155, 0x49c1, {0x9d, 0x98, 0xd8, 0x01, 0x72, 0x9b, 0x44, 0xbb}};

static_assert(sizeof(ULONG_PTR) == sizeof(uint64_t), "x64 file epoch");
static_assert(Connect == CTL_CODE(DeviceType, 0x801, METHOD_BUFFERED, FILE_WRITE_DATA) &&
              QueryStatus == CTL_CODE(DeviceType, 0x802, METHOD_BUFFERED, FILE_READ_DATA) &&
              Write == CTL_CODE(DeviceType, 0x803, METHOD_BUFFERED, FILE_WRITE_DATA), "M1 IOCTLs");

DRIVER_DISPATCH Dispatch;

_Use_decl_annotations_
NTSTATUS Dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    const auto stack = IoGetCurrentIrpStackLocation(irp);
    const UCHAR major = stack->MajorFunction;
    if (device->DeviceType != DeviceType)
        return saved[major](device, irp);

    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    uint32_t returned = 0;
    const auto object = stack->FileObject;
    const auto security = major == IRP_MJ_CREATE ? stack->Parameters.Create.SecurityContext : nullptr;
    const ACCESS_MASK access = security ? security->DesiredAccess : 0;
    // FsContext2 is an opaque value, not an allocated pointer. I/O manager
    // retains this FILE_OBJECT through cleanup, including process termination.
    KIRQL irql;
    KeAcquireSpinLock(&queueLock, &irql);
    switch (major) {
    case IRP_MJ_CREATE:
        if (device != control) {
            status = STATUS_DEVICE_REMOVED;
        } else if (!object || !security) {
            status = STATUS_INVALID_PARAMETER;
        } else {
            File file{object, 0};
            const auto& create = stack->Parameters.Create;
            status = ToStatus(microphone.open(file, object->FileName.Length != 0,
                access, create.ShareAccess));
            if (NT_SUCCESS(status)) object->FsContext2 = reinterpret_cast<PVOID>(file.epoch);
        }
        break;
    case IRP_MJ_CLEANUP:
        if (object)
            microphone.cleanup({object, reinterpret_cast<ULONG_PTR>(object->FsContext2)});
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_CLOSE:
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_DEVICE_CONTROL:
        if (device != control) {
            status = STATUS_DEVICE_REMOVED;
        } else {
            const File file{object, object ? reinterpret_cast<ULONG_PTR>(object->FsContext2) : 0};
            const auto& io = stack->Parameters.DeviceIoControl;
            status = ToStatus(microphone.control(file, io.IoControlCode,
                irp->AssociatedIrp.SystemBuffer, io.InputBufferLength, io.OutputBufferLength, returned));
        }
        break;
    default:
        break;
    }
    KeReleaseSpinLock(&queueLock, irql);

    irp->IoStatus.Status = status;
    irp->IoStatus.Information = returned;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

NTSTATUS CreateControl(PDRIVER_OBJECT driver, PDEVICE_OBJECT* created)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\HwSoundMixMic1");
    const UNICODE_STRING acl = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)");
    PDEVICE_OBJECT device = nullptr;
    NTSTATUS status = IoCreateDeviceSecure(driver, 0, &name, DeviceType, FILE_DEVICE_SECURE_OPEN,
                                           FALSE, &acl, &controlClass, &device);
    if (!NT_SUCCESS(status)) return status;

    if (device->DeviceType != DeviceType || (device->Flags & DO_EXCLUSIVE) ||
        !(device->Characteristics & FILE_DEVICE_SECURE_OPEN)) {
        status = STATUS_DEVICE_CONFIGURATION_ERROR;
    } else {
        device->Flags |= DO_BUFFERED_IO;
        status = IoCreateSymbolicLink(&linkName, &name);
    }
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(device);
        return status;
    }
    *created = device;
    return STATUS_SUCCESS;
}

} // namespace

void InstallDispatch(PDRIVER_OBJECT driver)
{
    KeInitializeMutex(&lifecycle, 0);
    KeInitializeSpinLock(&queueLock);
    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; ++i) {
        saved[i] = driver->MajorFunction[i];
        driver->MajorFunction[i] = Dispatch;
    }
    InstallFastIo(driver);
}

void RestoreDispatch(PDRIVER_OBJECT driver)
{
    RestoreFastIo(driver);
    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; ++i)
        driver->MajorFunction[i] = saved[i];
}

NTSTATUS StartControl(PDEVICE_OBJECT audio)
{
    KeWaitForSingleObject(&lifecycle, Executive, KernelMode, FALSE, nullptr);
    NTSTATUS status = STATUS_SUCCESS;
    PDEVICE_OBJECT device = control;
    if (ownerFdo && ownerFdo != audio)
        status = STATUS_DEVICE_BUSY;
    else if (!device)
        status = CreateControl(audio->DriverObject, &device);

    if (NT_SUCCESS(status)) {
        ownerFdo = audio;
        KIRQL irql;
        KeAcquireSpinLock(&queueLock, &irql);
        control = device;
        microphone.startDevice();
        device->Flags &= ~DO_DEVICE_INITIALIZING;
        KeReleaseSpinLock(&queueLock, irql);
    }
    KeReleaseMutex(&lifecycle, FALSE);
    return status;
}

void StopControl(PDEVICE_OBJECT audio, bool remove)
{
    KeWaitForSingleObject(&lifecycle, Executive, KernelMode, FALSE, nullptr);
    if (ownerFdo == audio) {
        const auto device = control;
        KIRQL irql;
        KeAcquireSpinLock(&queueLock, &irql);
        microphone.removeDevice();
        if (remove) control = nullptr;
        KeReleaseSpinLock(&queueLock, irql);
        if (remove) {
            ownerFdo = nullptr;
            IoDeleteSymbolicLink(&linkName);
            IoDeleteDevice(device);
        }
    }
    KeReleaseMutex(&lifecycle, FALSE);
}

} // namespace hwmic
