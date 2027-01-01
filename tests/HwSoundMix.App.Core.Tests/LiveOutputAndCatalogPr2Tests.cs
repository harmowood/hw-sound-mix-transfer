using System.Collections.Concurrent;
using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Core.Tests;

[TestClass]
public sealed class LiveOutputAndCatalogPr2Tests
{
    [TestMethod]
    public void TransferPermit_IsRevokedAndIsEnabledCheckParentChainUnderSharedGate()
    {
        bool gapCalled = false;
        var root = new TransferPermit(gapExceeded: () => { gapCalled = true; return true; });
        var sending = new TransferPermit(root);
        var col = new TransferPermit(sending);

        Assert.IsTrue(root.TryActivate());
        Assert.IsTrue(sending.TryActivate());

        // Before TryActivate on column: not revoked, not enabled (normal before registration commit).
        Assert.IsFalse(col.IsRevoked());
        Assert.IsFalse(col.IsEnabled());
        Assert.IsFalse(gapCalled, "IsRevoked/IsEnabled must not run gap check side effects.");

        Assert.IsTrue(col.TryActivate());
        Assert.IsFalse(col.IsRevoked());
        Assert.IsTrue(col.IsEnabled());

        // Parent revocation propagates immediately to child.
        sending.Revoke();
        Assert.IsTrue(sending.IsRevoked());
        Assert.IsFalse(sending.IsEnabled());
        Assert.IsTrue(col.IsRevoked());
        Assert.IsFalse(col.IsEnabled());
        Assert.IsFalse(root.IsRevoked());
        Assert.IsTrue(root.IsEnabled());

        // Root revocation propagates to all descendants.
        var ear = new TransferPermit(root);
        Assert.IsTrue(ear.TryActivate());
        Assert.IsTrue(ear.IsEnabled());
        root.Revoke();
        Assert.IsTrue(ear.IsRevoked());
        Assert.IsFalse(ear.IsEnabled());
        Assert.IsFalse(gapCalled);
    }

    [TestMethod]
    public void Cond01_02_CatalogValidationDisambiguationAndVirtualMicDosQuery()
    {
        // Playback devices: invalid/empty/NUL IDs skipped, raw ID preserved, duplicate names disambiguated for display only.
        var endpoints = new PlaybackEndpointCandidate[]
        {
            new(null, "Broken Null"),
            new("   ", "Broken Blank"),
            new("bad\0id", "Broken Embedded Nul"),
            new("{0.0.0.00000000}.{aaaa-111111}", "Headphones"),
            new("{0.0.0.00000000}.{bbbb-222222}", "Headphones"),
            new("{0.0.0.00000000}.{cccc-333333}", "  "),
        };

        IReadOnlyList<OutputDeviceInfo> playbacks = DestinationCatalogBuilder.BuildPlaybackDevices(endpoints);
        Assert.HasCount(3, playbacks);

        Assert.AreEqual("{0.0.0.00000000}.{aaaa-111111}", playbacks[0].Id);
        Assert.AreEqual("{0.0.0.00000000}.{bbbb-222222}", playbacks[1].Id);
        Assert.AreEqual("{0.0.0.00000000}.{cccc-333333}", playbacks[2].Id);
        Assert.AreNotEqual(playbacks[0].Name, playbacks[1].Name);
        StringAssert.Contains(playbacks[0].Name, "Headphones");
        StringAssert.Contains(playbacks[0].Name, "11111}");
        StringAssert.Contains(playbacks[1].Name, "22222}");
        Assert.AreEqual(playbacks[2].Id, playbacks[2].Name);
        Assert.IsTrue(playbacks.All(p => p.Kind == DestinationKind.Ear && !p.IsPlaceholder));

        // ParseFirstDosTarget takes ONLY the first current mapping and ignores older mappings after NUL.
        Assert.AreEqual(
            DestinationValidator.VirtualMicDosTarget,
            DestinationValidator.ParseFirstDosTarget(@"\Device\HwSoundMixMic1" + "\0" + @"\Device\OldTarget" + "\0\0"));
        Assert.AreEqual(
            @"\Device\Other",
            DestinationValidator.ParseFirstDosTarget(@"\Device\Other" + "\0" + @"\Device\HwSoundMixMic1" + "\0\0"));
        Assert.IsNull(DestinationValidator.ParseFirstDosTarget("\0\0"));

        // Virtual mic catalog: NotFound -> 0 items (no error), matching first target -> 1 item, mismatch/failure -> exception.
        IReadOnlyList<OutputDeviceInfo> none = DestinationCatalogBuilder.BuildVirtualMics(new DosDeviceQueryResult(DosDeviceQueryStatus.NotFound));
        Assert.IsEmpty(none);

        IReadOnlyList<OutputDeviceInfo> found = DestinationCatalogBuilder.BuildVirtualMics(
            new DosDeviceQueryResult(DosDeviceQueryStatus.Found, DestinationValidator.VirtualMicDosTarget));
        Assert.HasCount(1, found);
        Assert.AreEqual(DestinationValidator.VirtualMicDeviceId, found[0].Id);
        Assert.AreEqual(DestinationValidator.VirtualMicDisplayName, found[0].Name);
        Assert.AreEqual(DestinationKind.VirtualMic, found[0].Kind);
        Assert.IsFalse(found[0].IsPlaceholder);

        Assert.ThrowsExactly<DestinationCatalogException>(() =>
            DestinationCatalogBuilder.BuildVirtualMics(new DosDeviceQueryResult(DosDeviceQueryStatus.Found, @"\Device\Other")));
        Assert.ThrowsExactly<DestinationCatalogException>(() =>
            DestinationCatalogBuilder.BuildVirtualMics(new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, ErrorCode: 5)));

        // LiveDestinationCatalog keeps Ear independent when virtual mic query fails!
        var liveCatalog = new LiveDestinationCatalog(
            () => [new PlaybackEndpointCandidate("ear-real-1", "Speakers")],
            new FakeDosDeviceQuery(new DosDeviceQueryResult(DosDeviceQueryStatus.Failed, ErrorCode: 5)));

