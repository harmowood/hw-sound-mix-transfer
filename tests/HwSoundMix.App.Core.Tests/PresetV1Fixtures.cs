namespace HwSoundMix.App.Core.Tests;

// Version-1 preset fixtures generated directly by commit 0d95d76's
// AppController.SavePresetAsync (BuildPresetDataLocked + PresetSerializer.Serialize).
// How these fixtures were produced:
//   1. Export commit 0d95d76 via `git archive --format=zip -o temp/preset-v1-0d95d76.zip 0d95d76`
//      and extract to `temp/preset-v1-0d95d76/`.
//   2. Run a small console program referencing `0d95d76`'s `HwSoundMix.App.Core` with synthetic IDs
//      (`syn-mic-1`, `sample-app.exe`, `syn-vmic-1`, `syn-ear-1`) and an in-memory IPresetStore:
//      - `Normal`: 1 microphone + 1 app + 1 virtual mic (TargetAppSourceId=app) + 1 ear,
//        autoReduce=false, row/column mutes, custom volumes (135%, 80%), cell mute and lock.
//      - `Unassigned`: loaded from unassigned entries (null microphoneId/appExeName/deviceId)
//        and re-saved through `0d95d76`'s `SavePresetAsync`.
//      - `Empty`: saved from a freshly constructed empty AppController.
// Contains no personal information, no real device IDs, and no absolute paths.
internal static class PresetV1Fixtures
{
    public const string Normal = """
{
  "version": 1,
  "name": "v1-normal",
  "autoReduce": false,
  "sources": [
    {
      "name": "\u30DE\u30A4\u30AFA",
      "kind": "Microphone",
      "rowMuted": false,
      "microphoneId": "syn-mic-1",
      "appExeName": null
    },
    {
      "name": "sample-app.exe",
      "kind": "App",
      "rowMuted": true,
      "microphoneId": null,
      "appExeName": "sample-app.exe"
    }
  ],
  "destinations": [
    {
      "name": "\u901A\u8A71\u5148A",
      "kind": "VirtualMic",
      "columnMuted": false,
      "deviceId": "syn-vmic-1",
      "targetAppSourceIndex": 1
    },
    {
      "name": "\u81EA\u5206\u306E\u8033",
      "kind": "Ear",
      "columnMuted": true,
      "deviceId": "syn-ear-1",
      "targetAppSourceIndex": null
    }
  ],
  "cells": [
    {
      "sourceIndex": 0,
      "destinationIndex": 0,
      "volumePercent": 135,
      "muted": false,
      "locked": true
    },
    {
      "sourceIndex": 0,
      "destinationIndex": 1,
      "volumePercent": 100,
      "muted": true,
      "locked": false
    },
    {
      "sourceIndex": 1,
      "destinationIndex": 0,
      "volumePercent": 100,
      "muted": true,
      "locked": false
    },
    {
      "sourceIndex": 1,
      "destinationIndex": 1,
      "volumePercent": 80,
      "muted": false,
      "locked": false
    }
  ]
}
""";

    public const string Unassigned = """
{
  "version": 1,
  "name": "v1-unassigned",
  "autoReduce": true,
  "sources": [
    {
      "name": "\u672A\u5272\u5F53\u30DE\u30A4\u30AF",
      "kind": "Microphone",
      "rowMuted": false,
      "microphoneId": null,
      "appExeName": null
    },
    {
      "name": "\u672A\u5272\u5F53\u30A2\u30D7\u30EA",
      "kind": "App",
      "rowMuted": true,
      "microphoneId": null,
      "appExeName": null
    }
  ],
  "destinations": [
    {
      "name": "\u672A\u5272\u5F53\u4EEE\u60F3\u30DE\u30A4\u30AF",
      "kind": "VirtualMic",
      "columnMuted": false,
      "deviceId": null,
      "targetAppSourceIndex": 1
    },
    {
      "name": "\u81EA\u5206\u306E\u8033",
      "kind": "Ear",
      "columnMuted": false,
      "deviceId": null,
      "targetAppSourceIndex": null
    }
  ],
  "cells": [
    {
      "sourceIndex": 0,
      "destinationIndex": 0,
      "volumePercent": 100,
      "muted": true,
      "locked": false
    },
    {
      "sourceIndex": 0,
      "destinationIndex": 1,
      "volumePercent": 90,
      "muted": false,
      "locked": true
    },
    {
      "sourceIndex": 1,
      "destinationIndex": 0,
      "volumePercent": 100,
      "muted": true,
      "locked": false
    },
    {
      "sourceIndex": 1,
      "destinationIndex": 1,
      "volumePercent": 100,
      "muted": true,
      "locked": false
    }
  ]
}
""";

    public const string Empty = """
{
  "version": 1,
  "name": "v1-empty",
  "autoReduce": true,
  "sources": [],
  "destinations": [],
  "cells": []
}
""";
}
