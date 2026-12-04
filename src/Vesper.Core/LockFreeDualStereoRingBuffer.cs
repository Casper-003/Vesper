namespace Vesper.Core;

/// <summary>
/// Lock-free single-producer single-consumer ring buffer storing 4-float interleaved frames:
/// [origL, origR, instL, instR] per frame so original and separated accompaniment stay locked at 0 ms offset.
/// </summary>
public sealed class LockFreeDualStereoRingBuffer
{
    private readonly float[] buffer;
    private readonly int capacityFrames;
    private int writeIndex;
    private int readIndex;

    public LockFreeDualStereoRingBuffer(int capacityFrames)
    {
        if (capacityFrames < 64) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        this.capacityFrames = capacityFrames;
        buffer = new float[(capacityFrames + 1) * 4];
    }

    public int CapacityFrames => capacityFrames;

    public int AvailableFrames
    {
        get
        {
            int w = Volatile.Read(ref writeIndex);
            int r = Volatile.Read(ref readIndex);
            int diff = w - r;
            return diff >= 0 ? diff : diff + capacityFrames + 1;
        }
    }

    public int FreeFrames => capacityFrames - AvailableFrames;

    public void Clear()
    {
        Volatile.Write(ref readIndex, 0);
        Volatile.Write(ref writeIndex, 0);
    }

    public int Write(ReadOnlySpan<float> interleavedQuad)
    {
        int framesToWrite = interleavedQuad.Length / 4;
        if (framesToWrite <= 0) return 0;

        int r = Volatile.Read(ref readIndex);
        int w = Volatile.Read(ref writeIndex);
        int totalSlots = capacityFrames + 1;
        int avail = w >= r ? w - r : totalSlots - r + w;
        int free = capacityFrames - avail;
        int count = Math.Min(framesToWrite, free);
        if (count <= 0) return 0;

        int firstPart = Math.Min(count, totalSlots - w);
        interleavedQuad[..(firstPart * 4)].CopyTo(buffer.AsSpan(w * 4, firstPart * 4));
        int secondPart = count - firstPart;
        if (secondPart > 0)
            interleavedQuad.Slice(firstPart * 4, secondPart * 4).CopyTo(buffer.AsSpan(0, secondPart * 4));

        int nextW = w + count;
        if (nextW >= totalSlots) nextW -= totalSlots;
        Volatile.Write(ref writeIndex, nextW);
        return count;
    }

    public int Read(Span<float> interleavedQuad)
    {
        int framesToRead = interleavedQuad.Length / 4;
        if (framesToRead <= 0) return 0;

        int w = Volatile.Read(ref writeIndex);
        int r = Volatile.Read(ref readIndex);
        int totalSlots = capacityFrames + 1;
        int avail = w >= r ? w - r : totalSlots - r + w;
        int count = Math.Min(framesToRead, avail);
        if (count <= 0) return 0;

        int firstPart = Math.Min(count, totalSlots - r);
        buffer.AsSpan(r * 4, firstPart * 4).CopyTo(interleavedQuad[..(firstPart * 4)]);
        int secondPart = count - firstPart;
        if (secondPart > 0)
            buffer.AsSpan(0, secondPart * 4).CopyTo(interleavedQuad.Slice(firstPart * 4, secondPart * 4));

        int nextR = r + count;
        if (nextR >= totalSlots) nextR -= totalSlots;
        Volatile.Write(ref readIndex, nextR);
        return count;
    }
}
