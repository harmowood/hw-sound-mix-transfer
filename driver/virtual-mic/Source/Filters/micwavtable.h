/*++

Copyright (c) Microsoft Corporation All Rights Reserved

Module Name:

    micwavtable.h

Abstract:-

    Declaration of wave miniport tables for the microphone.

--*/

#ifndef _SIMPLEAUDIOSAMPLE_HWMICWAVTABLE_H_
#define _SIMPLEAUDIOSAMPLE_HWMICWAVTABLE_H_

#define HWMIC_DEVICE_MAX_CHANNELS 1
#define HWMIC_BITS_PER_SAMPLE    16
#define HWMIC_RAW_SAMPLE_RATE    48000
//=============================================================================
static
KSDATAFORMAT_WAVEFORMATEXTENSIBLE HwMicPinSupportedDeviceFormats[] =
{
    // 48 kHz, mono, signed 16-bit PCM
    {
        {
            sizeof(KSDATAFORMAT_WAVEFORMATEXTENSIBLE),
            0,
            0,
            0,
            STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
            STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
        },
        {
            {
                WAVE_FORMAT_EXTENSIBLE,
                HWMIC_DEVICE_MAX_CHANNELS,
                HWMIC_RAW_SAMPLE_RATE,
                96000,
                2,
                HWMIC_BITS_PER_SAMPLE,
                sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)
            },
            HWMIC_BITS_PER_SAMPLE,
            KSAUDIO_SPEAKER_MONO,
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM)
        }
    }
};

//
// Supported modes (only on streaming pins).
//
static
MODE_AND_DEFAULT_FORMAT HwMicPinSupportedDeviceModes[] =
{
    {
        STATIC_AUDIO_SIGNALPROCESSINGMODE_RAW,
        &HwMicPinSupportedDeviceFormats[0].DataFormat
    }
};

//
// The entries here must follow the same order as the filter's pin
// descriptor array.
//
static
PIN_DEVICE_FORMATS_AND_MODES HwMicPinDeviceFormatsAndModes[] =
{
    {
        BridgePin,
        NULL,
        0,
        NULL,
        0
    },
    {
        SystemCapturePin,
        HwMicPinSupportedDeviceFormats,
        SIZEOF_ARRAY(HwMicPinSupportedDeviceFormats),
        HwMicPinSupportedDeviceModes,
        SIZEOF_ARRAY(HwMicPinSupportedDeviceModes)
    }
};

//=============================================================================
// Data ranges
//
// See CMiniportWaveRT::DataRangeIntersection.
//
static
KSDATARANGE_AUDIO HwMicPinDataRangesRawStream[] =
{
    {
        {
            sizeof(KSDATARANGE_AUDIO),
            KSDATARANGE_ATTRIBUTES,         // An attributes list follows this data range
            0,
            0,
            STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
            STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
        },
        HWMIC_DEVICE_MAX_CHANNELS,
        HWMIC_BITS_PER_SAMPLE,
        HWMIC_BITS_PER_SAMPLE,
        HWMIC_RAW_SAMPLE_RATE,
        HWMIC_RAW_SAMPLE_RATE
    },
};

static
PKSDATARANGE HwMicPinDataRangePointersStream[] =
{
    // All supported device formats should be listed in the DataRange.
    PKSDATARANGE(&HwMicPinDataRangesRawStream[0]),
    PKSDATARANGE(&PinDataRangeAttributeList),
};

//=============================================================================
static
KSDATARANGE HwMicPinDataRangesBridge[] =
{
    {
        sizeof(KSDATARANGE),
        0,
        0,
        0,
        STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
        STATICGUIDOF(KSDATAFORMAT_SUBTYPE_ANALOG),
        STATICGUIDOF(KSDATAFORMAT_SPECIFIER_NONE)
    }
};

static
PKSDATARANGE HwMicPinDataRangePointersBridge[] =
{
    &HwMicPinDataRangesBridge[0]
};

