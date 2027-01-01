/*++

Copyright (c) Microsoft Corporation All Rights Reserved

Module Name:

    minwavertstream.h

Abstract:

    Definition of wavert miniport class.
--*/

#ifndef _SIMPLEAUDIOSAMPLE_MINWAVERTSTREAM_H_
#define _SIMPLEAUDIOSAMPLE_MINWAVERTSTREAM_H_

#include "Control.h"

//
// Structure to store notifications events in a protected list
//
typedef struct _NotificationListEntry
{
    LIST_ENTRY  ListEntry;
    PKEVENT     NotificationEvent;
} NotificationListEntry;

EXT_CALLBACK   TimerNotifyRT;

//=============================================================================
// Referenced Forward
//=============================================================================
class CMiniportWaveRT;
typedef CMiniportWaveRT *PCMiniportWaveRT;

//=============================================================================
// Classes
//=============================================================================
///////////////////////////////////////////////////////////////////////////////
// CMiniportWaveRTStream 
// 
class CMiniportWaveRTStream : 
    public IMiniportWaveRTStreamNotification,
    public IMiniportWaveRTInputStream,
    public CUnknown
{
public:
    DECLARE_STD_UNKNOWN();
    DEFINE_STD_CONSTRUCTOR(CMiniportWaveRTStream);
    ~CMiniportWaveRTStream();

    IMP_IMiniportWaveRTStream;
    IMP_IMiniportWaveRTStreamNotification;
    IMP_IMiniportWaveRTInputStream;

    NTSTATUS                    Init
    ( 
        _In_  PCMiniportWaveRT    Miniport,
        _In_  PPORTWAVERTSTREAM   Stream,
        _In_  ULONG               Channel,
        _In_  BOOLEAN             Capture,
        _In_  PKSDATAFORMAT       DataFormat,
        _In_  GUID                SignalProcessingMode
    );

    friend EXT_CALLBACK TimerNotifyRT;

private:
    PPORTWAVERTSTREAM m_pPortStream = nullptr;
    CMiniportWaveRT* m_pMiniport = nullptr;
    ULONG m_ulPin = 0;
    BOOLEAN m_bCapture = FALSE;
    BOOLEAN m_bUnregisterStream = FALSE;

    // State changes and buffer lifetime are serialized at PASSIVE_LEVEL.
    // DPC and position queries only use the position and queue spin locks.
    KMUTEX m_StateMutex;
    KSPIN_LOCK m_PositionSpinLock;
    LIST_ENTRY m_NotificationList;
    PEX_TIMER m_Timer = nullptr;
    KSSTATE m_KsState = KSSTATE_STOP;
    PMDL m_Mdl = nullptr;
    PVOID m_Buffer = nullptr;
    hwmic::MicSlot* m_Slot = nullptr;
    uint64_t m_Epoch = 0;
    uint64_t m_Frequency = 0;
    hwmic::Layout m_Layout{};
    hwmic::Capture m_Capture;

    uint64_t Now() const;
    NTSTATUS Allocate(hwmic::Layout layout, PMDL* mdl, ULONG* actual,
                      ULONG* offset, MEMORY_CACHING_TYPE* cache);
    void ReleaseBuffer();
    NTSTATUS ChangeState(KSSTATE state);
    NotificationListEntry* FindEvent(PKEVENT event);
};
typedef CMiniportWaveRTStream *PCMiniportWaveRTStream;
#endif // _SIMPLEAUDIOSAMPLE_MINWAVERTSTREAM_H_
