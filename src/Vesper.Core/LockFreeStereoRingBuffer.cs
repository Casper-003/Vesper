namespace Vesper.Core;

// Single-producer single-consumer lock-free interleaved stereo float32 ring buffer.
public sealed class LockFreeStereoRingBuffer
{
    private readonly float[] samples;
    private readonly int capacityFrames;
    private readonly int mask;
    private long writeFrames;
    private long readFrames;

    public LockFreeStereoRingBuffer(int minimumCapacityFrames)
    {
        int cap = 256;
        while (cap < minimumCapacityFrames) cap <<= 1;
        capacityFrames = cap;
        mask = cap - 1;
        samples = new float[cap * 2];
    }

    public int CapacityFrames => capacityFrames;

    public int AvailableFrames
    {
        get
        {
            long w = Volatile.Read(ref writeFrames);
            long r = Volatile.Read(ref readFrames);
            return (int)Math.Clamp(w - r, 0, capacityFrames);
        }
    }

    public int FreeFrames => capacityFrames - AvailableFrames;

    public int Write(ReadOnlySpan<float> interleavedStereo)
    {
        int inputFrames = interleavedStereo.Length / 2;
        if (inputFrames <= 0) return 0;

        long w = Volatile.Read(ref writeFrames);
        long r = Volatile.Read(ref readFrames);
        int free = (int)Math.Max(0, capacityFrames - (w - r));
        int toWrite = Math.Min(inputFrames, free);
        if (toWrite <= 0) return 0;

        int startIndex = (int)(w & mask);
        int firstFrames = Math.Min(toWrite, capacityFrames - startIndex);
        interleavedStereo[..(firstFrames * 2)].CopyTo(samples.AsSpan(startIndex * 2, firstFrames * 2));

        int remaining = toWrite - firstFrames;
        if (remaining > 0)
        {
            interleavedStereo.Slice(firstFrames * 2, remaining * 2).CopyTo(samples.AsSpan(0, remaining * 2));
        }

        Volatile.Write(ref writeFrames, w + toWrite);
        return toWrite;
    }

    public int Read(Span<float> interleavedStereo)
    {
        int requestedFrames = interleavedStereo.Length / 2;
        if (requestedFrames <= 0) return 0;

        long w = Volatile.Read(ref writeFrames);
        long r = Volatile.Read(ref readFrames);
        int available = (int)Math.Max(0, w - r);
        int toRead = Math.Min(requestedFrames, available);
        if (toRead <= 0) return 0;

        int startIndex = (int)(r & mask);
        int firstFrames = Math.Min(toRead, capacityFrames - startIndex);
        samples.AsSpan(startIndex * 2, firstFrames * 2).CopyTo(interleavedStereo[..(firstFrames * 2)]);

        int remaining = toRead - firstFrames;
        if (remaining > 0)
        {
            samples.AsSpan(0, remaining * 2).CopyTo(interleavedStereo.Slice(firstFrames * 2, remaining * 2));
        }

        Volatile.Write(ref readFrames, r + toRead);
        return toRead;
    }

    // Must only be called when consumer/producer coordination prevents concurrent read/write.
    public void Clear()
    {
        long w = Volatile.Read(ref writeFrames);
        Volatile.Write(ref readFrames, w);
    }
}
