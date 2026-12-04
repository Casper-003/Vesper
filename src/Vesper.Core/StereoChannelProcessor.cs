namespace Vesper.Core;

public static class StereoChannelProcessor
{
    public static void ProcessInPlace(Span<float> interleavedStereo, StereoChannelMode mode)
    {
        if (mode == StereoChannelMode.Stereo) return;
        int pairs = interleavedStereo.Length / 2;
        if (mode == StereoChannelMode.LeftOnly)
        {
            for (int i = 0; i < pairs; i++)
            {
                int idx = i * 2;
                float sample = interleavedStereo[idx];
                interleavedStereo[idx + 1] = sample;
            }
        }
        else if (mode == StereoChannelMode.RightOnly)
        {
            for (int i = 0; i < pairs; i++)
            {
                int idx = i * 2;
                float sample = interleavedStereo[idx + 1];
                interleavedStereo[idx] = sample;
            }
        }
    }
}
