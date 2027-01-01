// SPDX-License-Identifier: MS-PL
#include "definitions.h"
#include <ks.h>
#include "endpoints.h"
#include "minwavert.h"
#include "minwavertstream.h"
#include "Control.h"

#define MINWAVERTSTREAM_POOLTAG 'SRWM'

#pragma code_seg()
namespace {

constexpr uint64_t TicksPerSecond = 10000000;

uint64_t ScaleTime(uint64_t value, uint64_t from, uint64_t to)
{
    return value / from * to + (value % from) * to / from;
}

// All users are passive paths. The timer never waits for a state transition.
class StateGuard {
public:
    explicit StateGuard(KMUTEX& mutex) : mutex_(mutex)
    {
        KeWaitForSingleObject(&mutex_, Executive, KernelMode, FALSE, nullptr);
    }
    ~StateGuard() { KeReleaseMutex(&mutex_, FALSE); }
    StateGuard(const StateGuard&) = delete;
    StateGuard& operator=(const StateGuard&) = delete;
private:
    KMUTEX& mutex_;
};

} // namespace

CMiniportWaveRTStream::~CMiniportWaveRTStream()
{
    {
        StateGuard guard(m_StateMutex);
        ReleaseBuffer(); // includes STOP and waiting for the last callback
    }

    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    while (!IsListEmpty(&m_NotificationList)) {
        const auto link = RemoveHeadList(&m_NotificationList);
        KeReleaseSpinLock(&m_PositionSpinLock, irql);
        ExFreePoolWithTag(CONTAINING_RECORD(link, NotificationListEntry, ListEntry),
                          MINWAVERTSTREAM_POOLTAG);
        KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    }
    KeReleaseSpinLock(&m_PositionSpinLock, irql);

    if (m_pMiniport) {
        if (m_bUnregisterStream) m_pMiniport->StreamClosed(m_ulPin, this);
        m_pMiniport->Release();
    }
}

NTSTATUS CMiniportWaveRTStream::Init(
    _In_ PCMiniportWaveRT Miniport_,
    _In_ PPORTWAVERTSTREAM PortStream_,
    _In_ ULONG Pin_,
    _In_ BOOLEAN Capture_,
    _In_ PKSDATAFORMAT DataFormat_,
    _In_ GUID SignalProcessingMode)
{
    m_Slot = Miniport_ ? static_cast<hwmic::MicSlot*>(Miniport_->m_DeviceContext) : nullptr;
    // Even a failed Init is followed by Release and destruction.
    KeInitializeMutex(&m_StateMutex, 0);
    KeInitializeSpinLock(&m_PositionSpinLock);
    InitializeListHead(&m_NotificationList);
    UNREFERENCED_PARAMETER(SignalProcessingMode);
    if (!m_Slot || !PortStream_ || !Capture_ || !GetWaveFormatEx(DataFormat_))
        return STATUS_INVALID_PARAMETER;

    LARGE_INTEGER frequency;
    KeQueryPerformanceCounter(&frequency);
    if (frequency.QuadPart <= 0) return STATUS_DEVICE_CONFIGURATION_ERROR;
    m_Frequency = static_cast<uint64_t>(frequency.QuadPart);

    // A client may retain a stopped stream across PnP. Even reallocating
    // its buffer must not attach it to a new device incarnation.
    KIRQL irql;
    KeAcquireSpinLock(&m_Slot->queueLock, &irql);
    m_Epoch = m_Slot->microphone.activeEpoch();
    KeReleaseSpinLock(&m_Slot->queueLock, irql);
    if (!m_Epoch) return STATUS_DEVICE_REMOVED;

    m_pPortStream = PortStream_;
    m_pMiniport = Miniport_;
    m_pMiniport->AddRef();
    m_ulPin = Pin_;
    m_bCapture = Capture_;
    const NTSTATUS status = m_pMiniport->StreamCreated(m_ulPin, this);
    if (NT_SUCCESS(status)) m_bUnregisterStream = TRUE;
    return status;
}