//=============================================================================
static
PCPIN_DESCRIPTOR HwMicWaveMiniportPins[] =
{
    // Wave In Bridge Pin (Capture - From Topology) KSPIN_WAVE_BRIDGE
    {
        0,
        0,
        0,
        NULL,
        {
            0,
            NULL,
            0,
            NULL,
            SIZEOF_ARRAY(HwMicPinDataRangePointersBridge),
            HwMicPinDataRangePointersBridge,
            KSPIN_DATAFLOW_IN,
            KSPIN_COMMUNICATION_NONE,
            &KSCATEGORY_AUDIO,
            NULL,
            0
        }
    },
    // Wave In Streaming Pin (Capture) KSPIN_WAVE_HOST
    {
        MAX_INPUT_STREAMS,
        MAX_INPUT_STREAMS,
        0,
        NULL,
        {
            0,
            NULL,
            0,
            NULL,
            SIZEOF_ARRAY(HwMicPinDataRangePointersStream),
            HwMicPinDataRangePointersStream,
            KSPIN_DATAFLOW_OUT,
            KSPIN_COMMUNICATION_SINK,
            &KSCATEGORY_AUDIO,
            &KSAUDFNAME_RECORDING_CONTROL,
            0
        }
    }
};

//=============================================================================
static
PCNODE_DESCRIPTOR HwMicWaveMiniportNodes[] =
{
    // KSNODE_WAVE_ADC
    {
        0,                      // Flags
        NULL,                   // AutomationTable
        &KSNODETYPE_ADC,        // Type
        NULL                    // Name
    }
};

//=============================================================================
static
PCCONNECTION_DESCRIPTOR HwMicWaveMiniportConnections[] =
{
    { PCFILTER_NODE,        KSPIN_WAVE_BRIDGE,      KSNODE_WAVE_ADC,     1 },
    { KSNODE_WAVE_ADC,      0,                      PCFILTER_NODE,       KSPIN_WAVEIN_HOST },
};

//=============================================================================

static
SIMPLEAUDIOSAMPLE_PROPERTY_ITEM PropertiesHwMicWaveFilter[] =
{
    {
        {
            &KSPROPSETID_Pin,
            KSPROPERTY_PIN_PROPOSEDATAFORMAT,
            KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_BASICSUPPORT,
            PropertyHandler_WaveFilter,
        },
        0,
        0,
        NULL,
        NULL,
        NULL,
        NULL,
        0
    },
    {
        {
            &KSPROPSETID_Pin,
            KSPROPERTY_PIN_PROPOSEDATAFORMAT2,
            KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT,
            PropertyHandler_WaveFilter,
        },
        0,
        0,
        NULL,
        NULL,
        NULL,
        NULL,
        0
    },
};

DEFINE_PCAUTOMATION_TABLE_PROP(AutomationHwMicWaveFilter, PropertiesHwMicWaveFilter);

//=============================================================================
static
PCFILTER_DESCRIPTOR HwMicWaveMiniportFilterDescriptor =
{
    0,                                              // Version
    &AutomationHwMicWaveFilter,                  // AutomationTable
    sizeof(PCPIN_DESCRIPTOR),                       // PinSize
    SIZEOF_ARRAY(HwMicWaveMiniportPins),         // PinCount
    HwMicWaveMiniportPins,                       // Pins
    sizeof(PCNODE_DESCRIPTOR),                      // NodeSize
    SIZEOF_ARRAY(HwMicWaveMiniportNodes),        // NodeCount
    HwMicWaveMiniportNodes,                      // Nodes
    SIZEOF_ARRAY(HwMicWaveMiniportConnections),  // ConnectionCount
    HwMicWaveMiniportConnections,                // Connections
    0,                                              // CategoryCount
    NULL                                            // Categories  - use defaults (audio and capture)
};

#endif // _SIMPLEAUDIOSAMPLE_HWMICWAVTABLE_H_
