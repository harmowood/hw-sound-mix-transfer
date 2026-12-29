namespace HwSoundMix.Mixing;

public readonly record struct QueueStats(int QueuedFrames, long SilenceFrames, long DroppedFrames);

public readonly record struct QueuePosition(int Session, long ReadPosition, long WritePosition, bool Running);

public readonly record struct QueueReadResult(int Session, long StartPosition, int RealFrames, int DroppedFrames);

public sealed class AudioQueue
{
    private const int Capacity = 9_600;
    private const int PrebufferFrames = 960;
    private const int OverrunThreshold = 4_800;

    private readonly Lock gate = new();
    private readonly float[] buffer = new float[Capacity];
    private int head;
    private int count;
    private int session;
    private long readPosition;
    private long writePosition;
    private bool running;
    private bool buffering;
    private bool initialBuffering;
    private long silenceFrames;
    private long droppedFrames;

    public QueueStats Stats
    {
        get
        {
            lock (gate)
                return new QueueStats(count, silenceFrames, droppedFrames);
        }
    }

    public QueuePosition Position
    {
        get
        {
            lock (gate)
                return new QueuePosition(session, readPosition, writePosition, running);
        }
    }

    public int Start()
    {
        lock (gate)
        {
            head = 0;
            count = 0;
            session = unchecked(session + 1);
            readPosition = 0;
            writePosition = 0;
            running = true;
            buffering = true;
            initialBuffering = true;
            silenceFrames = 0;
            droppedFrames = 0;
            return session;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            readPosition += count;
            head = 0;
            count = 0;
            running = false;
            buffering = false;
            initialBuffering = false;
        }
    }

    public void Flush()
    {
        lock (gate)
        {
            if (!running)
                return;

            readPosition += count;
            head = 0;
            count = 0;
            buffering = true;
            initialBuffering = true;
        }
    }

    public void Write(int session, ReadOnlySpan<float> samples)
    {
        lock (gate)
        {
            if (!running || session != this.session || samples.IsEmpty)
                return;

            if (samples.Length >= Capacity)
            {
                long dropped = (long)count + (samples.Length - Capacity);
                droppedFrames += dropped;
                readPosition += dropped;
                writePosition += samples.Length;
                samples.Slice(samples.Length - Capacity, Capacity).CopyTo(buffer);
                head = 0;
                count = Capacity;
                return;
            }

            int overflow = count + samples.Length - Capacity;
            if (overflow > 0)
            {
                head = (head + overflow) % Capacity;
                count -= overflow;
                droppedFrames += overflow;
                readPosition += overflow;
            }

            int tail = (head + count) % Capacity;
            int first = Math.Min(samples.Length, Capacity - tail);
            samples.Slice(0, first).CopyTo(buffer.AsSpan(tail, first));
            int second = samples.Length - first;
            if (second > 0)
                samples.Slice(first, second).CopyTo(buffer.AsSpan(0, second));
            count += samples.Length;
            writePosition += samples.Length;
        }
    }

    public void Read(Span<float> block) => _ = ReadWithInfo(block);

    public QueueReadResult ReadWithInfo(Span<float> block)
    {
        if (block.Length != MixFormat.BlockFrames)
            throw new ArgumentException($"Block length must be {MixFormat.BlockFrames}.", nameof(block));

        lock (gate)
        {
            if (!running)
            {
                block.Clear();
                return new QueueReadResult(session, readPosition, 0, 0);
            }

            if (buffering)
            {
                if (count < PrebufferFrames)
                {
                    block.Clear();
                    if (!initialBuffering)
                        silenceFrames += MixFormat.BlockFrames;
                    return new QueueReadResult(session, readPosition, 0, 0);
                }

                buffering = false;
                initialBuffering = false;
            }

            int dropped = 0;
            if (count > OverrunThreshold)
            {
                dropped = count - PrebufferFrames;
                head = (head + dropped) % Capacity;
                count = PrebufferFrames;
                droppedFrames += dropped;
                readPosition += dropped;
            }

            if (count < MixFormat.BlockFrames)
            {
                int available = count;
                long startPosition = readPosition;
                if (available > 0)
                    CopyOut(block.Slice(0, available));
                block.Slice(available).Clear();
                silenceFrames += MixFormat.BlockFrames - available;
                readPosition += available;
                head = 0;
                count = 0;
                buffering = true;
                return new QueueReadResult(session, startPosition, available, dropped);
            }

            long start = readPosition;
            CopyOut(block);
            head = (head + MixFormat.BlockFrames) % Capacity;
            count -= MixFormat.BlockFrames;
            readPosition += MixFormat.BlockFrames;
            return new QueueReadResult(session, start, MixFormat.BlockFrames, dropped);
        }
    }

    private void CopyOut(Span<float> destination)
    {
        int first = Math.Min(destination.Length, Capacity - head);
        buffer.AsSpan(head, first).CopyTo(destination.Slice(0, first));
        int second = destination.Length - first;
        if (second > 0)
            buffer.AsSpan(0, second).CopyTo(destination.Slice(first, second));
    }
}