#pragma code_seg("PAGE")
STDMETHODIMP_(NTSTATUS)
CMiniportWaveRTStream::NonDelegatingQueryInterface
( 
    _In_ REFIID  Interface,
    _COM_Outptr_ PVOID * Object 
)
/*++

Routine Description:

  QueryInterface

Arguments:

  Interface - GUID

  Object - interface pointer to be returned

Return Value:

  NT status code.

--*/
{
    PAGED_CODE();

    ASSERT(Object);

    if (IsEqualGUIDAligned(Interface, IID_IUnknown))
    {
        *Object = PVOID(PUNKNOWN(PMINIPORTWAVERTSTREAM(this)));
    }
    else if (IsEqualGUIDAligned(Interface, IID_IMiniportWaveRTStream))
    {
        *Object = PVOID(PMINIPORTWAVERTSTREAM(this));
    }
    else if (IsEqualGUIDAligned(Interface, IID_IMiniportWaveRTStreamNotification))
    {
        *Object = PVOID(PMINIPORTWAVERTSTREAMNOTIFICATION(this));
    }
    else if (IsEqualGUIDAligned(Interface, IID_IMiniportWaveRTInputStream) && (this->m_bCapture))
    {
        // This interface is supported only on capture streams
        *Object = PVOID(PMINIPORTWAVERTINPUTSTREAM(this));
    }
    else
    {
        *Object = NULL;
    }

    if (*Object)
    {
        PUNKNOWN(*Object)->AddRef();
        return STATUS_SUCCESS;
    }

    return STATUS_INVALID_PARAMETER;
} // NonDelegatingQueryInterface

//=============================================================================

#pragma code_seg()
NTSTATUS CMiniportWaveRTStream::AllocateBufferWithNotification(
    _In_ ULONG count, _In_ ULONG bytes, _Out_ PMDL* mdl, _Out_ ULONG* actual,
    _Out_ ULONG* offset, _Out_ MEMORY_CACHING_TYPE* cache)
{
    return Allocate(hwmic::bufferLayout(bytes, true, count), mdl, actual, offset, cache);
}

NTSTATUS CMiniportWaveRTStream::AllocateAudioBuffer(
    _In_ ULONG bytes, _Out_ PMDL* mdl, _Out_ ULONG* actual,
    _Out_ ULONG* offset, _Out_ MEMORY_CACHING_TYPE* cache)
{
    return Allocate(hwmic::bufferLayout(bytes, false, 0), mdl, actual, offset, cache);
}

