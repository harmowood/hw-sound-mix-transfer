using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HwSoundMix.Mixing;

namespace HwSoundMix.Recording;

internal static class WavFormat
{
    public const int HeaderBytes = 44;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int BlockBytes = MixFormat.BlockFrames * sizeof(short);

    // RIFFのサイズ欄（36＋データ）が32ビットに収まる最大のブロック数。約12時間25分。
    public const long MaxBlocks = (uint.MaxValue - (HeaderBytes - 8)) / BlockBytes;

    public static void WriteHeader(Span<byte> header, long dataBytes)
    {
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], checked((uint)(HeaderBytes - 8 + dataBytes)));
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], MixFormat.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], MixFormat.SampleRate * sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], BitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], checked((uint)dataBytes));
    }
}

/// <summary>48 kHz・モノラル・16ビットPCMのWAV 1本。書込スレッドだけが使う。</summary>
internal sealed class WavTrackWriter(IRecordingFile file) : IDisposable
{
    private readonly short[] scratch = new short[MixFormat.BlockFrames];
    private long dataBytes;

    /// <summary>現在のデータ量でヘッダーを書く。開いた直後と確定時に呼ぶ。</summary>
    public void WriteHeader()
    {
        Span<byte> header = stackalloc byte[WavFormat.HeaderBytes];
        WavFormat.WriteHeader(header, dataBytes);
        file.WriteAt(0, header);
    }

    public void WriteBlock(ReadOnlySpan<float> samples)
    {
        if (dataBytes / WavFormat.BlockBytes >= WavFormat.MaxBlocks)
            throw new InvalidOperationException("The WAV file has reached its 4 GB limit.");

        SampleConverter.ToInt16(samples, scratch);
        if (!BitConverter.IsLittleEndian)
            BinaryPrimitives.ReverseEndianness(scratch, scratch);
        file.WriteAt(WavFormat.HeaderBytes + dataBytes, MemoryMarshal.AsBytes<short>(scratch));
        dataBytes += WavFormat.BlockBytes;
    }

    public void FlushToDisk() => file.FlushToDisk();
    public void Dispose() => file.Dispose();
}
