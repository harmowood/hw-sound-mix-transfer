// SPDX-License-Identifier: MS-PL
#include "Control.h"
#include <wdmsec.h>
#include "../../core/HardwareId.h"

namespace hwmic {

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
struct ControlExtension { MicSlot* slot; };

// Nonpaged driver data. Indices correspond to HardwareIds, never start order.
MicSlot slots[2]{};
static_assert(RTL_NUMBER_OF(slots) == RTL_NUMBER_OF(HardwareIds), "one slot per hardware ID");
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

    const auto extension = static_cast<ControlExtension*>(device->DeviceExtension);
    if (!extension || !extension->slot) {
        irp->IoStatus.Status = STATUS_INVALID_DEVICE_REQUEST;
        irp->IoStatus.Information = 0;
        IoCompleteRequest(irp, IO_NO_INCREMENT);
        return STATUS_INVALID_DEVICE_REQUEST;
    }
    const auto slot = extension->slot;
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    uint32_t returned = 0;
    const auto object = stack->FileObject;
    const auto security = major == IRP_MJ_CREATE ? stack->Parameters.Create.SecurityContext : nullptr;
    const ACCESS_MASK access = security ? security->DesiredAccess : 0;
    // FsContext2 is an opaque value, not an allocated pointer. I/O manager
    // retains this FILE_OBJECT through cleanup, including process termination.
    KIRQL irql;
    KeAcquireSpinLock(&slot->queueLock, &irql);
    switch (major) {
    case IRP_MJ_CREATE:
        if (device != slot->control) {
            status = STATUS_DEVICE_REMOVED;
        } else if (!object || !security) {
            status = STATUS_INVALID_PARAMETER;
        } else {
            File file{object, 0};
            const auto& create = stack->Parameters.Create;
            status = ToStatus(slot->microphone.open(file, object->FileName.Length != 0,
                access, create.ShareAccess));
            if (NT_SUCCESS(status)) object->FsContext2 = reinterpret_cast<PVOID>(file.epoch);
        }
        break;
    case IRP_MJ_CLEANUP:
        if (object)
            slot->microphone.cleanup({object, reinterpret_cast<ULONG_PTR>(object->FsContext2)});
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_CLOSE:
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_DEVICE_CONTROL:
        if (device != slot->control) {
            status = STATUS_DEVICE_REMOVED;
        } else {
            const File file{object, object ? reinterpret_cast<ULONG_PTR>(object->FsContext2) : 0};
            const auto& io = stack->Parameters.DeviceIoControl;
            status = ToStatus(slot->microphone.control(file, io.IoControlCode,
                irp->AssociatedIrp.SystemBuffer, io.InputBufferLength, io.OutputBufferLength, returned));
        }
        break;
    default:
        break;
    }
    KeReleaseSpinLock(&slot->queueLock, irql);

    irp->IoStatus.Status = status;
    irp->IoStatus.Information = returned;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

NTSTATUS CreateControl(PDRIVER_OBJECT driver, MicSlot* slot, PDEVICE_OBJECT* created)
{
    const UNICODE_STRING acl = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)");
    PDEVICE_OBJECT device = nullptr;
    NTSTATUS status = IoCreateDeviceSecure(driver, sizeof(ControlExtension), &slot->deviceName, DeviceType, FILE_DEVICE_SECURE_OPEN,
                                           FALSE, &acl, &controlClass, &device);
    if (!NT_SUCCESS(status)) return status;

    if (device->DeviceType != DeviceType || (device->Flags & DO_EXCLUSIVE) ||
        !(device->Characteristics & FILE_DEVICE_SECURE_OPEN)) {
        status = STATUS_DEVICE_CONFIGURATION_ERROR;
    } else {
        static_cast<ControlExtension*>(device->DeviceExtension)->slot = slot;
        device->Flags |= DO_BUFFERED_IO;
        status = IoCreateSymbolicLink(&slot->linkName, &slot->deviceName);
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
    RtlInitUnicodeString(&slots[0].deviceName, L"\\Device\\HwSoundMixMic1");
    RtlInitUnicodeString(&slots[0].linkName, L"\\DosDevices\\HwSoundMixMic1");
    RtlInitUnicodeString(&slots[1].deviceName, L"\\Device\\HwSoundMixMic2");
    RtlInitUnicodeString(&slots[1].linkName, L"\\DosDevices\\HwSoundMixMic2");
    for (auto& slot : slots) {
        KeInitializeMutex(&slot.lifecycle, 0);
        KeInitializeSpinLock(&slot.queueLock);
    }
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

NTSTATUS SelectSlot(PDEVICE_OBJECT audio, const void* ids, ULONG bytes, MicSlot** selected)
{
    const int index = slotIndex(ids, bytes);
    if (index < 0) return STATUS_DEVICE_CONFIGURATION_ERROR;
    auto slot = &slots[index];
    KeWaitForSingleObject(&slot->lifecycle, Executive, KernelMode, FALSE, nullptr);
    const bool busy = slot->ownerFdo && slot->ownerFdo != audio;
    KeReleaseMutex(&slot->lifecycle, FALSE);
    if (busy) return STATUS_DEVICE_BUSY;
    *selected = slot;
    return STATUS_SUCCESS;
}

NTSTATUS StartControl(PDEVICE_OBJECT audio, MicSlot* slot)
{
    KeWaitForSingleObject(&slot->lifecycle, Executive, KernelMode, FALSE, nullptr);
    NTSTATUS status = STATUS_SUCCESS;
    PDEVICE_OBJECT device = slot->control;
    if (slot->ownerFdo && slot->ownerFdo != audio)
        status = STATUS_DEVICE_BUSY;
    else if (!device)
        status = CreateControl(audio->DriverObject, slot, &device);

    if (NT_SUCCESS(status)) {
        slot->ownerFdo = audio;
        KIRQL irql;
        KeAcquireSpinLock(&slot->queueLock, &irql);
        slot->control = device;
        slot->microphone.startDevice();
        device->Flags &= ~DO_DEVICE_INITIALIZING;
        KeReleaseSpinLock(&slot->queueLock, irql);
    }
    KeReleaseMutex(&slot->lifecycle, FALSE);
    return status;
}

void StopControl(PDEVICE_OBJECT audio, bool remove)
{
    for (auto& slot : slots) {
        KeWaitForSingleObject(&slot.lifecycle, Executive, KernelMode, FALSE, nullptr);
        if (slot.ownerFdo != audio) {
            KeReleaseMutex(&slot.lifecycle, FALSE);
            continue;
        }
        KIRQL irql;
        KeAcquireSpinLock(&slot.queueLock, &irql);
        slot.microphone.removeDevice();
        const auto device = slot.control;
        if (remove) slot.control = nullptr;
        KeReleaseSpinLock(&slot.queueLock, irql);
        if (remove) {
            slot.ownerFdo = nullptr;
            IoDeleteSymbolicLink(&slot.linkName);
            IoDeleteDevice(device);
        }
        KeReleaseMutex(&slot.lifecycle, FALSE);
        return;
    }
}

} // namespace hwmic