NTSTATUS CMiniportWaveRTStream::Allocate(hwmic::Layout layout, PMDL* mdl, ULONG* actual,
                                         ULONG* offset, MEMORY_CACHING_TYPE* cache)
{
    *mdl = nullptr;
    *actual = *offset = 0;
    *cache = MmCached;
    if (!layout.frames) return STATUS_INVALID_PARAMETER;
    // Bound the worst-case nonpaged allocation and work under the spin locks.
    if (layout.frames > 2 * hwmic::SampleRate) return STATUS_INSUFFICIENT_RESOURCES;

    StateGuard guard(m_StateMutex);
    if (m_Mdl) return STATUS_INVALID_DEVICE_STATE;
    const ULONG bytes = layout.frames * 2;
    PHYSICAL_ADDRESS high{};
    high.LowPart = MAXULONG;
    const auto pages = m_pPortStream->AllocatePagesForMdl(high, bytes);
    if (!pages) return STATUS_INSUFFICIENT_RESOURCES;
    if (MmGetMdlByteCount(pages) < bytes || MmGetMdlByteOffset(pages) != 0) {
        m_pPortStream->FreePagesFromMdl(pages);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    const auto buffer = m_pPortStream->MapAllocatedPages(pages, MmCached);
    if (!buffer) {
        m_pPortStream->FreePagesFromMdl(pages);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    // The user mapping can include the final page's padding.
    RtlZeroMemory(buffer, MmGetMdlByteCount(pages));

    NTSTATUS status = STATUS_SUCCESS;
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    KeAcquireSpinLockAtDpcLevel(&m_Slot->queueLock);
    if (m_Epoch != m_Slot->microphone.activeEpoch())
        status = STATUS_DEVICE_REMOVED;
    else if (!m_Capture.bind(m_Slot->microphone, static_cast<int16_t*>(buffer), layout))
        status = STATUS_INVALID_DEVICE_STATE;
    else {
        m_Layout = layout;
        m_Mdl = pages;
        m_Buffer = buffer;
    }
    KeReleaseSpinLockFromDpcLevel(&m_Slot->queueLock);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);

    if (!NT_SUCCESS(status)) {
        m_pPortStream->UnmapAllocatedPages(buffer, pages);
        m_pPortStream->FreePagesFromMdl(pages);
        return status;
    }
    *mdl = pages;
    *actual = bytes;
    return STATUS_SUCCESS;
}

void CMiniportWaveRTStream::FreeBufferWithNotification(_In_ PMDL mdl, _In_ ULONG bytes)
{
    FreeAudioBuffer(mdl, bytes);
}

void CMiniportWaveRTStream::FreeAudioBuffer(_In_opt_ PMDL mdl, _In_ ULONG bytes)
{
    UNREFERENCED_PARAMETER(bytes);
    StateGuard guard(m_StateMutex);
    if (mdl && mdl == m_Mdl) ReleaseBuffer();
}

void CMiniportWaveRTStream::ReleaseBuffer()
{
    ChangeState(KSSTATE_STOP);
    if (!m_Mdl) return;

    // No callback remains. Detach under the position lock before unmapping
    // so even a racing position or packet query cannot access freed pages.
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    const auto pages = m_Mdl;
    const auto buffer = m_Buffer;
    m_Capture = hwmic::Capture{};
    m_Layout = {};
    m_Mdl = nullptr;
    m_Buffer = nullptr;
    KeReleaseSpinLock(&m_PositionSpinLock, irql);
    m_pPortStream->UnmapAllocatedPages(buffer, pages);
    m_pPortStream->FreePagesFromMdl(pages);
}

NotificationListEntry* CMiniportWaveRTStream::FindEvent(PKEVENT event)
{
    for (auto link = m_NotificationList.Flink; link != &m_NotificationList; link = link->Flink) {
        auto entry = CONTAINING_RECORD(link, NotificationListEntry, ListEntry);
        if (entry->NotificationEvent == event) return entry;
    }
    return nullptr;
}

NTSTATUS CMiniportWaveRTStream::RegisterNotificationEvent(_In_ PKEVENT event)
{
    if (!event) return STATUS_INVALID_PARAMETER;
    auto entry = static_cast<NotificationListEntry*>(ExAllocatePool2(
        POOL_FLAG_NON_PAGED, sizeof(NotificationListEntry), MINWAVERTSTREAM_POOLTAG));
    if (!entry) return STATUS_INSUFFICIENT_RESOURCES;
    entry->NotificationEvent = event;

    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    const bool duplicate = FindEvent(event) != nullptr;
    if (!duplicate) InsertTailList(&m_NotificationList, &entry->ListEntry);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);
    if (duplicate) {
        ExFreePoolWithTag(entry, MINWAVERTSTREAM_POOLTAG);
        return STATUS_UNSUCCESSFUL;
    }
    return STATUS_SUCCESS;
}

NTSTATUS CMiniportWaveRTStream::UnregisterNotificationEvent(_In_ PKEVENT event)
{
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    auto entry = FindEvent(event);
    if (entry) RemoveEntryList(&entry->ListEntry);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);
    if (!entry) return STATUS_NOT_FOUND;
    ExFreePoolWithTag(entry, MINWAVERTSTREAM_POOLTAG);
    return STATUS_SUCCESS;
}

