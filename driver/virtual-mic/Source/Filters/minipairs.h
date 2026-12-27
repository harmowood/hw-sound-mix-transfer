/*++

Copyright (c) Microsoft Corporation All Rights Reserved

Module Name:

    minipairs.h

Abstract:

    Local audio endpoint filter definitions.
--*/

#ifndef _SIMPLEAUDIOSAMPLE_MINIPAIRS_H_
#define _SIMPLEAUDIOSAMPLE_MINIPAIRS_H_

#include "mictopo.h"
#include "mictoptable.h"
#include "micwavtable.h"


NTSTATUS
CreateMiniportWaveRTSimpleAudioSample
(
    _Out_       PUNKNOWN *,
    _In_        REFCLSID,
    _In_opt_    PUNKNOWN,
    _In_        POOL_FLAGS,
    _In_        PUNKNOWN,
    _In_opt_    PVOID,
    _In_        PENDPOINT_MINIPAIR
);

//
// Capture miniports.
//

/*********************************************************************
* Topology/Wave bridge connection for microphone           *
*                                                                    *
*              +------+    +------+                                  *
*              | Topo |    | Wave |                                  *
*              |      |    |      |                                  *
*  Mic in  --->|0    1|===>|0    1|---> Capture Host Pin             *
*              |      |    |      |                                  *
*              +------+    +------+                                  *
*********************************************************************/
static
PHYSICALCONNECTIONTABLE HwMicTopologyPhysicalConnections[] =
{
    {
        KSPIN_TOPO_BRIDGE,          // TopologyOut
        KSPIN_WAVE_BRIDGE,          // WaveIn
        CONNECTIONTYPE_TOPOLOGY_OUTPUT
    }
};

static
ENDPOINT_MINIPAIR HwMicMiniports =
{
    eHwMicDevice,
    L"TopologyHwMic",                   // make sure this or the template name matches with KSNAME_TopologyHwMic in the inf's [Strings] section
    NULL,                                   // optional template name
    CreateHwMicMiniportTopology,
    &HwMicTopoMiniportFilterDescriptor,
    0, NULL,                                // Interface properties
    L"WaveHwMic",                       // make sure this or the tempalte name matches with KSNAME_WaveHwMic in the inf's [Strings] section
    NULL,                                   // optional template name
    CreateMiniportWaveRTSimpleAudioSample,
    &HwMicWaveMiniportFilterDescriptor,
    0,                                      // Interface properties
    NULL,
    HWMIC_DEVICE_MAX_CHANNELS,
    HwMicPinDeviceFormatsAndModes,
    SIZEOF_ARRAY(HwMicPinDeviceFormatsAndModes),
    HwMicTopologyPhysicalConnections,
    SIZEOF_ARRAY(HwMicTopologyPhysicalConnections),
    ENDPOINT_NO_FLAGS,
};

static
PENDPOINT_MINIPAIR  g_CaptureEndpoints[] =
{
    &HwMicMiniports,
};

#define g_cCaptureEndpoints (SIZEOF_ARRAY(g_CaptureEndpoints))

//=============================================================================
//
// Total miniports = # endpoints * 2 (topology + wave).
//
#define g_MaxMiniports  (g_cCaptureEndpoints * 2)

#endif // _SIMPLEAUDIOSAMPLE_MINIPAIRS_H_
