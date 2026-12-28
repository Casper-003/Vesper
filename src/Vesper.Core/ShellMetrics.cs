namespace Vesper.Core;

public static class ShellMetrics
{
    public static double Seam(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) return 4;
        // Start on a physical pixel boundary. Keep the two-DIP minimum at high DPI.
        return Math.Clamp(Math.Round(4.0) / scale, 2.0, 4.0);
    }
}