#pragma code_seg("PAGE")
NTSTATUS CMiniportWaveRTStream::GetClockRegister
(
    _Out_ PKSRTAUDIO_HWREGISTER Register_
)
{
    UNREFERENCED_PARAMETER(Register_);

    PAGED_CODE();

    return STATUS_NOT_IMPLEMENTED;
}

//=============================================================================

#pragma code_seg("PAGE")
NTSTATUS CMiniportWaveRTStream::GetPositionRegister
(
    _Out_ PKSRTAUDIO_HWREGISTER Register_
)
{
    UNREFERENCED_PARAMETER(Register_);

    PAGED_CODE();

    return STATUS_NOT_IMPLEMENTED;
}

//=============================================================================

#pragma code_seg("PAGE")
VOID CMiniportWaveRTStream::GetHWLatency
(
    _Out_ PKSRTAUDIO_HWLATENCY  Latency_
)
{
    PAGED_CODE();

    ASSERT(Latency_);

    Latency_->ChipsetDelay = 0;
    Latency_->CodecDelay = 0;
    Latency_->FifoSize = 0;
}

//=============================================================================

#pragma code_seg("PAGE")
NTSTATUS CMiniportWaveRTStream::SetFormat
(
    _In_    KSDATAFORMAT    *DataFormat_
)
{
    UNREFERENCED_PARAMETER(DataFormat_);

    PAGED_CODE();

    return STATUS_NOT_SUPPORTED;
}

#pragma code_seg()
uint64_t CMiniportWaveRTStream::Now() const
{
    const auto qpc = KeQueryPerformanceCounter(nullptr);
    return ScaleTime(static_cast<uint64_t>(qpc.QuadPart), m_Frequency, TicksPerSecond);
}

NTSTATUS CMiniportWaveRTStream::GetPosition(_Out_ KSAUDIO_POSITION* position)
{
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    KeAcquireSpinLockAtDpcLevel(&m_Slot->queueLock);
    NTSTATUS status = STATUS_SUCCESS;
    if (m_Epoch != m_Slot->microphone.activeEpoch())
        status = STATUS_DEVICE_REMOVED;
    else if (!m_Mdl)
        status = STATUS_INVALID_DEVICE_STATE;
    else if (m_KsState == KSSTATE_RUN)
        m_Capture.update(m_Slot->microphone, Now());
    const ULONG bytes = NT_SUCCESS(status) ? m_Capture.position() * 2 : 0;
    KeReleaseSpinLockFromDpcLevel(&m_Slot->queueLock);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);
    position->PlayOffset = position->WriteOffset = bytes;
    return status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS CMiniportWaveRTStream::GetReadPacket(
    _Out_ ULONG* PacketNumber, _Out_ DWORD* Flags,
    _Out_ ULONG64* PerformanceCounterValue, _Out_ BOOL* MoreData)
{
    uint64_t number = 0;
    NTSTATUS status;
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    KeAcquireSpinLockAtDpcLevel(&m_Slot->queueLock);
    if (m_Epoch != m_Slot->microphone.activeEpoch())
        status = STATUS_DEVICE_REMOVED;
    else if (!m_Layout.packetFrames)
        status = STATUS_NOT_SUPPORTED;
    else if (m_KsState < KSSTATE_PAUSE)
        status = STATUS_INVALID_DEVICE_STATE;
    else
        status = hwmic::ToStatus(m_Capture.readPacket(m_Slot->microphone, number));
    const auto timestamp = m_Capture.packetTime();
    KeReleaseSpinLockFromDpcLevel(&m_Slot->queueLock);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);

    *PacketNumber = static_cast<ULONG>(number);
    *PerformanceCounterValue = NT_SUCCESS(status) ? ScaleTime(timestamp, TicksPerSecond, m_Frequency) : 0;
    *Flags = 0;
    *MoreData = FALSE;
    return status;
}

NTSTATUS CMiniportWaveRTStream::SetState(_In_ KSSTATE state)
{
    StateGuard guard(m_StateMutex);
    return ChangeState(state);
}

