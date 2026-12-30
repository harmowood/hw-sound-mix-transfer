// 仮想マイクの制御デバイスへ、仕様外の要求と乱数の入力を送る（受け入れテストの条件23）。
// 期待する番号は、docs/specs/m1-mic-interface.md「ドライバーが検査する項目」から書いた。
// 送信プログラムの部品は使わない。同じ誤りを見逃さないため。
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

return ProbeCommand.Run(args, RunProbe, Console.Error);

static int RunProbe(string path, bool capture, int seconds)
{
    const uint ReadWrite = 0xC0000000;
    const uint Connect = 0x8A5DA004, Status = 0x8A5D6008, Write = 0x8A5DA00C;
    const int StatusSize = 56, MaxFrames = 4800, Capacity = 9600;
    const int NotFound = 2, Denied = 5, InvalidFunction = 1, BadCommand = 22, Sharing = 32,
        NotSupported = 50, InvalidParameter = 87, TooSmall = 122, Revision = 1306, BadSize = 1784;
    const int Seed = 20261228;

    var failures = new List<string>();
    int failureCount = 0, cases = 0;
    bool hasInitialGeneration = false;
    uint initialGeneration = 0;
    byte[] output = new byte[StatusSize + 8];

    SafeFileHandle device = Open(path, ReadWrite, 0, out int opened);
    if (opened != 0)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { result = "error", error = $"CreateFileW {opened}" }));
        return 3;
    }

    // 開いた直後。まだCONNECTしていない。
    Send("接続前のSTATUS", Status, [], StatusSize, BadCommand);
    Send("接続前のWRITE", Write, WriteRequest(12, 1, 0, 14), StatusSize, BadCommand);
    Expect("使用中に開く", OpenCode(path, ReadWrite, 0), Sharing);
    foreach (uint code in new uint[]
    {
        0, uint.MaxValue, 0x8A5DA000, 0x8A5DA010, 0x8A5DBFFC, // 番号が違う
        0x8A5DA005, 0x8A5DA006, 0x8A5DA007, 0x8A5D600B, 0x8A5DA00F, // 受け渡し方法が違う
        0x8A5D2004, 0x8A5D6004, 0x8A5DE004, 0x8A5D2008, 0x8A5DA008, 0x8A5D200C, // 権限が違う
        0x0022A004, 0x8A5C6008 // デバイスの種類が違う
    })
        Send($"知らない命令 0x{code:X8}", code, new byte[24], StatusSize, InvalidFunction);

    foreach (int length in new[] { 0, 1, 55 })
    {
        Send($"CONNECT 出力{length}バイト", Connect, ConnectRequest(), length, TooSmall);
        Send($"STATUS 出力{length}バイト", Status, [], length, TooSmall);
        Send($"WRITE 出力{length}バイト", Write, WriteRequest(12, 1, 0, 14), length, TooSmall);
    }
    foreach (int length in new[] { 0, 1, 4, 23, 25, 4096 })
        Send($"CONNECT 入力{length}バイト", Connect, Resize(ConnectRequest(), length), StatusSize, BadSize);
    foreach (uint value in new uint[] { 0, 23, 25, uint.MaxValue })
        Send($"CONNECT size={value}", Connect, ConnectRequest(0, value), StatusSize, BadSize);
    foreach (uint value in new uint[] { 0, 2, uint.MaxValue })
        Send($"CONNECT version={value}", Connect, ConnectRequest(1, value), StatusSize, Revision);
    foreach (uint value in new uint[] { 0, 44100, 47999, 48001, 96000, uint.MaxValue })
        Send($"CONNECT sampleRate={value}", Connect, ConnectRequest(2, value), StatusSize, NotSupported);
    foreach (uint value in new uint[] { 0, 2, uint.MaxValue })
        Send($"CONNECT channels={value}", Connect, ConnectRequest(3, value), StatusSize, NotSupported);
    foreach (uint value in new uint[] { 0, 8, 24, 32, uint.MaxValue })
        Send($"CONNECT bitsPerSample={value}", Connect, ConnectRequest(4, value), StatusSize, NotSupported);
    foreach (uint value in new uint[] { 1, uint.MaxValue })
        Send($"CONNECT reserved={value}", Connect, ConnectRequest(5, value), StatusSize, InvalidParameter);
    Send("断られた後のSTATUS", Status, [], StatusSize, BadCommand);

    Send("CONNECT", Connect, ConnectRequest(), StatusSize, 0);
    initialGeneration = Field(12);
    hasInitialGeneration = true;
    uint generation = initialGeneration;
    if ((Field(8) == 1) != capture)
        Fail($"録音の状態が指定と違う（capturing={Field(8)}）");
    if (capture && initialGeneration == 0)
        Fail("録音中なのに録音番号が0");
    Send("2回目のCONNECT", Connect, ConnectRequest(), StatusSize, BadCommand);
    foreach (int length in new[] { 1, 56, 4096 })
        Send($"STATUS 入力{length}バイト", Status, new byte[length], StatusSize, BadSize);
    foreach (int length in new[] { 0, 1, 11 })
        Send($"WRITE 入力{length}バイト", Write, WriteRequest(12, 1, generation, length), StatusSize, BadSize);
    foreach (uint value in new uint[] { 0, 11, 13, uint.MaxValue })
        Send($"WRITE size={value}", Write, WriteRequest(value, 1, generation, 14), StatusSize, BadSize);
    foreach (uint value in new uint[] { 0, MaxFrames + 1, 0x7FFFFFFF, 0x80000000, 0x80000001, uint.MaxValue })
        Send($"WRITE frameCount={value}", Write, WriteRequest(12, value, generation, 14), StatusSize, InvalidParameter);
    foreach (int length in new[] { 12, 13, 15, 16, 12 + MaxFrames * 2 })
        Send($"WRITE 1フレームで入力{length}バイト", Write, WriteRequest(12, 1, generation, length), StatusSize, BadSize);
    foreach (int length in new[] { 12, 11 + MaxFrames * 2, 13 + MaxFrames * 2 })
        Send($"WRITE {MaxFrames}フレームで入力{length}バイト", Write, WriteRequest(12, MaxFrames, generation, length), StatusSize, BadSize);

    // 断られた命令は、待ち行列も数値も変えない。
    Send("断られた後のSTATUS", Status, [], StatusSize, 0);
    if (Field(16) != 0 || Long(32) != 0 || Long(40) != 0 || Long(48) != 0)
        Fail("断られた命令で数値が変わった");
    Send("違う録音番号のWRITE", Write, WriteRequest(12, 1, generation + 1, 14), StatusSize, 0);
    if (Field(24) != 0)
        Fail("違う録音番号のWRITEを受け取った");

    // 作成、終了、デバイス制御のほかは、すべて断る。
    byte[] bytes = new byte[16];
    Expect("ReadFile", Code(Native.ReadFile(device, bytes, bytes.Length, out _, 0)), InvalidFunction);
    Expect("ReadFile 0バイト", Code(Native.ReadFile(device, bytes, 0, out _, 0)), InvalidFunction);
    Expect("WriteFile", Code(Native.WriteFile(device, bytes, bytes.Length, out _, 0)), InvalidFunction);
    Expect("FlushFileBuffers", Code(Native.FlushFileBuffers(device)), InvalidFunction);
    Expect("GetFileSizeEx", Code(Native.GetFileSizeEx(device, out _)), InvalidFunction);
    Expect("LockFile", Code(Native.LockFile(device, 0, 0, 1, 0)), InvalidFunction);
    Send("ほかの要求の後のSTATUS", Status, [], StatusSize, 0);

    device.Dispose();
    Expect("後ろに名前が続く", OpenCode(path + @"\extra", ReadWrite, 0), NotFound);
    Expect("後ろに区切りだけが続く", OpenCode(path + @"\", ReadWrite, 0), NotFound);
    Expect("権限0で開く", OpenCode(path, 0, 0), Denied);
    Expect("読み取りだけで開く", OpenCode(path, 0x80000000, 0), Denied);
    Expect("書き込みだけで開く", OpenCode(path, 0x40000000, 0), Denied);
    foreach (uint share in new uint[] { 1, 2, 4, 7 })
        Expect($"共有モード{share}で開く", OpenCode(path, ReadWrite, share), InvalidParameter);

    int races = OpenRace();
    int randomCalls = RandomCalls(TimeSpan.FromSeconds(seconds));
    if (randomCalls < 1000)
        Fail($"乱数の命令が少なすぎる（{randomCalls}件）");

    // 最後に、正しい手順でまだ使えること。
    device = Open(path, ReadWrite, 0, out opened);
    Expect("最後に開く", opened, 0);
    if (opened == 0)
    {
        Send("最後のCONNECT", Connect, ConnectRequest(), StatusSize, 0);
        if ((Field(8) == 1) != capture)
            Fail($"最後に録音の状態が変わっていた（capturing={Field(8)}）");
        if (Field(12) != initialGeneration)
            Fail($"最後に録音番号が変わっていた（{Field(12)} != {initialGeneration}）");
        device.Dispose();
    }

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result = failureCount == 0 ? "ok" : "error", cases, races, randomCalls, seed = Seed, failureCount, failures
    }));
    return failureCount == 0 ? 0 : 1;

    void Fail(string message)
    {
        if (++failureCount <= 20)
            failures.Add(message);
    }

    void Expect(string name, int actual, int expected)
    {
        cases++;
        if (actual != expected)
            Fail($"{name}: {actual}（期待 {expected}）");
    }

    void Send(string name, uint code, byte[] input, int outputLength, int expected)
    {
        int actual = Control(code, input, outputLength, out int returned);
        Expect(name, actual, expected);
        CheckReply(name, code, input, actual, returned);
    }

    int Control(uint code, byte[] input, int outputLength, out int returned)
    {
        Array.Clear(output);
        return Code(Native.DeviceIoControl(device, code, input, input.Length, output, outputLength, out returned, 0));
    }

    // 成功なら56バイトの正しいStatus。失敗したときの長さは、Windowsが書き込まないことがあるため、ここでは確かめない。
    void CheckReply(string name, uint command, byte[] input, int code, int returned)
    {
        if (code != 0)
            return;
        if (returned != StatusSize)
        {
            Fail($"{name}: 応答が{returned}バイト");
            return;
        }
        uint capturing = Field(8);
        uint replyGeneration = Field(12);
        uint queued = Field(16);
        uint accepted = Field(24);
        if (Field(0) != StatusSize || Field(4) != 1 || capturing > 1 ||
            (capturing == 1 && replyGeneration == 0) ||
            queued > Capacity || Field(20) != Capacity || Field(28) != 0)
        {
            Fail($"{name}: 応答の内容が不正");
            return;
        }
        if (hasInitialGeneration && replyGeneration != initialGeneration)
            Fail($"{name}: 録音番号が変わった（{replyGeneration} != {initialGeneration}）");
        if (command != Write)
        {
            if (accepted != 0)
                Fail($"{name}: WRITE以外でacceptedFrames={accepted}");
            return;
        }
        if (input.Length < 12)
        {
            Fail($"{name}: 入力{input.Length}バイトのWRITEが成功した");
            return;
        }
        uint sentFrames = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(4));
        uint sentGeneration = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(8));
        if (sentFrames is 0 or > MaxFrames)
            Fail($"{name}: 不正なframeCount={sentFrames}のWRITEが成功した");
        else if (accepted > sentFrames || accepted > MaxFrames)
            Fail($"{name}: acceptedFrames={accepted}（送信 {sentFrames}）");
        else if ((capturing == 0 || sentGeneration != replyGeneration) && accepted != 0)
            Fail($"{name}: 条件外でacceptedFrames={accepted}（capturing={capturing}, gen={sentGeneration}/{replyGeneration}）");
        else if (capturing == 1 && sentGeneration == replyGeneration && queued < Capacity && accepted == 0)
            Fail($"{name}: 空きがあるのにacceptedFrames=0（queued={queued}/{Capacity}）");
    }

    uint Field(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(offset));
    ulong Long(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(offset));

    // 4つのスレッドで開閉を争う。同時に開けるのは1つだけ。
    // 保持時間を確保して、重なりを検出できる時間を広げる。
    int OpenRace()
    {
        int holders = 0, wins = 0, overlaps = 0;
        var unexpected = new int[1];
        var clock = Stopwatch.StartNew();
        var duration = TimeSpan.FromSeconds(2);
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (clock.Elapsed < duration)
            {
                SafeFileHandle handle = Open(path, ReadWrite, 0, out int code);
                if (code == 0)
                {
                    if (Interlocked.Increment(ref holders) != 1)
                        Interlocked.Increment(ref overlaps);
                    int win = Interlocked.Increment(ref wins);
                    Thread.SpinWait(500);
                    if ((win & 31) == 0)
                        Thread.Sleep(1);
                    else
                        Thread.Yield();
                    if (Volatile.Read(ref holders) != 1)
                        Interlocked.Increment(ref overlaps);
                    Interlocked.Decrement(ref holders);
                }
                else if (code != Sharing)
                    Interlocked.CompareExchange(ref unexpected[0], code, 0);
                handle.Dispose();
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        if (overlaps != 0)
            Fail($"同時に2つ以上開けた（{overlaps}回）");
        if (unexpected[0] != 0)
            Fail($"開閉の競争で予期しない番号 {unexpected[0]}");
        if (wins == 0)
            Fail("開閉の競争で一度も開けなかった");
        return wins;
    }

    // 正しい命令を土台に、一部を乱数で壊して送る。結果は毎回、仕様の表から求めた番号と比べる。
    int RandomCalls(TimeSpan duration)
    {
        var random = new Random(Seed);
        var clock = Stopwatch.StartNew();
        int calls = 0;
        while (clock.Elapsed < duration && failureCount < 20)
        {
            device = Open(path, ReadWrite, 0, out int code);
            Expect("乱数の前に開く", code, 0);
            cases--; // 決まった検査の件数には数えない
            if (code != 0)
                break;
            bool connected = false;
            for (int i = 0; i < 500; i++, calls++)
            {
                uint command = random.Next(8) switch
                {
                    0 => (uint)random.NextInt64(1L << 32),
                    1 => 0x8A5D0000 | (uint)random.Next(1 << 16),
                    2 or 3 => Connect,
                    4 => Status,
                    _ => Write
                };
                byte[] input = RandomInput(random, command);
                int outputLength = random.Next(8) == 0 ? random.Next(StatusSize + 8) : StatusSize;
                int expected = Expected(command, input, outputLength, connected);
                int actual = Control(command, input, outputLength, out int returned);
                if (actual != expected)
                    Fail($"乱数 {calls}件目 0x{command:X8} 入力{input.Length} 出力{outputLength}: {actual}（期待 {expected}）");
                CheckReply($"乱数 {calls}件目 0x{command:X8}", command, input, actual, returned);
                if (command == Connect && actual == 0)
                    connected = true;
                if (actual == 0)
                    generation = Field(12);
            }
            device.Dispose();
        }
        return calls;
    }

    byte[] RandomInput(Random random, uint command)
    {
        byte[] input;
        if (command == Connect)
            input = random.Next(4) == 0 ? ConnectRequest() : ConnectRequest(random.Next(6), RandomValue(random));
        else if (command == Write)
        {
            uint frames = random.Next(8) == 0 ? RandomValue(random) : (uint)random.Next(1, 200);
            int length = 12 + (int)Math.Min(frames, MaxFrames) * 2;
            input = WriteRequest(random.Next(8) == 0 ? RandomValue(random) : 12, frames, random.Next(2) == 0 ? generation : RandomValue(random), length);
            random.NextBytes(input.AsSpan(Math.Min(12, input.Length)));
        }
        else
            input = random.Next(2) == 0 ? [] : new byte[random.Next(200)];

        switch (random.Next(8))
        {
            case 0: // 長さを変える
                input = Resize(input, random.Next(input.Length + 16));
                break;
            case 1: // すべて乱数にする
                input = new byte[random.Next(12 + MaxFrames * 2 + 64)];
                random.NextBytes(input);
                break;
        }
        return input;
    }

    static uint RandomValue(Random random) => random.Next(4) switch
    {
        0 => (uint)random.NextInt64(1L << 32),
        1 => uint.MaxValue - (uint)random.Next(16),
        2 => 0x80000000 - 8 + (uint)random.Next(16),
        _ => (uint)random.Next(MaxFrames - 8, MaxFrames + 8)
    };

    static int Expected(uint command, byte[] input, int outputLength, bool connected)
    {
        if (command is not (Connect or Status or Write))
            return InvalidFunction;
        if (outputLength < StatusSize)
            return TooSmall;
        uint At(int index) => BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(index * 4));
        if (command == Connect)
            return input.Length != 24 || At(0) != 24 ? BadSize
                : At(1) != 1 ? Revision
                : At(2) != 48000 || At(3) != 1 || At(4) != 16 ? NotSupported
                : At(5) != 0 ? InvalidParameter
                : connected ? BadCommand : 0;
        if (!connected)
            return BadCommand;
        if (command == Status)
            return input.Length != 0 ? BadSize : 0;
        return input.Length < 12 || At(0) != 12 ? BadSize
            : At(1) is 0 or > MaxFrames ? InvalidParameter
            : input.Length != 12 + At(1) * 2 ? BadSize : 0;
    }

    static byte[] ConnectRequest(int changed = -1, uint value = 0)
    {
        uint[] fields = [24, 1, 48000, 1, 16, 0];
        if (changed >= 0)
            fields[changed] = value;
        return MemoryMarshal.AsBytes<uint>(fields).ToArray();
    }

    static byte[] WriteRequest(uint size, uint frames, uint generation, int length) =>
        Resize(MemoryMarshal.AsBytes<uint>([size, frames, generation]).ToArray(), length);

    static byte[] Resize(byte[] data, int length)
    {
        Array.Resize(ref data, length);
        return data;
    }

    static SafeFileHandle Open(string path, uint access, uint share, out int code)
    {
        SafeFileHandle handle = Native.CreateFileW(path, access, share, 0, 3, 0, 0);
        code = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return handle;
    }

    static int OpenCode(string path, uint access, uint share)
    {
        using SafeFileHandle handle = Open(path, access, share, out int code);
        return code;
    }

    static int Code(bool succeeded) => succeeded ? 0 : Marshal.GetLastPInvokeError();
}

internal static class ProbeCommand
{
    internal static int Run(string[] args, Func<string, bool, int, int> runProbe, TextWriter error)
    {
        if (args.Length is < 2 or > 3 || args[0] is not ("idle" or "capture") ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
            seconds is < 1 or > 60 || (args.Length == 3 && args[2] is not ("1" or "2")))
        {
            error.WriteLine("hwprobe idle|capture <seconds 1-60> [1|2]");
            return 2;
        }

        string path = args.Length == 3 && args[2] == "2" ? @"\\.\HwSoundMixMic2" : @"\\.\HwSoundMixMic1";
        return runProbe(path, args[0] == "capture", seconds);
    }
}

internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle device, [Out] byte[] buffer, int size, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle device, byte[] buffer, int size, out int written, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FlushFileBuffers(SafeFileHandle device);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetFileSizeEx(SafeFileHandle device, out long size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool LockFile(SafeFileHandle device, uint offsetLow, uint offsetHigh, uint sizeLow, uint sizeHigh);
}
