namespace Vesper.Core;

public interface IDryAudioTap
{
    void WriteDrySample(float sample, long masterSampleIndex);
}

// Lock-free SPSC dry vocal tap reserved for Phase 5/Creation pre-fader recording.
public sealed class LockFreeDryAudioTap : IDryAudioTap
{
    private readonly float[] samples;
    private readonly int capacity;
    private readonly int mask;
    private long writeCount;
    private long readCount;
    private long anchorMasterSampleIndex = -1;

    public LockFreeDryAudioTap(int minimumCapacitySamples = 16384)
    {
        int cap = 1024;
        while (cap < minimumCapacitySamples) cap <<= 1;
        capacity = cap;
        mask = cap - 1;
        samples = new float[cap];
    }

    public long AnchorMasterSampleIndex => Volatile.Read(ref anchorMasterSampleIndex);

    public int AvailableSamples
    {
        get
        {
            long w = Volatile.Read(ref writeCount);
            long r = Volatile.Read(ref readCount);
            return (int)Math.Clamp(w - r, 0, capacity);
        }
    }

    public void WriteDrySample(float sample, long masterSampleIndex)
    {
        if (Volatile.Read(ref anchorMasterSampleIndex) < 0)
            Volatile.Write(ref anchorMasterSampleIndex, masterSampleIndex);

        long w = Volatile.Read(ref writeCount);
        long r = Volatile.Read(ref readCount);
        if (w - r >= capacity)
            Volatile.Write(ref readCount, w - capacity + 1); // Overwrite oldest if consumer stalls.

        samples[(int)(w & mask)] = sample;
        Volatile.Write(ref writeCount, w + 1);
    }

    public int Read(Span<float> destination)
    {
        long w = Volatile.Read(ref writeCount);
        long r = Volatile.Read(ref readCount);
        int available = (int)Math.Max(0, w - r);
        int toRead = Math.Min(destination.Length, available);
        for (int i = 0; i < toRead; i++)
        {
            destination[i] = samples[(int)((r + i) & mask)];
        }
        Volatile.Write(ref readCount, r + toRead);
        return toRead;
    }

    public void Reset()
    {
        Volatile.Write(ref anchorMasterSampleIndex, -1);
        Volatile.Write(ref readCount, Volatile.Read(ref writeCount));
    }
}