        using var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(),
            new FakeOutputFactory(),
            new FakeSourceCatalog(),
            liveCatalog,
            new InMemoryPresetStore(),
            new FakeClock());

        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        OverlaySnapshot ov = controller.GetSnapshot().Overlay;
        Assert.IsTrue(ov.LoadFailures.HasFlag(CatalogLoadFailure.VirtualMics));
        Assert.IsFalse(ov.LoadFailures.HasFlag(CatalogLoadFailure.PlaybackDevices));
        Assert.IsEmpty(ov.Candidates);
        Assert.AreEqual(0, ov.Candidates.Count(c => c.IsVirtualMic));
    }

    [TestMethod]
    public async Task Cond01_PresetMatchingRejectsInvalidWrongKindDuplicatePlaceholderAndDemoIds()
    {
        var store = new InMemoryPresetStore();
        var preset = new PresetData(
            "check",
            AutoReduce: true,
            Sources: [],
            Destinations:
            [
                new PresetDestinationData("EarOK", DestinationKind.Ear, false, "EAR-1", null),
                new PresetDestinationData("VmicDup", DestinationKind.VirtualMic, true, "dup-id", null),
                new PresetDestinationData("VmicOldPlaceholder", DestinationKind.VirtualMic, false, "placeholder-vmic-1", null),
                new PresetDestinationData("VmicDemo", DestinationKind.VirtualMic, false, "demo-vmic-1", null),
                new PresetDestinationData("VmicWrongKind", DestinationKind.VirtualMic, false, "EAR-1", null),
                new PresetDestinationData("VmicNul", DestinationKind.VirtualMic, false, "bad\0id", null),
            ],
            Cells: []);
        store.WriteJsonAtomic("check", PresetSerializer.Serialize(preset));

        var destCatalog = new FakeDestinationCatalog();
        destCatalog.VirtualMics.AddRange(
        [
            new OutputDeviceInfo("HwSoundMixMic1", "HW Sound Mix Virtual Microphone", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("EAR-1", "WrongKindEntry", DestinationKind.Ear, false), // wrong kind inside vmic list
            new OutputDeviceInfo("dup-id", "Dup A", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("DUP-ID", "Dup B", DestinationKind.VirtualMic, false),
        ]);
        destCatalog.PlaybackDevices.AddRange(
        [
            new OutputDeviceInfo("ear-1", "Headphones", DestinationKind.Ear, false),
        ]);

        var outputFactory = new RecordingLiveOutputFactory();
        using var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(),
            outputFactory,
            new FakeSourceCatalog(),
            destCatalog,
            store,
            new FakeClock());

        await controller.LoadPresetAsync("check");
        controller.WaitForReconcileIdle();

        Assert.IsEmpty(outputFactory.Created, "Loading a preset must never open any real output.");
        AppSnapshot snap = controller.GetSnapshot();
        Assert.HasCount(6, snap.Destinations);

        // Unique case-insensitive match adopts catalog ID ("ear-1").
        Assert.AreEqual("ear-1", snap.Destinations[0].Target.DeviceId);
        Assert.IsTrue(snap.Destinations[0].Target.IsAssigned);

        // Duplicate, placeholder, demo, wrong kind, embedded NUL all stay unassigned with saved mute preserved.
        Assert.IsFalse(snap.Destinations[1].Target.IsAssigned);
        Assert.IsTrue(snap.Destinations[1].ColumnMuted);
        Assert.AreEqual("機器を選んでください", snap.Destinations[1].StatusText);
        for (int i = 2; i < 6; i++)
        {
            Assert.IsFalse(snap.Destinations[i].Target.IsAssigned, $"Destination {i} must remain unassigned.");
            Assert.AreEqual("機器を選んでください", snap.Destinations[i].StatusText);
        }

        // Direct validator also rejects empty, NUL, wrong-kind, and duplicate matches.
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "", destCatalog.PlaybackDevices));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "ear\01", destCatalog.PlaybackDevices));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "EAR-1", destCatalog.VirtualMics));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "dup-id", destCatalog.VirtualMics));

        // Direct AddDestination / ReselectDestination reject empty and embedded-NUL IDs.
        Assert.IsFalse(controller.AddDestination(new OutputDeviceInfo("", "Empty", DestinationKind.VirtualMic, false)).Succeeded);
        Assert.IsFalse(controller.AddDestination(new OutputDeviceInfo("bad\0id", "Nul", DestinationKind.VirtualMic, false)).Succeeded);
        Assert.IsFalse(controller.ReselectDestination(snap.Destinations[2].Id, new OutputDeviceInfo("bad\0id", "Nul", DestinationKind.VirtualMic, false)).Succeeded);
    }

    [TestMethod]
    public async Task Cond01_PresetMatchingRejectsLegacyPlaceholderAndDemoIdsEvenWhenPresentInCatalog()
    {
        // Both real (IsPlaceholder=false) and placeholder (IsPlaceholder=true) candidates share the legacy/demo IDs.
        var playbackCandidates = new OutputDeviceInfo[]
        {
            new("placeholder-ear-1", "Legacy Ear RealFlag", DestinationKind.Ear, IsPlaceholder: false),
            new("demo-ear-1", "Demo Ear RealFlag", DestinationKind.Ear, IsPlaceholder: false),
            new("real-placeholder-flag-ear", "PlaceholderFlag Ear", DestinationKind.Ear, IsPlaceholder: true),
        };
        var vmicCandidates = new OutputDeviceInfo[]
        {
            new("placeholder-vmic-1", "Legacy VMic RealFlag", DestinationKind.VirtualMic, IsPlaceholder: false),
            new("demo-vmic-a", "Demo VMic RealFlag", DestinationKind.VirtualMic, IsPlaceholder: false),
            new("real-placeholder-flag-vmic", "PlaceholderFlag VMic", DestinationKind.VirtualMic, IsPlaceholder: true),
        };

        // Direct validator rejects placeholder-* and demo-* (case-insensitive, including surrounding whitespace) and IsPlaceholder=true candidates for both kinds.
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "placeholder-ear-1", playbackCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "PLACEHOLDER-EAR-1", playbackCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "Demo-Ear-1", playbackCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "  placeholder-ear-1  ",
            [new OutputDeviceInfo("  placeholder-ear-1  ", "Spaced Legacy Ear", DestinationKind.Ear, IsPlaceholder: false)]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, " demo-ear-1 ",
            [new OutputDeviceInfo(" demo-ear-1 ", "Spaced Demo Ear", DestinationKind.Ear, IsPlaceholder: false)]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "real-placeholder-flag-ear", playbackCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "placeholder-vmic-1", vmicCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "Placeholder-VMic-1", vmicCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "DEMO-VMIC-A", vmicCandidates));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "  PLACEHOLDER-VMIC-1 ",
            [new OutputDeviceInfo("  PLACEHOLDER-VMIC-1 ", "Spaced Legacy VMic", DestinationKind.VirtualMic, IsPlaceholder: false)]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "\tdemo-vmic-a\t",
            [new OutputDeviceInfo("\tdemo-vmic-a\t", "Spaced Demo VMic", DestinationKind.VirtualMic, IsPlaceholder: false)]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "real-placeholder-flag-vmic", vmicCandidates));

        // Duplicate check runs BEFORE IsPlaceholder filtering: mixed real + placeholder candidates with the same ID must return null in BOTH orders!
        var realEar = new OutputDeviceInfo("ear-1", "Real Headphones", DestinationKind.Ear, IsPlaceholder: false);
        var placeholderEar = new OutputDeviceInfo("EAR-1", "Placeholder Headphones", DestinationKind.Ear, IsPlaceholder: true);
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "ear-1", [realEar, placeholderEar]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.Ear, "ear-1", [placeholderEar, realEar]));

        var realVmic = new OutputDeviceInfo("HwSoundMixMic1", "Real Virtual Mic", DestinationKind.VirtualMic, IsPlaceholder: false);
        var placeholderVmic = new OutputDeviceInfo("hwsoundmixmic1", "Placeholder Virtual Mic", DestinationKind.VirtualMic, IsPlaceholder: true);
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "HwSoundMixMic1", [realVmic, placeholderVmic]));
        Assert.IsNull(DestinationValidator.MatchPresetDestination(DestinationKind.VirtualMic, "HwSoundMixMic1", [placeholderVmic, realVmic]));

        // End-to-end v1 preset restore for both Ear and VirtualMic (mixed-case placeholder-* and demo-* IDs).
        var cases = new (string Name, DestinationKind Kind, string SavedId, bool ColMuted, int Volume, bool CellMuted, bool Locked)[]
        {
            ("LegacyEar", DestinationKind.Ear, "PLACEHOLDER-EAR-1", true, 80, false, true),
            ("DemoEar", DestinationKind.Ear, "Demo-Ear-1", false, 65, true, false),
            ("LegacyVmic", DestinationKind.VirtualMic, "Placeholder-Vmic-1", false, 120, false, true),
            ("DemoVmic", DestinationKind.VirtualMic, "DEMO-VMIC-A", true, 45, false, false),
        };

        foreach (var tc in cases)
        {
            var store = new InMemoryPresetStore();
            var preset = new PresetData(
                "legacy-v1",
                AutoReduce: true,
                Sources: [new PresetSourceData("Mic", SourceKind.Microphone, false, "mic-1", null)],
                Destinations: [new PresetDestinationData(tc.Name, tc.Kind, tc.ColMuted, tc.SavedId, null)],
                Cells: [new PresetCellData(0, 0, tc.Volume, tc.CellMuted, tc.Locked)]);
            store.WriteJsonAtomic("legacy-v1", PresetSerializer.Serialize(preset));

            var srcCatalog = new FakeSourceCatalog();
            srcCatalog.Microphones.Add(new Microphone("mic-1", "Mic"));

            var destCatalog = new FakeDestinationCatalog();
            destCatalog.PlaybackDevices.AddRange(playbackCandidates);
            destCatalog.VirtualMics.AddRange(vmicCandidates);

            var outputFactory = new RecordingLiveOutputFactory();
            using var controller = new AppController(
                () => new MixEngine(() => new FakeEngineTimer()),
                new FakeCaptureFactory(),
                outputFactory,
                srcCatalog,
                destCatalog,
                store,
                new FakeClock());

            await controller.LoadPresetAsync("legacy-v1");
            controller.WaitForReconcileIdle();

            AppSnapshot loaded = controller.GetSnapshot();
            DestinationSnapshot dest = loaded.Destinations.Single(d => d.Kind == tc.Kind);
            SourceSnapshot src = loaded.Sources.Single();
            CellSnapshot cell = loaded.Cells[(src.Id, dest.Id)];

            Assert.IsFalse(dest.Target.IsAssigned, $"{tc.Name}: must stay unassigned even when ID exists in catalog.");
            Assert.IsNull(dest.Target.DeviceId);
            Assert.AreEqual("機器を選んでください", dest.StatusText);
            Assert.IsTrue(dest.NeedsReselect);

            // Saved routes, volume, mute, and lock must be preserved!
            Assert.AreEqual(tc.ColMuted, dest.ColumnMuted);
            Assert.AreEqual(tc.Volume, cell.VolumePercent);
            Assert.AreEqual(tc.CellMuted, cell.CellMuted);
            Assert.AreEqual(tc.Locked, cell.Locked);

            // Starting Check and Send must create 0 outputs for the unassigned legacy/demo column!
            controller.StartCheck();
            controller.WaitForReconcileIdle();
            Assert.IsEmpty(outputFactory.Created, $"{tc.Name}: StartCheck must create 0 outputs.");

            controller.StartSend();
            controller.WaitForReconcileIdle();
            Assert.IsEmpty(outputFactory.Created, $"{tc.Name}: StartSend must create 0 outputs.");

            controller.StopAll();
            controller.WaitForReconcileIdle();
        }
    }

    [TestMethod]
    public void Cond01_DirectAddAndUndoOfUnavailableOrDetachedIdImmediatelyMarksFailedAndNeverOpensFactory()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var createEntered = new ManualResetEventSlim(false);
        var releaseCreate = new ManualResetEventSlim(false);
        int vmicCreates = 0;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = id =>
            {
                int n = Interlocked.Increment(ref vmicCreates);
                if (n == 1)
                {
                    createEntered.Set();
                    releaseCreate.Wait();
                }
                return new ScriptedLiveOutput(clock);
            }
        };

        var destCatalog = new FakeDestinationCatalog();
        destCatalog.VirtualMics.Add(new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false));
        destCatalog.PlaybackDevices.Add(new OutputDeviceInfo("ear-1", "Ear 1", DestinationKind.Ear, false));

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            clock);

        var vmicInfo = destCatalog.VirtualMics[0];
        ActionResult added = controller.AddDestination(vmicInfo);
        Assert.IsTrue(added.Succeeded);
        int origId = added.ExistingId!.Value;

        try
        {
            controller.StartSend();
            Assert.IsTrue(createEntered.Wait(TimeSpan.FromSeconds(5)));

            // Delete while factory creation is still blocked -> part becomes Detached (unavailable)!
            controller.RemoveDestination(origId);

            // Overlay shows CanSelect = false while detached.
            controller.OpenAddDestinationOverlay();
            controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
            OverlayCandidateSnapshot cand = controller.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "vmic-1");
            Assert.IsFalse(cand.CanSelect);
            StringAssert.Contains(cand.DisabledReason!, "前の出力の終了を確認できません");
            controller.CloseOverlay();

            // Direct AddDestination succeeds, returns new ID, immediately marks Failed with UnavailableMessage, and does NOT call factory!
            ActionResult readded = controller.AddDestination(vmicInfo);
            Assert.IsTrue(readded.Succeeded);
            int readdedId = readded.ExistingId!.Value;
            Assert.AreNotEqual(origId, readdedId);

            DestinationSnapshot snap = controller.GetSnapshot().Destinations.Single(d => d.Id == readdedId);
            Assert.AreEqual(CaptureState.Failed, snap.RuntimeState);
            StringAssert.Contains(snap.StatusText!, "前の出力の終了を確認できません");
            Assert.IsTrue(snap.NeedsReselect);

            // ReselectDestination rejects the unavailable ID.
            ActionResult reselectRejected = controller.ReselectDestination(readdedId, vmicInfo);
            Assert.IsFalse(reselectRejected.Succeeded);
            StringAssert.Contains(reselectRejected.Message!, "前の出力の終了を確認できません");

            // Delete and Undo while still detached -> Undo also marks Failed and never opens factory.
            controller.RemoveDestination(readdedId);
            Assert.IsTrue(controller.Undo().Succeeded);
            DestinationSnapshot undone = controller.GetSnapshot().Destinations.Single(d => d.Id == readdedId);
            Assert.AreEqual(CaptureState.Failed, undone.RuntimeState);
            StringAssert.Contains(undone.StatusText!, "前の出力の終了を確認できません");
            Assert.AreEqual(1, Volatile.Read(ref vmicCreates));
        }
        finally
        {
            releaseCreate.Set();
        }

        // Wait for detached creation to finish cleanup; even after confirmation, factory is STILL NOT called until Reselect!
        controller.WaitForReconcileIdle();
        Assert.AreEqual(1, Volatile.Read(ref vmicCreates));
        DestinationSnapshot afterConfirm = controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic);
        Assert.AreEqual(CaptureState.Failed, afterConfirm.RuntimeState);
        Assert.IsTrue(afterConfirm.NeedsReselect);

        // Only explicit ReselectDestination allows opening the device again.
        Assert.IsTrue(controller.ReselectDestination(afterConfirm.Id, vmicInfo).Succeeded);
        controller.WaitForReconcileIdle();
        Assert.AreEqual(2, Volatile.Read(ref vmicCreates));
    }

    [TestMethod]
    public void Cond07_CancelWhileRegistrationSignalSetIsPausedNeverDisposesInUseAndDisposesExactlyOnce()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var enteredBeforeSet = new ManualResetEventSlim(false);
        var releaseBeforeSet = new ManualResetEventSlim(false);
        RegistrationSignal? capturedSignal = null;
        ScriptedLiveOutput? capturedOutput = null;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateEar = _ =>
            {
                capturedOutput = new ScriptedLiveOutput(clock);
                return capturedOutput;
            }
        };

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        controller.OnRegistrationSignalCreated = sig =>
        {
            capturedSignal = sig;
            sig.OnBeforeSet = () =>
            {
                enteredBeforeSet.Set();
                releaseBeforeSet.Wait();
            };
        };

        controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear 1", DestinationKind.Ear, false));

        try
        {
            controller.StartCheck();
            Assert.IsTrue(enteredBeforeSet.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsNotNull(capturedSignal);
            Assert.IsNotNull(capturedOutput);

            // Cancel via StopAll while SignalReserved() is paused BEFORE ev.Set()!
            controller.StopAll();

            // Wait until the output worker has exited via Stop(): RegistrationSignal MUST NOT be disposed while Set() is paused!
            Assert.IsTrue(SpinWait.SpinUntil(() => !capturedOutput!.HasActiveWorker, TimeSpan.FromSeconds(5)));
            Assert.IsFalse(capturedSignal!.IsDisposed, "RegistrationSignal must not be disposed while Set() reservation is active.");
            Assert.AreEqual(0, capturedSignal.DisposeCount);
            Assert.AreEqual(0, capturedOutput.OpenCount, "Cancelled before Set() must never open the device.");
        }
        finally
        {
            releaseBeforeSet.Set();
        }

        controller.WaitForReconcileIdle();
        Assert.IsTrue(SpinWait.SpinUntil(() => capturedSignal!.IsDisposed, TimeSpan.FromSeconds(5)),
            "RegistrationSignal must be disposed once Set() reservation finishes.");
        Assert.AreEqual(1, capturedSignal!.DisposeCount);
        Assert.AreEqual(StopOutcome.Succeeded, controller.GetStopResult(capturedOutput!)?.Outcome);
    }

    [TestMethod]
    public void Cond07_10_TimeoutDoesNotDisposeRegistrationSignalWhileWorkerStillRunsAndConfirmsOnLateExit()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var enteredRun = new ManualResetEventSlim(false);
        var allowExit = new ManualResetEventSlim(false);
        RegistrationSignal? capturedSignal = null;
        ScriptedLiveOutput? capturedOutput = null;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = _ =>
            {
                capturedOutput = new ScriptedLiveOutput(clock, ctx =>
                {
                    ctx.MarkRunningAndSignalStart();
                    enteredRun.Set();
                    allowExit.Wait();
                    return StopResult.Success;
                });
                return capturedOutput;
            }
        };

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        controller.OnRegistrationSignalCreated = sig => capturedSignal = sig;

        var vmicInfo = new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false);
        controller.AddDestination(vmicInfo);

        try
        {
            controller.StartSend();
            Assert.IsTrue(enteredRun.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsNotNull(capturedSignal);
            Assert.IsNotNull(capturedOutput);

            controller.StopSend();

            // 4,999 ms -> still pending, not timed out.
            clock.AdvanceMs(4_999);
            controller.CheckMonitorNow();
            Assert.IsNull(controller.GetStopResult(capturedOutput!));
            Assert.IsFalse(capturedSignal!.IsDisposed);

            // 5,000 ms -> Unconfirmed (0x800705B4), Error mode, yet RegistrationSignal is NOT disposed while worker runs!
            clock.AdvanceMs(1);
            controller.CheckMonitorNow();
            StopResult? res = controller.GetStopResult(capturedOutput);
            Assert.IsNotNull(res);
            Assert.AreEqual(StopOutcome.Unconfirmed, res.Value.Outcome);
            Assert.AreEqual(unchecked((int)0x800705B4), res.Value.ErrorCode);
            Assert.AreEqual(AppMode.Error, controller.GetSnapshot().Mode);
            Assert.IsTrue(controller.GetSnapshot().NeedsAudioCheckWarning);
            Assert.IsFalse(capturedSignal.IsDisposed, "Timeout must not dispose RegistrationSignal while worker is still active.");
            Assert.AreEqual(0, capturedSignal.DisposeCount);

            // Return to stopped while still unconfirmed -> same ID still cannot be opened.
            controller.WaitForReconcileIdle();
            controller.ReturnToStoppedFromError();
            Assert.IsFalse(controller.ReselectDestination(controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id, vmicInfo).Succeeded);
        }
        finally
        {
            allowExit.Set();
        }

        // Once the late worker exits, RegistrationSignal is disposed exactly once and Reselect becomes allowed.
        Assert.IsTrue(SpinWait.SpinUntil(() => capturedSignal!.DisposeCount == 1, TimeSpan.FromSeconds(5)));
        Assert.IsTrue(capturedSignal!.IsDisposed);
        Assert.AreEqual(1, capturedSignal.DisposeCount);

        Assert.IsTrue(SpinWait.SpinUntil(
            () => controller.ReselectDestination(controller.GetSnapshot().Destinations.First(d => d.Kind == DestinationKind.VirtualMic).Id, vmicInfo).Succeeded,
            TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void Cond09_12_WaitReasonsTransitionsLossIsolationAndStalePollGuard()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var enteredPreparing = new ManualResetEventSlim(false);
        var moveToWaitCapture = new ManualResetEventSlim(false);
        var enteredWaitCapture = new ManualResetEventSlim(false);
        var moveToRunning = new ManualResetEventSlim(false);
        var enteredRunning = new ManualResetEventSlim(false);
        var triggerLoss = new ManualResetEventSlim(false);

        ScriptedLiveOutput? vmicOut = null;
        ScriptedLiveOutput? earOut = null;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = _ =>
            {
                vmicOut = new ScriptedLiveOutput(clock, ctx =>
                {
                    enteredPreparing.Set();
                    moveToWaitCapture.Wait();
                    if (!ctx.ShouldContinue()) return StopResult.Success;

                    ctx.SetWaitingForCapture();
                    enteredWaitCapture.Set();
                    moveToRunning.Wait();
                    if (!ctx.ShouldContinue()) return StopResult.Success;

                    ctx.MarkRunningAndSignalStart();
                    enteredRunning.Set();

                    int woken = WaitHandle.WaitAny([ctx.StopWaitHandle, triggerLoss.WaitHandle]);
                    if (woken == 1)
                    {
                        ctx.MarkLost(unchecked((int)0x80070651));
                    }
                    return StopResult.Success;
                });
                return vmicOut;
            },
            OnCreateEar = _ =>
            {
                earOut = new ScriptedLiveOutput(clock, ctx =>
                {
                    ctx.MarkRunningAndSignalStart();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                });
                return earOut;
            }
        };

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int vmicDestId = controller.AddDestination(new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earDestId = controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear 1", DestinationKind.Ear, false)).ExistingId!.Value;

        try
        {
            controller.StartSend();
            Assert.IsTrue(enteredPreparing.Wait(TimeSpan.FromSeconds(5)));

            // 1. Preparing state ("開始しています", WaitReason = Preparing, empty meter)
            controller.Poll();
            DestinationSnapshot dPrep = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            Assert.AreEqual(CaptureState.Starting, dPrep.RuntimeState);
            Assert.AreEqual(OutputWaitReason.Preparing, dPrep.WaitReason);
            Assert.AreEqual("開始しています", dPrep.StatusText);
            Assert.AreEqual(MeterSnapshot.Empty, dPrep.Meter);

            // 2. WaitingForCapture state ("受け手で仮想マイクを選んでください", WaitReason = WaitingForCapture, empty meter)
            moveToWaitCapture.Set();
            Assert.IsTrue(enteredWaitCapture.Wait(TimeSpan.FromSeconds(5)));
            controller.Poll();
            DestinationSnapshot dWait = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            Assert.AreEqual(CaptureState.Starting, dWait.RuntimeState);
            Assert.AreEqual(OutputWaitReason.WaitingForCapture, dWait.WaitReason);
            Assert.AreEqual("受け手で仮想マイクを選んでください", dWait.StatusText);
            Assert.AreEqual(MeterSnapshot.Empty, dWait.Meter);

            // 3. Stale Poll captured during WaitingForCapture, released AFTER StopSend() -> must NOT restore WaitingForCapture!
            var pollPaused = new ManualResetEventSlim(false);
            var releasePoll = new ManualResetEventSlim(false);
            controller.OnBeforePollApply = () =>
            {
                pollPaused.Set();
                releasePoll.Wait();
            };

            Task stalePoll = Task.Run(() => controller.Poll());
            try
            {
                Assert.IsTrue(pollPaused.Wait(TimeSpan.FromSeconds(5)));

                // Detach via StopSend while Poll is paused -> immediately resets vmic to Stopped/None!
                controller.StopSend();
                DestinationSnapshot dStopped = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
                Assert.AreEqual(CaptureState.Stopped, dStopped.RuntimeState);
                Assert.AreEqual(OutputWaitReason.None, dStopped.WaitReason);
                Assert.IsNull(dStopped.StatusText);
            }
            finally
            {
                controller.OnBeforePollApply = null;
                releasePoll.Set();
            }

            Assert.IsTrue(stalePoll.Wait(TimeSpan.FromSeconds(5)));
            DestinationSnapshot dAfterStalePoll = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            Assert.AreEqual(CaptureState.Stopped, dAfterStalePoll.RuntimeState);
            Assert.AreEqual(OutputWaitReason.None, dAfterStalePoll.WaitReason);
            Assert.IsNull(dAfterStalePoll.StatusText);

            // Wait for StopSend to finish and Ear worker to reach Running!
            moveToRunning.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => earOut is not null && earOut.Status.State == CaptureState.Running, TimeSpan.FromSeconds(5)));
            controller.WaitForReconcileIdle();
            controller.Poll();
            Assert.AreEqual(CaptureState.Running, controller.GetSnapshot().Destinations.Single(d => d.Id == earDestId).RuntimeState);

            // 4. Restart sending -> transitions straight through to Running, then Loss stops ONLY vmic while Ear keeps running!
            enteredRunning.Reset();
            controller.StartSend();
            Assert.IsTrue(enteredRunning.Wait(TimeSpan.FromSeconds(5)));
            controller.Poll();
            DestinationSnapshot dRun = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            Assert.AreEqual(CaptureState.Running, dRun.RuntimeState);
            Assert.AreEqual(OutputWaitReason.None, dRun.WaitReason);
            Assert.IsNull(dRun.StatusText);

            // Trigger loss on vmic -> only vmic becomes Lost, WaitReason = None, Ear stays Running, StopAll preserves Lost!
            triggerLoss.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => vmicOut!.Status.State == CaptureState.Lost, TimeSpan.FromSeconds(5)));
            controller.Poll();
            controller.WaitForReconcileIdle();

            DestinationSnapshot dLost = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            DestinationSnapshot dEarStillRunning = controller.GetSnapshot().Destinations.Single(d => d.Id == earDestId);
            Assert.AreEqual(CaptureState.Lost, dLost.RuntimeState);
            Assert.AreEqual(OutputWaitReason.None, dLost.WaitReason);
            Assert.AreEqual("機器がありません", dLost.StatusText);
            Assert.AreEqual(CaptureState.Running, dEarStillRunning.RuntimeState);

            // StopAll resets Ear (Running -> Stopped) while preserving vmic's Lost!
            controller.StopAll();
            controller.WaitForReconcileIdle();
            DestinationSnapshot dLostAfterStopAll = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            DestinationSnapshot dEarAfterStopAll = controller.GetSnapshot().Destinations.Single(d => d.Id == earDestId);
            Assert.AreEqual(CaptureState.Lost, dLostAfterStopAll.RuntimeState);
            Assert.AreEqual(OutputWaitReason.None, dLostAfterStopAll.WaitReason);
            Assert.AreEqual(CaptureState.Stopped, dEarAfterStopAll.RuntimeState);
            Assert.AreEqual(OutputWaitReason.None, dEarAfterStopAll.WaitReason);
        }
        finally
        {
            moveToWaitCapture.Set();
            moveToRunning.Set();
            triggerLoss.Set();
        }
    }

    [TestMethod]
    public void Cond07_LiveOutputBaseSharesStopResultOnDuplicateCallsAndBalancesTransferEndOnException()
    {
        var clock = new FakeClock();
        var root = new TransferPermit();
        root.TryActivate();
        var col = new TransferPermit(root);
        col.TryActivate();

        var enteredTransfer = new ManualResetEventSlim(false);
        var output = new ScriptedLiveOutput(clock, ctx =>
        {
            if (ctx.TryBeginTransfer())
            {
                try
                {
                    enteredTransfer.Set();
                    throw new InvalidOperationException("Simulated device write error");
                }
                finally
                {
                    ctx.EndTransfer();
                }
            }
            return StopResult.Success;
        });

        output.Start(col);
        Assert.IsTrue(enteredTransfer.Wait(TimeSpan.FromSeconds(5)));

        StopResult r1 = output.Stop();
        StopResult r2 = output.Stop();
        Assert.AreEqual(StopOutcome.Failed, r1.Outcome);
        Assert.AreEqual(r1, r2);
        Assert.AreEqual(0, col.InFlight);
        Assert.AreEqual(CaptureState.Failed, output.Status.State);
        Assert.AreEqual(OutputWaitReason.None, output.ReadStatus().WaitReason);

        output.Dispose();
        output.Dispose(); // Idempotent dispose.
    }

    [TestMethod]
    public void Cond02_12_CheckModeNeverOpensVirtualMicAndStalePollAfterReregistrationIsIgnored()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        int vmicCreates = 0;
        var vmicRunning = new ManualResetEventSlim(false);
        var secondVmicWaiting = new ManualResetEventSlim(false);

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = _ =>
            {
                int n = Interlocked.Increment(ref vmicCreates);
                if (n == 1)
                {
                    return new ScriptedLiveOutput(clock, ctx =>
                    {
                        ctx.MarkRunningAndSignalStart();
                        vmicRunning.Set();
                        ctx.StopWaitHandle.WaitOne();
                        return StopResult.Success;
                    });
                }

                return new ScriptedLiveOutput(clock, ctx =>
                {
                    ctx.SetWaitingForCapture();
                    secondVmicWaiting.Set();
                    ctx.StopWaitHandle.WaitOne();
                    return StopResult.Success;
                });
            },
            OnCreateEar = _ => new ScriptedLiveOutput(clock, ctx =>
            {
                ctx.MarkRunningAndSignalStart();
                ctx.StopWaitHandle.WaitOne();
                return StopResult.Success;
            })
        };

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        int vmicDestId = controller.AddDestination(new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear 1", DestinationKind.Ear, false));

        // Checking mode must NEVER open VirtualMic (0 calls).
        controller.StartCheck();
        controller.WaitForReconcileIdle();
        Assert.AreEqual(0, Volatile.Read(ref vmicCreates));

        // Start sending -> vmic #1 enters Running.
        controller.StartSend();
        Assert.IsTrue(vmicRunning.Wait(TimeSpan.FromSeconds(5)));
        controller.Poll();
        Assert.AreEqual(CaptureState.Running, controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId).RuntimeState);

        // Start a Poll while vmic #1 is Running, pause it before apply, then StopSend -> StartSend (re-registers vmic #2 in WaitingForCapture!).
        var pollPaused = new ManualResetEventSlim(false);
        var releasePoll = new ManualResetEventSlim(false);
        controller.OnBeforePollApply = () =>
        {
            pollPaused.Set();
            releasePoll.Wait();
        };

        Task stalePoll = Task.Run(() => controller.Poll());
        try
        {
            Assert.IsTrue(pollPaused.Wait(TimeSpan.FromSeconds(5)));
            controller.OnBeforePollApply = null;

            controller.StopSend();
            controller.WaitForReconcileIdle();

            controller.StartSend();
            Assert.IsTrue(secondVmicWaiting.Wait(TimeSpan.FromSeconds(5)));
            controller.Poll();

            DestinationSnapshot currentSnap = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
            Assert.AreEqual(CaptureState.Starting, currentSnap.RuntimeState);
            Assert.AreEqual(OutputWaitReason.WaitingForCapture, currentSnap.WaitReason);
        }
        finally
        {
            controller.OnBeforePollApply = null;
            releasePoll.Set();
        }

        Assert.IsTrue(stalePoll.Wait(TimeSpan.FromSeconds(5)));

        // Releasing stale Poll from vmic #1 (Running) MUST NOT overwrite vmic #2 (Starting/WaitingForCapture)!
        DestinationSnapshot afterStale = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
        Assert.AreEqual(CaptureState.Starting, afterStale.RuntimeState);
        Assert.AreEqual(OutputWaitReason.WaitingForCapture, afterStale.WaitReason);
        Assert.AreEqual("受け手で仮想マイクを選んでください", afterStale.StatusText);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void Fix1_StopAndDisposeWaitForWorkerExitAfterFinalStopResultBeforeDisposingEvents()
    {
        var clock = new FakeClock();
        var root = new TransferPermit();
        root.TryActivate();
        var col = new TransferPermit(root);
        col.TryActivate();

        var signal = new RegistrationSignal();
        var startFlag = new OutputStartFlag();
        var enteredAfterFinalResult = new ManualResetEventSlim(false);
        var releaseWorkerExit = new ManualResetEventSlim(false);

        var output = new ScriptedLiveOutput(clock, ctx =>
        {
            ctx.MarkRunningAndSignalStart();
            return StopResult.Success; // returns immediately on its own
        });
        output.OnAfterFinalStopResultBeforeWorkerExit = () =>
        {
            enteredAfterFinalResult.Set();
            releaseWorkerExit.Wait();
        };

        output.AttachRegistration(signal, startFlag);
        Assert.IsTrue(signal.TryReserveForSignal());
        output.Start(col);
        signal.SignalReserved();

        Task<StopResult> stopTask;
        Task disposeTask;
        try
        {
            // Worker has already set finalStopResult, and is now paused right before exiting.
            Assert.IsTrue(enteredAfterFinalResult.Wait(TimeSpan.FromSeconds(5)));

            stopTask = Task.Run(() => output.Stop());
            disposeTask = Task.Run(() => output.Dispose());

            // Neither Stop() nor Dispose() may return before the worker thread actually exits.
            Assert.IsFalse(stopTask.Wait(TimeSpan.FromMilliseconds(80)),
                "Stop() returned before worker thread exited.");
            Assert.IsFalse(disposeTask.Wait(TimeSpan.FromMilliseconds(80)),
                "Dispose() returned before worker thread exited.");
            Assert.IsFalse(signal.IsDisposed,
                "RegistrationSignal must not be disposed before worker exits.");
        }
        finally
        {
            releaseWorkerExit.Set();
        }

        Assert.IsTrue(stopTask.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(disposeTask.Wait(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(StopOutcome.Succeeded, stopTask.Result.Outcome);
        Assert.IsFalse(output.HasActiveWorker);
        Assert.IsTrue(signal.IsDisposed);
        Assert.AreEqual(1, signal.DisposeCount);
    }

    [TestMethod]
    [DataRow(CaptureState.Lost)]
    [DataRow(CaptureState.Failed)]
    public void Fix2_TerminalStatusAfterAddOutputDoesNotActivatePermitSignalOrPublishAndRemovesOnce(CaptureState terminalState)
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var observer = new TestOutputObserver();
        int signalSetCalls = 0;
        RegistrationSignal? vmicSignal = null;
        TerminalAfterAddLiveOutput? vmicHandle = null;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = _ =>
            {
                vmicHandle = new TerminalAfterAddLiveOutput(terminalState);
                return vmicHandle;
            },
            OnCreateEar = _ => new ScriptedLiveOutput(clock, ctx =>
            {
                ctx.MarkRunningAndSignalStart();
                ctx.StopWaitHandle.WaitOne();
                return StopResult.Success;
            })
        };

        using var controller = new AppController(
            () => new MixEngine(() => timer, outputObserver: observer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            new FakeDestinationCatalog(),
            new InMemoryPresetStore(),
            clock);

        // The monitor is registered before the virtual mic.
        int signalSeq = 0;
        controller.OnRegistrationSignalCreated = sig =>
        {
            if (Interlocked.Increment(ref signalSeq) == 2)
            {
                vmicSignal = sig;
                sig.OnBeforeSet = () => Interlocked.Increment(ref signalSetCalls);
            }
        };

        int vmicDestId = controller.AddDestination(new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false)).ExistingId!.Value;
        int earDestId = controller.AddDestination(new OutputDeviceInfo("ear-1", "Ear 1", DestinationKind.Ear, false)).ExistingId!.Value;

        controller.StartSend();
        controller.WaitForReconcileIdle();

        Assert.IsNotNull(vmicHandle);
        Assert.IsNotNull(vmicSignal);

        // Permit must NEVER have been activated or admitted, and RegistrationSignal must NEVER have been signaled.
        Assert.IsFalse(vmicHandle!.SawPermitEnabled);
        Assert.IsFalse(vmicHandle.SawTransferAdmitted);
        Assert.AreEqual(0, Volatile.Read(ref signalSetCalls));
        Assert.AreEqual(1, vmicHandle.StopCount);
        Assert.AreEqual(1, vmicHandle.DisposeCount);

        // MixEngine.AddOutput ran once, and RemoveOutput ran exactly once for that ID.
        var addedVmic = observer.Added.Where(x => ReferenceEquals(x.Queue, vmicHandle.Queue)).ToArray();
        Assert.HasCount(1, addedVmic);
        (MixEngine eng, _, OutputId vmicId) = addedVmic[0];
        Assert.AreEqual(1, observer.RemoveEntered.Count(x => ReferenceEquals(x.Engine, eng) && x.Id == vmicId));
        Assert.AreEqual(1, observer.Removed.Count(x => ReferenceEquals(x.Engine, eng) && x.Id == vmicId));

        // RegistrationSignal was closed and disposed once cleanly.
        Assert.IsTrue(vmicSignal!.IsDisposed);
        Assert.AreEqual(1, vmicSignal.DisposeCount);

        // Column reflects terminal state without affecting sibling Ear.
        controller.Poll();
        DestinationSnapshot vmicSnap = controller.GetSnapshot().Destinations.Single(d => d.Id == vmicDestId);
        DestinationSnapshot earSnap = controller.GetSnapshot().Destinations.Single(d => d.Id == earDestId);
        Assert.AreEqual(terminalState, vmicSnap.RuntimeState);
        Assert.AreEqual(OutputWaitReason.None, vmicSnap.WaitReason);
        Assert.IsTrue(vmicSnap.NeedsReselect);
        Assert.AreEqual(CaptureState.Running, earSnap.RuntimeState);

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void Fix3_UndoPreservesFailedStateAfterUnconfirmedOutputConfirmsAndBlocksRecreateUntilReselect()
    {
        var clock = new FakeClock();
        var timer = new FakeEngineTimer();
        var enteredRun = new ManualResetEventSlim(false);
        var allowExit = new ManualResetEventSlim(false);
        int vmicCreates = 0;

        var factory = new RecordingLiveOutputFactory
        {
            OnCreateVirtualMic = _ =>
            {
                int n = Interlocked.Increment(ref vmicCreates);
                if (n == 1)
                {
                    return new ScriptedLiveOutput(clock, ctx =>
                    {
                        ctx.MarkRunningAndSignalStart();
                        enteredRun.Set();
                        allowExit.Wait();
                        return StopResult.Success;
                    });
                }

                return new ScriptedLiveOutput(clock);
            }
        };

        var destCatalog = new FakeDestinationCatalog();
        var vmicInfo = new OutputDeviceInfo("vmic-1", "VMic 1", DestinationKind.VirtualMic, false);
        destCatalog.VirtualMics.Add(vmicInfo);

        using var controller = new AppController(
            () => new MixEngine(() => timer),
            new FakeCaptureFactory(),
            factory,
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            clock);

        int destId = controller.AddDestination(vmicInfo).ExistingId!.Value;

        try
        {
            controller.StartSend();
            Assert.IsTrue(enteredRun.Wait(TimeSpan.FromSeconds(5)));

            // Trigger 5 s timeout -> Unconfirmed -> column becomes Failed.
            controller.StopSend();
            clock.AdvanceMs(5_000);
            controller.CheckMonitorNow();
            Assert.AreEqual(AppMode.Error, controller.GetSnapshot().Mode);

            controller.WaitForReconcileIdle();
            controller.ReturnToStoppedFromError();
            Assert.AreEqual(CaptureState.Failed, controller.GetSnapshot().Destinations.Single(d => d.Id == destId).RuntimeState);

            // Delete the Failed column while still unconfirmed.
            controller.RemoveDestination(destId);
            Assert.AreEqual(DestinationKind.Ear, controller.GetSnapshot().Destinations.Single().Kind);
        }
        finally
        {
            allowExit.Set();
        }

        // Open overlay and wait deterministically until StopWorker removes the confirmed part from unavailable (CanSelect becomes true!).
        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SpinWait.SpinUntil(
            () => controller.GetSnapshot().Overlay.Candidates.Single(c => c.DeviceId == "vmic-1").CanSelect,
            TimeSpan.FromSeconds(5)),
            "Confirmed old output must clear unavailable state in overlay.");
        controller.CloseOverlay();

        // Undo restores the column AFTER old output confirmed: it MUST still preserve Failed (NeedsReselect)!
        Assert.IsTrue(controller.Undo().Succeeded);
        DestinationSnapshot restored = controller.GetSnapshot().Destinations.Single(d => d.Id == destId);
        Assert.AreEqual(CaptureState.Failed, restored.RuntimeState);
        Assert.IsTrue(restored.NeedsReselect);

        // Starting send MUST NOT recreate the output without explicit ReselectDestination!
        controller.StartSend();
        controller.WaitForReconcileIdle();
        Assert.AreEqual(1, Volatile.Read(ref vmicCreates),
            "Undo of a Failed column must not reopen output until ReselectDestination.");

        // Explicit ReselectDestination allows recreating it.
        Assert.IsTrue(controller.ReselectDestination(destId, vmicInfo).Succeeded);
        controller.WaitForReconcileIdle();
        Assert.AreEqual(2, Volatile.Read(ref vmicCreates));

        controller.StopAll();
        controller.WaitForReconcileIdle();
    }

    [TestMethod]
    public void Fix4_OverlayMarksCaseInsensitiveDuplicateIdsUnselectableWhileKeepingUniqueCandidatesSelectable()
    {
        var destCatalog = new FakeDestinationCatalog();
        destCatalog.PlaybackDevices.AddRange(
        [
            new OutputDeviceInfo("ear-1", "Headphones (1)", DestinationKind.Ear, false),
            new OutputDeviceInfo("EAR-1", "Headphones (2)", DestinationKind.Ear, false),
            new OutputDeviceInfo("ear-2", "Speakers", DestinationKind.Ear, false),
        ]);
        destCatalog.VirtualMics.AddRange(
        [
            new OutputDeviceInfo("vmic-dup", "Virtual Mic A", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("VMIC-DUP", "Virtual Mic B", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("vmic-ok", "Virtual Mic Unique", DestinationKind.VirtualMic, false),
        ]);

        using var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(),
            new RecordingLiveOutputFactory(),
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            new FakeClock());

        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        OverlaySnapshot ov = controller.GetSnapshot().Overlay;
        controller.CloseOverlay();
        controller.OpenReselectDestinationOverlay(controller.GetSnapshot().Destinations[0].Id);
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        var playback = controller.GetSnapshot().Overlay;
        var dupEars = playback.Candidates.Where(c => c.IsPlaybackDevice && string.Equals(c.DeviceId, "ear-1", StringComparison.OrdinalIgnoreCase)).ToList();
        var okEar = playback.Candidates.Single(c => c.IsPlaybackDevice && c.DeviceId == "ear-2");
        var dupVmics = ov.Candidates.Where(c => c.IsVirtualMic && string.Equals(c.DeviceId, "vmic-dup", StringComparison.OrdinalIgnoreCase)).ToList();
        var okVmic = ov.Candidates.Single(c => c.IsVirtualMic && c.DeviceId == "vmic-ok");

        Assert.HasCount(2, dupEars);
        Assert.IsTrue(dupEars.All(c => !c.CanSelect && !string.IsNullOrEmpty(c.DisabledReason)));
        Assert.AreNotEqual(dupEars[0].CandidateKey, dupEars[1].CandidateKey);
        Assert.IsTrue(okEar.CanSelect);

        Assert.HasCount(2, dupVmics);
        Assert.IsTrue(dupVmics.All(c => !c.CanSelect && !string.IsNullOrEmpty(c.DisabledReason)));
        Assert.AreNotEqual(dupVmics[0].CandidateKey, dupVmics[1].CandidateKey);
        Assert.IsTrue(okVmic.CanSelect);

        // Selecting any duplicate candidate must be rejected.
        foreach (OverlayCandidateSnapshot dup in dupEars)
            Assert.IsFalse(controller.SelectOverlayCandidate(dup.CandidateKey).Succeeded);
        controller.CloseOverlay();
        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        foreach (OverlayCandidateSnapshot dup in dupVmics)
            Assert.IsFalse(controller.SelectOverlayCandidate(dup.CandidateKey).Succeeded);

        // Selecting the unique virtual mic succeeds and triggers RefreshOverlayCandidateStatesLocked:
        // duplicate IDs must STAY unselectable after refresh, while unique ear-2 stays selectable.
        Assert.IsTrue(controller.SelectOverlayCandidate(okVmic.CandidateKey).Succeeded);

        OverlaySnapshot refreshed = controller.GetSnapshot().Overlay;
        controller.CloseOverlay();
        controller.OpenReselectDestinationOverlay(controller.GetSnapshot().Destinations[0].Id);
        controller.RefreshOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        playback = controller.GetSnapshot().Overlay;
        Assert.IsTrue(playback.Candidates
            .Where(c => c.IsPlaybackDevice && string.Equals(c.DeviceId, "ear-1", StringComparison.OrdinalIgnoreCase))
            .All(c => !c.CanSelect));
        Assert.IsTrue(refreshed.Candidates
            .Where(c => c.IsVirtualMic && string.Equals(c.DeviceId, "vmic-dup", StringComparison.OrdinalIgnoreCase))
            .All(c => !c.CanSelect));
        Assert.IsTrue(playback.Candidates.Single(c => c.IsPlaybackDevice && c.DeviceId == "ear-2").CanSelect);
    }

    [TestMethod]
    public void Fix5_DuplicateCandidateKeysNeverCollideWithLegitimateHashSuffixedDeviceIds()
    {
        var destCatalog = new FakeDestinationCatalog();
        destCatalog.PlaybackDevices.AddRange(
        [
            new OutputDeviceInfo("dev", "Headphones A", DestinationKind.Ear, false),
            new OutputDeviceInfo("DEV", "Headphones B", DestinationKind.Ear, false),
            new OutputDeviceInfo("dev#0", "Headphones Legit", DestinationKind.Ear, false),
        ]);
        destCatalog.VirtualMics.AddRange(
        [
            new OutputDeviceInfo("dev", "VMic A", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("DEV", "VMic B", DestinationKind.VirtualMic, false),
            new OutputDeviceInfo("dev#0", "VMic Legit", DestinationKind.VirtualMic, false),
        ]);

        using var controller = new AppController(
            () => new MixEngine(() => new FakeEngineTimer()),
            new FakeCaptureFactory(),
            new RecordingLiveOutputFactory(),
            new FakeSourceCatalog(),
            destCatalog,
            new InMemoryPresetStore(),
            new FakeClock());

        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));

        OverlaySnapshot ov = controller.GetSnapshot().Overlay;
        Assert.AreEqual(ov.Candidates.Count, ov.Candidates.Select(c => c.CandidateKey).Distinct().Count(),
            "All candidate keys must be strictly unique.");

        controller.CloseOverlay();
        controller.OpenReselectDestinationOverlay(controller.GetSnapshot().Destinations[0].Id);
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        var playback = controller.GetSnapshot().Overlay;
        var dupEars = playback.Candidates.Where(c => c.IsPlaybackDevice && string.Equals(c.DeviceId, "dev", StringComparison.OrdinalIgnoreCase)).ToList();
        var legitEar = playback.Candidates.Single(c => c.IsPlaybackDevice && c.DeviceId == "dev#0");
        var dupVmics = ov.Candidates.Where(c => c.IsVirtualMic && string.Equals(c.DeviceId, "dev", StringComparison.OrdinalIgnoreCase)).ToList();
        var legitVmic = ov.Candidates.Single(c => c.IsVirtualMic && c.DeviceId == "dev#0");

        Assert.HasCount(2, dupEars);
        Assert.HasCount(2, dupVmics);
        Assert.IsTrue(dupEars.All(c => !c.CanSelect && c.CandidateKey.StartsWith("dup:ear:", StringComparison.Ordinal)));
        Assert.IsTrue(dupVmics.All(c => !c.CanSelect && c.CandidateKey.StartsWith("dup:vmic:", StringComparison.Ordinal)));
        Assert.IsTrue(legitEar.CanSelect);
        Assert.IsTrue(legitVmic.CanSelect);

        foreach (OverlayCandidateSnapshot dup in dupEars)
            Assert.IsFalse(controller.SelectOverlayCandidate(dup.CandidateKey).Succeeded);
        controller.CloseOverlay();
        controller.OpenAddDestinationOverlay();
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        foreach (OverlayCandidateSnapshot dup in dupVmics)
            Assert.IsFalse(controller.SelectOverlayCandidate(dup.CandidateKey).Succeeded);

        // Selecting legitimate "dev#0" must succeed for BOTH virtual mic and playback device!
        ActionResult addVmic = controller.SelectOverlayCandidate(legitVmic.CandidateKey);
        Assert.IsTrue(addVmic.Succeeded, addVmic.Message);
        OverlaySnapshot afterSelect = controller.GetSnapshot().Overlay;
        controller.CloseOverlay();
        controller.OpenReselectDestinationOverlay(controller.GetSnapshot().Destinations[0].Id);
        controller.WaitForIdleTasksAsync().Wait(TimeSpan.FromSeconds(5));
        ActionResult addEar = controller.SelectOverlayCandidate(legitEar.CandidateKey);
        Assert.IsTrue(addEar.Succeeded, addEar.Message);

        AppSnapshot snap = controller.GetSnapshot();
        Assert.IsTrue(snap.Destinations.Any(d => d.Kind == DestinationKind.VirtualMic && d.Target.DeviceId == "dev#0"));
        Assert.IsTrue(snap.Destinations.Any(d => d.Kind == DestinationKind.Ear && d.Target.DeviceId == "dev#0"));

        // After RefreshOverlayCandidateStatesLocked, duplicate keys still stay unselectable and unique.
        Assert.AreEqual(afterSelect.Candidates.Count, afterSelect.Candidates.Select(c => c.CandidateKey).Distinct().Count());
        Assert.IsTrue(afterSelect.Candidates
            .Where(c => string.Equals(c.DeviceId, "dev", StringComparison.OrdinalIgnoreCase))
            .All(c => !c.CanSelect));
    }

    private sealed class TestOutputObserver : IMixEngineOutputObserver
    {
        public ConcurrentQueue<(MixEngine Engine, AudioQueue Queue, OutputId Id)> Added { get; } = new();
        public ConcurrentQueue<(MixEngine Engine, OutputId Id)> RemoveEntered { get; } = new();
        public ConcurrentQueue<(MixEngine Engine, OutputId Id)> Removed { get; } = new();

        public void OnOutputAdded(MixEngine engine, AudioQueue queue, OutputId outputId) =>
            Added.Enqueue((engine, queue, outputId));

        public void OnRemoveOutputEntered(MixEngine engine, OutputId outputId) =>
            RemoveEntered.Enqueue((engine, outputId));

        public void OnOutputRemoved(MixEngine engine, OutputId outputId) =>
            Removed.Enqueue((engine, outputId));
    }

    private sealed class TerminalAfterAddLiveOutput(CaptureState terminalState) : ILiveOutput
    {
        private int statusReads;
        private ITransferPermit? permit;
        private RegistrationSignal? registrationSignal;

        public AudioQueue Queue { get; } = new();
        public bool IsPlaceholder => false;
        public bool HasActiveWorker => false;
        public CaptureStatus Status => ReadStatus().Status;
        public bool SawPermitEnabled { get; private set; }
        public bool SawTransferAdmitted { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }

        public void AttachRegistration(RegistrationSignal signal, OutputStartFlag startFlag) =>
            registrationSignal = signal;

        public void Start(ITransferPermit transferPermit) => permit = transferPermit;

        public LiveOutputStatus ReadStatus()
        {
            int n = Interlocked.Increment(ref statusReads);
            if (n == 1)
                return new LiveOutputStatus(new CaptureStatus(CaptureState.Starting, 0, 0, 0), OutputWaitReason.Preparing);

            if (permit is ILiveTransferPermit livePermit && livePermit.IsEnabled())
                SawPermitEnabled = true;
            return new LiveOutputStatus(new CaptureStatus(terminalState, -1234, 0, 0), OutputWaitReason.None);
        }

        public StopResult Stop()
        {
            StopCount++;
            if (permit is ILiveTransferPermit livePermit && livePermit.IsEnabled())
                SawPermitEnabled = true;
            if (permit?.TryBegin() == true)
            {
                SawTransferAdmitted = true;
                permit.End();
            }
            return StopResult.Success;
        }

        public void Dispose()
        {
            DisposeCount++;
            registrationSignal?.MarkOutputFinishedOrNeverStarted();
        }
    }

    private sealed class FakeDosDeviceQuery(DosDeviceQueryResult result) : IDosDeviceQuery
    {
        public DosDeviceQueryResult Query(string deviceName) => result;
    }

    private sealed class RecordingLiveOutputFactory : IOutputFactory
    {
        public ConcurrentQueue<(DestinationKind Kind, string DeviceId, IOutputHandle Handle)> Created { get; } = new();
        public Func<string, IOutputHandle>? OnCreateVirtualMic { get; set; }
        public Func<string, IOutputHandle>? OnCreateEar { get; set; }

        public IOutputHandle CreateVirtualMic(string deviceId)
        {
            IOutputHandle h = OnCreateVirtualMic?.Invoke(deviceId) ?? new ScriptedLiveOutput();
            Created.Enqueue((DestinationKind.VirtualMic, deviceId, h));
            return h;
        }

        public IOutputHandle CreateEar(string deviceId)
        {
            IOutputHandle h = OnCreateEar?.Invoke(deviceId) ?? new ScriptedLiveOutput();
            Created.Enqueue((DestinationKind.Ear, deviceId, h));
            return h;
        }
    }

    private sealed class ScriptedLiveOutput : LiveOutputBase
    {
        private readonly Func<LiveOutputContext, StopResult>? body;
        public int OpenCount { get; private set; }

        public ScriptedLiveOutput(IClock? clock = null, Func<LiveOutputContext, StopResult>? body = null)
            : base(clock, "TestLiveOutput")
        {
            this.body = body;
        }

        protected override StopResult RunAfterRegistered(LiveOutputContext context)
        {
            OpenCount++;
            if (body is not null)
                return body(context);

            context.MarkRunningAndSignalStart();
            context.StopWaitHandle.WaitOne();
            return StopResult.Success;
        }
    }
}
