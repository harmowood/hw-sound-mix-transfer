using HwSoundMix.Mixing;

namespace HwSoundMix.Recording;

/// <summary>
/// 音声スレッド1本が書き、書込スレッド1本が読むリングバッファー。全音源分の1ブロックを一括で公開する。
/// 読み書きともロック、ヒープ割り当て、I/Oを使わず、例外も出さない。
/// </summary>
internal sealed class RecordingRingBuffer
{
    private readonly float[] samples;
    private readonly long[] blockIndices;
    private readonly int blockSamples;

    // 累計の位置。writePositionは音声スレッドだけ、readPositionは書込スレッドだけが進める。
    private long writePosition;
    private long readPosition;

    public RecordingRingBuffer(int capacity, int trackCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(trackCount, 1);
        blockSamples = trackCount * MixFormat.BlockFrames;
        samples = new float[checked(capacity * blockSamples)];
        blockIndices = new long[capacity];
    }

    public int Count
    {
        get
        {
            // 先に読む位置を取ると、差が負になることはない。
            long read = Volatile.Read(ref readPosition);
            return (int)Math.Min(Volatile.Read(ref writePosition) - read, blockIndices.Length);
        }
    }

    /// <summary>音声スレッド用。満杯または長さが違えば、何も書かずにfalseを返す。</summary>
    public bool TryWriteBlock(long blockIndex, ReadOnlySpan<float> packedSourceSamples)
    {
        long write = writePosition;
        if (packedSourceSamples.Length != blockSamples
            || write - Volatile.Read(ref readPosition) >= blockIndices.Length)
            return false;

        int slot = (int)(write % blockIndices.Length);
        packedSourceSamples.CopyTo(samples.AsSpan(slot * blockSamples, blockSamples));
        blockIndices[slot] = blockIndex;
        Volatile.Write(ref writePosition, write + 1); // ここまでの書き込みを公開する
        return true;
    }

    /// <summary>書込スレッド用。得た範囲は<see cref="Advance"/>を呼ぶまで上書きされない。</summary>
    public bool TryPeek(out long blockIndex, out ReadOnlySpan<float> packedSourceSamples)
    {
        long read = readPosition;
        if (read == Volatile.Read(ref writePosition))
        {
            blockIndex = 0;
            packedSourceSamples = default;
            return false;
        }

        int slot = (int)(read % blockIndices.Length);
        blockIndex = blockIndices[slot];
        packedSourceSamples = samples.AsSpan(slot * blockSamples, blockSamples);
        return true;
    }

    /// <summary>書込スレッド用。<see cref="TryPeek"/>で得たスロットを返す。</summary>
    public void Advance() => Volatile.Write(ref readPosition, readPosition + 1);
}
