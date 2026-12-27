/*++

Copyright (c) Microsoft Corporation All Rights Reserved

Module Name:

    mictoptable.h

Abstract:

    Declaration of topology tables for the microphone.

--*/

#ifndef _SIMPLEAUDIOSAMPLE_HWMICTOPTABLE_H_
#define _SIMPLEAUDIOSAMPLE_HWMICTOPTABLE_H_

//=============================================================================
static
KSDATARANGE HwMicTopoPinDataRangesBridge[] =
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

//=============================================================================
static
PKSDATARANGE HwMicTopoPinDataRangePointersBridge[] =
{
  &HwMicTopoPinDataRangesBridge[0]
};

//=============================================================================
static
PCPIN_DESCRIPTOR HwMicTopoMiniportPins[] =
{
    // KSPIN_TOPO_MIC
    {
      0,
      0,
      0,                                              // InstanceCount
      NULL,                                           // AutomationTable
      {                                               // KsPinDescriptor
        0,                                            // InterfacesCount
        NULL,                                         // Interfaces
        0,                                            // MediumsCount
        NULL,                                         // Mediums
        SIZEOF_ARRAY(HwMicTopoPinDataRangePointersBridge),     // DataRangesCount
        HwMicTopoPinDataRangePointersBridge,                   // DataRanges
        KSPIN_DATAFLOW_IN,                            // DataFlow
        KSPIN_COMMUNICATION_NONE,                     // Communication
        &KSNODETYPE_MICROPHONE,                       // Category
        NULL,                                         // Name
        0                                             // Reserved
      }
    },

    // KSPIN_TOPO_BRIDGE
    {
      0,
      0,
      0,                                              // InstanceCount
      NULL,                                           // AutomationTable
      {                                               // KsPinDescriptor
        0,                                            // InterfacesCount
        NULL,                                         // Interfaces
        0,                                            // MediumsCount
        NULL,                                         // Mediums
        SIZEOF_ARRAY(HwMicTopoPinDataRangePointersBridge),     // DataRangesCount
        HwMicTopoPinDataRangePointersBridge,                   // DataRanges
        KSPIN_DATAFLOW_OUT,                           // DataFlow
        KSPIN_COMMUNICATION_NONE,                     // Communication
        &KSCATEGORY_AUDIO,                            // Category
        NULL,                                         // Name
        0                                             // Reserved
      }
    }
};

static
PCCONNECTION_DESCRIPTOR HwMicTopoMiniportConnections[] =
{
    { PCFILTER_NODE, KSPIN_TOPO_MIC, PCFILTER_NODE, KSPIN_TOPO_BRIDGE }
};
//=============================================================================
static
PCPROPERTY_ITEM HwMicPropertiesTopoFilter[] =
{
    {
        &KSPROPSETID_Jack,
        KSPROPERTY_JACK_DESCRIPTION,
        KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_HwMicTopoFilter
    },
    {
        &KSPROPSETID_Jack,
        KSPROPERTY_JACK_DESCRIPTION2,
        KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_HwMicTopoFilter
    },
};

DEFINE_PCAUTOMATION_TABLE_PROP(AutomationHwMicTopoFilter, HwMicPropertiesTopoFilter);

//=============================================================================
static
PCFILTER_DESCRIPTOR HwMicTopoMiniportFilterDescriptor =
{
  0,                                            // Version
  &AutomationHwMicTopoFilter,               // AutomationTable
  sizeof(PCPIN_DESCRIPTOR),                     // PinSize
  SIZEOF_ARRAY(HwMicTopoMiniportPins),      // PinCount
  HwMicTopoMiniportPins,                    // Pins
  sizeof(PCNODE_DESCRIPTOR),                    // NodeSize
  0,                                            // NodeCount
  NULL,                                         // Nodes
  SIZEOF_ARRAY(HwMicTopoMiniportConnections),// ConnectionCount
  HwMicTopoMiniportConnections,             // Connections
  0,                                            // CategoryCount
  NULL                                          // Categories
};

#endif // _SIMPLEAUDIOSAMPLE_HWMICTOPTABLE_H_