NTSTATUS CMiniportWaveRTStream::ChangeState(KSSTATE state)
{
    if (!m_Slot) return STATUS_INVALID_DEVICE_STATE;
    // The state mutex serializes writers through timer teardown. Only the
    // passive path allocates a timer, and only when entering a notified RUN.
    if (state < KSSTATE_STOP || state > KSSTATE_RUN) return STATUS_INVALID_PARAMETER;
    const bool entering = state == KSSTATE_RUN && m_KsState != KSSTATE_RUN;
    PEX_TIMER timer = nullptr;
    if (entering && m_Layout.packetFrames) {
        timer = ExAllocateTimer(TimerNotifyRT, this, EX_TIMER_HIGH_RESOLUTION);
        if (!timer) return STATUS_INSUFFICIENT_RESOURCES;
    }

    NTSTATUS status = STATUS_SUCCESS;
    KIRQL irql;
    KeAcquireSpinLock(&m_PositionSpinLock, &irql);
    KeAcquireSpinLockAtDpcLevel(&m_Slot->queueLock);
    if (state == KSSTATE_RUN) {
        if (m_Epoch != m_Slot->microphone.activeEpoch())
            status = STATUS_DEVICE_REMOVED;
        else if (entering) {
            if (!m_Mdl || !m_Capture.run(m_Slot->microphone, Now()))
                status = STATUS_INVALID_DEVICE_STATE;
            else
                m_Timer = timer;
        }
    } else {
        if (state == KSSTATE_STOP)
            m_Capture.stop(m_Slot->microphone, m_KsState == KSSTATE_RUN ? Now() : 0);
        else if (m_KsState == KSSTATE_RUN)
            m_Capture.pause(m_Slot->microphone, Now());
        timer = m_Timer;
        m_Timer = nullptr;
    }
    if (NT_SUCCESS(status)) m_KsState = state;
    KeReleaseSpinLockFromDpcLevel(&m_Slot->queueLock);
    KeReleaseSpinLock(&m_PositionSpinLock, irql);

    if (timer) {
        if (entering && NT_SUCCESS(status)) {
            // Poll every ms. Only complete frame intervals trigger events.
            ExSetTimer(timer, -10000, 10000, nullptr);
        } else {
            // Cancel and wait only for this timer, at PASSIVE_LEVEL.
            ExDeleteTimer(timer, TRUE, TRUE, nullptr);
        }
    }
    return status;
}

_Use_decl_annotations_
void TimerNotifyRT(PEX_TIMER timer, PVOID context)
{
    const auto stream = static_cast<CMiniportWaveRTStream*>(context);
    if (!stream) return;
    KeAcquireSpinLockAtDpcLevel(&stream->m_PositionSpinLock);
    if (stream->m_KsState == KSSTATE_RUN && stream->m_Mdl && stream->m_Timer == timer) {
        KeAcquireSpinLockAtDpcLevel(&stream->m_Slot->queueLock);
        const bool removed = stream->m_Epoch != stream->m_Slot->microphone.activeEpoch();
        if (!removed) stream->m_Capture.update(stream->m_Slot->microphone, stream->Now());
        const bool notify = stream->m_Capture.takeNotification(stream->m_Slot->microphone);
        KeReleaseSpinLockFromDpcLevel(&stream->m_Slot->queueLock);

        if (removed) {
            // A retained stream cannot resume after PnP stop. The passive
            // state path still owns the timer and waits before freeing it.
            ExCancelTimer(timer, nullptr);
        } else if (notify) {
            auto head = &stream->m_NotificationList;
            for (auto link = head->Flink; link != head; link = link->Flink) {
                auto entry = CONTAINING_RECORD(link, NotificationListEntry, ListEntry);
                KeSetEvent(entry->NotificationEvent, IO_NO_INCREMENT, FALSE);
            }
        }
    }
    KeReleaseSpinLockFromDpcLevel(&stream->m_PositionSpinLock);
}
