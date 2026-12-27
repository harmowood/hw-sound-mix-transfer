
/*++

Copyright (c) Microsoft Corporation All Rights Reserved

Module Name:

    mictopo.h

Abstract:

    Declaration of microphone topology miniport.

--*/

#ifndef _SIMPLEAUDIOSAMPLE_HWMICTOPO_H_
#define _SIMPLEAUDIOSAMPLE_HWMICTOPO_H_

#include "basetopo.h"

//=============================================================================
// Classes
//=============================================================================

///////////////////////////////////////////////////////////////////////////////
// CHwMicMiniportTopology
//

#pragma code_seg()
class CHwMicMiniportTopology :
    public CMiniportTopologySimpleAudioSample,
    public IMiniportTopology,
    public CUnknown
{
public:
    DECLARE_STD_UNKNOWN();
    CHwMicMiniportTopology
    (
        _In_opt_    PUNKNOWN                UnknownOuter,
        _In_        PCFILTER_DESCRIPTOR* FilterDesc,
        _In_        USHORT                  DeviceMaxChannels,
        _In_        eDeviceType             DeviceType
    )
        : CUnknown(UnknownOuter),
        CMiniportTopologySimpleAudioSample(FilterDesc, DeviceMaxChannels),
        m_DeviceType(DeviceType)
    {
        ASSERT(m_DeviceType == eHwMicDevice);
    }

    ~CHwMicMiniportTopology();

    IMP_IMiniportTopology;

    NTSTATUS            PropertyHandlerJackDescription
    (
        _In_ PPCPROPERTY_REQUEST  PropertyRequest
    );

    NTSTATUS            PropertyHandlerJackDescription2
    (
        _In_ PPCPROPERTY_REQUEST  PropertyRequest
    );

protected:
    eDeviceType     m_DeviceType;

};

typedef CHwMicMiniportTopology* PCHwMicMiniportTopology;


NTSTATUS
CreateHwMicMiniportTopology(
    _Out_           PUNKNOWN* Unknown,
    _In_            REFCLSID,
    _In_opt_        PUNKNOWN                                UnknownOuter,
    _In_            POOL_FLAGS                              PoolFlags,
    _In_            PUNKNOWN                                UnknownAdapter,
    _In_opt_        PVOID                                   DeviceContext,
    _In_            PENDPOINT_MINIPAIR                      MiniportPair
);

NTSTATUS PropertyHandler_HwMicTopoFilter(_In_ PPCPROPERTY_REQUEST PropertyRequest);

#endif // _SIMPLEAUDIOSAMPLE_HWMICTOPO_H_
