namespace HwSoundMix.Mixing;

public readonly record struct QueueStats(int QueuedFrames, long SilenceFrames, long DroppedFrames);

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

    public int Start()
    {
        lock (gate)
        {
            head = 0;
            count = 0;
            session = unchecked(session + 1);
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
                droppedFrames += (long)count + (samples.Length - Capacity);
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
            }

            int tail = (head + count) % Capacity;
            int first = Math.Min(samples.Length, Capacity - tail);
            samples.Slice(0, first).CopyTo(buffer.AsSpan(tail, first));
            int second = samples.Length - first;
            if (second > 0)
                samples.Slice(first, second).CopyTo(buffer.AsSpan(0, second));
            count += samples.Length;
        }
    }

    public void Read(Span<float> block)
    {
        if (block.Length != MixFormat.BlockFrames)
            throw new ArgumentException($"Block length must be {MixFormat.BlockFrames}.", nameof(block));

        lock (gate)
        {
            if (!running)
            {
                block.Clear();
                return;
            }

            if (buffering)
            {
                if (count < PrebufferFrames)
                {
                    block.Clear();
                    if (!initialBuffering)
                        silenceFrames += MixFormat.BlockFrames;
                    return;
                }

                buffering = false;
                initialBuffering = false;
            }

            if (count > OverrunThreshold)
            {
                int drop = count - PrebufferFrames;
                head = (head + drop) % Capacity;
                count = PrebufferFrames;
                droppedFrames += drop;
            }

            if (count < MixFormat.BlockFrames)
            {
                int available = count;
                if (available > 0)
                    CopyOut(block.Slice(0, available));
                block.Slice(available).Clear();
                silenceFrames += MixFormat.BlockFrames - available;
                head = 0;
                count = 0;
                buffering = true;
                return;
            }

            CopyOut(block);
            head = (head + MixFormat.BlockFrames) % Capacity;
            count -= MixFormat.BlockFrames;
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
