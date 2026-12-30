using HwSoundMix.MicLink;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputMicTests
{
    private sealed class Link(string scenario) : IMicDevice, IDosDeviceQuery, IOutputWaiter, IClock
    {
        public VirtualMicOutput Output = null!;
        public readonly TransferPermit Parent = new();
        public int Writes, Closes, Session, Cycle;
        public long Now, Bytes;
        public long Frequency => 1000;
        public long GetTimestamp() => Now;
        public bool Invalid;
        public readonly List<short> Received = [];
        public readonly float[] Samples = Enumerable.Range(1, 1440).Select(i => i / 32768f).ToArray();
        public DosDeviceQueryResult Query(string name) => new(DosDeviceQueryStatus.Found, @"\Device\HwSoundMixMic1");
        public void Dispose()
        {
            Invalid |= Parent.InFlight != 0;
            Closes++;
        }
        public bool Wait(WaitHandle stop, int ms)
        {
            Cycle++;
            Now += 10;
            Invalid |= ms < 10;
            if (scenario == "stall") return Cycle > 101;
            if (scenario == "steady")
            {
                if (Cycle == 21) Bytes = GC.GetAllocatedBytesForCurrentThread();
                if (Cycle == 1021)
                {
                    Bytes = GC.GetAllocatedBytesForCurrentThread() - Bytes;
                    return true;
                }
                Output.Queue.Write(Session, Samples.AsSpan(0, 480));
                return false;
            }
            if (scenario == "waiting")
            {
                if (Cycle == 1)
                {
                    Invalid |= Writes != 0 || Output.ReadStatus().WaitReason != OutputWaitReason.WaitingForCapture;
                    Output.Queue.Write(Session, Enumerable.Repeat(-.5f, 1440).ToArray());
                    return false;
                }
                if (Cycle == 2)
                {
                    Invalid |= Output.Status.State != CaptureState.Running || Output.ReadStatus().WaitReason != OutputWaitReason.None;
                    return false;
                }
                return true;
            }
            if (Cycle == 1) Output.Queue.Write(Session, Samples);
            return Cycle > 3;
        }

        public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
        {
            output.Clear();
            if (scenario == "steady") WriteInt64LittleEndian(output[32..], Cycle * 480L);
            WriteInt32LittleEndian(output, 56);
            WriteInt32LittleEndian(output[4..], 1);
            WriteInt32LittleEndian(output[8..], 1);
            WriteInt32LittleEndian(output[12..], 17);
            WriteInt32LittleEndian(output[20..], 9600);
            if (command == 0x8A5DA004)
            {
                Invalid |= input.Length != 24 || ReadInt32LittleEndian(input) != 24 ||
                    ReadInt32LittleEndian(input[4..]) != 1 || ReadInt32LittleEndian(input[8..]) != 48000 ||
                    ReadInt32LittleEndian(input[12..]) != 1 || ReadInt32LittleEndian(input[16..]) != 16 ||
                    ReadInt32LittleEndian(input[20..]) != 0;
                if (scenario == "waiting") output[8] = 0;
                if (scenario == "length") return 55;
                if (int.TryParse(scenario, out int field))
                    WriteInt32LittleEndian(output[field..], field == 12 ? 0 : 2);
            }
            else if (command == 0x8A5D6008)
            {
                Invalid |= !input.IsEmpty;
                int queued = scenario == "stall" ? 1440 : scenario == "waiting" && Cycle == 1 ? 0 : 960;
                WriteInt32LittleEndian(output[16..], queued);
                if (scenario == "loss") output[8] = 0;
                if (scenario == "consumed") WriteInt64LittleEndian(output[32..], 1441);
                if (scenario == "backward") output[40] = 0;
            }
            else
            {
                Writes++;
                int count = ReadInt32LittleEndian(input[4..]);
                Invalid |= command != 0x8A5DA00C || ReadInt32LittleEndian(input) != 12 ||
                    input.Length != 12 + 2 * count || ReadInt32LittleEndian(input[8..]) != 17 ||
                    count != (Writes == 1 ? 1440 : 480) || Parent.InFlight != 1;
                int accepted = Writes == 2 && scenario is "partial" or "cancel" ? 137 : count;
                if (scenario == "switch" && Writes == 2) { output[12] = 18; accepted = 0; }
                if (scenario == "zero") accepted = 0;
                if (scenario == "excess") accepted++;
                if (scenario == "backward") output[40] = 1;
                WriteInt32LittleEndian(output[24..], accepted);
                WriteInt32LittleEndian(output[16..], Writes == 1 ? 1440 : 960 + accepted);
                for (int i = 0; i < Math.Min(accepted, count); i++)
                {
                    short pcm = ReadInt16LittleEndian(input[(12 + 2 * i)..]);
                    if (Writes == 1 || scenario == "waiting") Invalid |= pcm != 0;
                    else if (scenario == "partial") Received.Add(pcm);
                }
                if (scenario == "cancel" && Writes == 2) Parent.Revoke();
            }
            return 56;
        }
    }

    [TestMethod]
    [DataRow("length")]
    [DataRow("0")]
    [DataRow("4")]
    [DataRow("8")]
    [DataRow("12")]
    [DataRow("16")]
    [DataRow("20")]
    [DataRow("24")]
    [DataRow("28")]
    [DataRow("32")]
    [DataRow("40")]
    [DataRow("48")]
    [DataRow("consumed")]
    [DataRow("backward")]
    [DataRow("zero")]
    [DataRow("excess")]
    [DataRow("loss")]
    [DataRow("switch")]
    [DataRow("stall")]
    [DataRow("waiting")]
    [DataRow("partial")]
    [DataRow("cancel")]
    [DataRow("steady")]
    public void Cond06_07_09_12_WireContract(string scenario)
    {
        var link = new Link(scenario);
        using var output = new VirtualMicOutput("HwSoundMixMic1", link, () => link, link, link);
        link.Output = output;
        link.Session = output.Queue.Start();
        var permit = new TransferPermit(link.Parent);
        Assert.IsTrue(link.Parent.TryActivate() && permit.TryActivate());
        output.Start(permit);
        RecoveryRig.Until(() => !output.HasActiveWorker);
        Assert.IsFalse(link.Invalid);
        Assert.AreEqual(1, link.Closes);
        Assert.AreEqual(0, permit.InFlight);
        Assert.AreEqual(OutputWaitReason.None, output.ReadStatus().WaitReason);
        var expected = scenario switch
        {
            "loss" or "switch" => CaptureState.Lost,
            "partial" or "waiting" or "steady" or "cancel" => CaptureState.Stopped,
            _ => CaptureState.Failed
        };
        Assert.AreEqual(expected, output.Status.State);
        int writes = scenario switch
        {
            "partial" => 4, "steady" => 1021,
            "waiting" or "switch" or "cancel" => 2,
            "excess" or "zero" or "stall" or "loss" or "consumed" or "backward" => 1,
            _ => 0
        };
        Assert.AreEqual(writes, link.Writes);
        if (scenario == "stall") Assert.AreEqual(1000L, link.Now);
        if (scenario == "steady") Assert.AreEqual(0L, link.Bytes);
        if (scenario == "partial")
            CollectionAssert.AreEqual(Enumerable.Range(1, 1097).Select(i => (short)i).ToArray(), link.Received);
    }
}
