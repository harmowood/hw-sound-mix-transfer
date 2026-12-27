using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Capture.Tests;

[TestClass]
public sealed class ProcessRelationTests
{
    [TestMethod]
    public void GetRelation_DirectGrandparentAndEqualStartTimeReturnRelatedInBothOrders()
    {
        var processes = new Dictionary<int, ProcessNode>
        {
            [10] = new(10, 0, 100, @"C:\Windows\explorer.exe", true),
            [100] = new(100, 10, 200, @"C:\Apps\launcher.exe", true),
            [200] = new(200, 100, 300, @"C:\Apps\helper.exe", true),
            [300] = new(300, 200, 300, @"C:\Apps\worker.exe", true), // same StartTime as parent 200
        };

        var launcher = new ProcessKey(100, 200);
        var helper = new ProcessKey(200, 300);
        var worker = new ProcessKey(300, 300);

        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(launcher, helper, processes));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(helper, launcher, processes));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(launcher, worker, processes));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(worker, launcher, processes));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(helper, worker, processes));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(worker, helper, processes));
    }

    [TestMethod]
    public void GetRelation_SiblingsDisjointRootsAndSelfReturnUnrelatedEvenWhenOlderGrandparentExited()
    {
        var processes = new Dictionary<int, ProcessNode>
        {
            // explorer(10) has a dead/missing parent (5, e.g. userinit.exe exited),
            // but explorer started at 100 < both appA(200) and appB(300), so siblings are definitely Unrelated!
            [10] = new(10, 5, 100, @"C:\Windows\explorer.exe", true),
            [100] = new(100, 10, 200, @"C:\Apps\appA.exe", true),
            [200] = new(200, 10, 300, @"C:\Apps\appB.exe", true),
            [300] = new(300, 0, 250, @"C:\Apps\rootService.exe", true),
        };

        var appA = new ProcessKey(100, 200);
        var appB = new ProcessKey(200, 300);
        var rootService = new ProcessKey(300, 250);

        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(appA, appB, processes));
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(appB, appA, processes));
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(appA, rootService, processes));
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(appB, rootService, processes));
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(appA, appA, processes));
    }

    [TestMethod]
    public void GetRelation_PidReuseNeverProducesFalseRelatedAndReportsUnknownWhenUncertain()
    {
        // Scenario A: Original parent PID 100 (StartTime 200) spawned child PID 200 (StartTime 300),
        // then PID 100 exited and was reused by an unrelated process X (PID 100, StartTime 500) under explorer(10, t=50).
        var processes = new Dictionary<int, ProcessNode>
        {
            [10] = new(10, 0, 50, @"C:\Windows\explorer.exe", true),
            [100] = new(100, 10, 500, @"C:\Apps\reused.exe", true),
            [200] = new(200, 100, 300, @"C:\Apps\child.exe", true),
        };

        var originalParent = new ProcessKey(100, 200);
        var reusedProcess = new ProcessKey(100, 500);
        var child = new ProcessKey(200, 300);

        // Reused newer process (100, 500) and older child (200, 300) are definitely Unrelated!
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(reusedProcess, child, processes));
        Assert.AreEqual(ProcessRelation.Unrelated, ProcessTree.GetRelation(child, reusedProcess, processes));

        // Original dead parent (100, 200) vs child (200, 300): child's parent PID 100 was reused, so cannot verify -> Unknown!
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(originalParent, child, processes));
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(child, originalParent, processes));

        // Scenario B: Stale child key whose PID was reused (key StartTime != live node StartTime) -> Unknown!
        var staleChildKey = new ProcessKey(200, 150);
        var explorer = new ProcessKey(10, 50);
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(explorer, staleChildKey, processes));
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(staleChildKey, explorer, processes));
    }

    [TestMethod]
    public void GetRelation_MissingUnreadableExitedOrCyclicNodesReturnUnknown()
    {
        // (1) Missing intermediate parent between A(t=100) and B(t=300) -> Unknown
        var missingMiddle = new Dictionary<int, ProcessNode>
        {
            [100] = new(100, 0, 100, @"C:\Apps\a.exe", true),
            [200] = new(200, 150, 300, @"C:\Apps\b.exe", true), // 150 missing/unreadable
        };
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(200, 300), missingMiddle));
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(200, 300), new ProcessKey(100, 100), missingMiddle));

        // (2) Exited intermediate parent -> Unknown
        var exitedMiddle = new Dictionary<int, ProcessNode>
        {
            [100] = new(100, 0, 100, @"C:\Apps\a.exe", true),
            [150] = new(150, 100, 200, @"C:\Apps\mid.exe", false),
            [200] = new(200, 150, 300, @"C:\Apps\b.exe", true),
        };
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(200, 300), exitedMiddle));

        // (3) Target process missing or exited -> Unknown
        var exitedTarget = new Dictionary<int, ProcessNode>
        {
            [100] = new(100, 0, 100, @"C:\Apps\a.exe", true),
            [200] = new(200, 100, 300, @"C:\Apps\b.exe", false),
        };
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(200, 300), exitedTarget));
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(999, 300), exitedTarget));

        // (4) Parent missing from Toolhelp32 snapshot (ParentProcessId == -1) -> Unknown
        var missingSnapshotParent = new Dictionary<int, ProcessNode>
        {
            [100] = new(100, 0, 100, @"C:\Apps\a.exe", true),
            [200] = new(200, -1, 300, @"C:\Apps\b.exe", true),
        };
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(200, 300), missingSnapshotParent));

        // (5) Cycle with equal StartTime terminates safely and returns Unknown for outside target
        var cycle = new Dictionary<int, ProcessNode>
        {
            [100] = new(100, 0, 100, @"C:\Apps\a.exe", true),
            [600] = new(600, 601, 200, @"C:\Apps\c1.exe", true),
            [601] = new(601, 600, 200, @"C:\Apps\c2.exe", true),
        };
        Assert.AreEqual(ProcessRelation.Unknown, ProcessTree.GetRelation(new ProcessKey(100, 100), new ProcessKey(600, 200), cycle));
        Assert.AreEqual(ProcessRelation.Related, ProcessTree.GetRelation(new ProcessKey(600, 200), new ProcessKey(601, 200), cycle));
    }

    [TestMethod]
    public void GetProcessRelation_ValidatesArgumentsPlatformAndHandlesUnreadableProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                CaptureSources.GetProcessRelation(new ProcessKey(100, 1), new ProcessKey(200, 2)));
            return;
        }

        Assert.ThrowsExactly<ArgumentException>(() =>
            CaptureSources.GetProcessRelation(new ProcessKey(0, 1), new ProcessKey(200, 2)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            CaptureSources.GetProcessRelation(new ProcessKey(-1, 1), new ProcessKey(200, 2)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            CaptureSources.GetProcessRelation(new ProcessKey(100, 1), new ProcessKey(0, 2)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            CaptureSources.GetProcessRelation(new ProcessKey(100, 1), new ProcessKey(-5, 2)));

        // Identical key -> Unrelated
        var selfWrongStart = new ProcessKey(Environment.ProcessId, 1);
        Assert.AreEqual(ProcessRelation.Unrelated, CaptureSources.GetProcessRelation(selfWrongStart, selfWrongStart));

        // Non-existent / mismatched StartTime processes -> Unknown
        Assert.AreEqual(
            ProcessRelation.Unknown,
            CaptureSources.GetProcessRelation(new ProcessKey(Environment.ProcessId, 1), new ProcessKey(int.MaxValue - 1, 2)));
    }

    [TestMethod]
    public void GetProcessRelation_LiveChildProcessOnWindowsReturnsRelated()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using Process self = Process.GetCurrentProcess();
        var selfKey = new ProcessKey(self.Id, self.StartTime.ToFileTimeUtc());

        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using Process? child = Process.Start(psi);
        Assert.IsNotNull(child);

        try
        {
            var childKey = new ProcessKey(child.Id, child.StartTime.ToFileTimeUtc());

            Assert.AreEqual(ProcessRelation.Related, CaptureSources.GetProcessRelation(selfKey, childKey));
            Assert.AreEqual(ProcessRelation.Related, CaptureSources.GetProcessRelation(childKey, selfKey));

            // Mismatched StartTime on the same live PID must not be mistaken for Related.
            var wrongStartChildKey = new ProcessKey(child.Id, childKey.StartTime + 1);
            Assert.AreEqual(ProcessRelation.Unknown, CaptureSources.GetProcessRelation(selfKey, wrongStartChildKey));
        }
        finally
        {
            try
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
                child.WaitForExit(5_000);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
