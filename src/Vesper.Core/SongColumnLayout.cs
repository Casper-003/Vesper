namespace Vesper.Core;

public enum SongTableKind { Catalog, Artist, Album }
public sealed record SongColumnPreferences(bool ShowComposer = true, bool ShowYear = false, double[]? Weights = null)
{
    public SongColumnPreferences ResetWidths() => this with { Weights = null };
}

// Flexible columns are always indexed by identity, even when an intermediate column is hidden.
public sealed class SongColumnLayout
{
    public const int Title = 0, Artist = 1, Album = 2, Composer = 3, Year = 4, Duration = 5;
    private static readonly double[] DefaultWeights = [35, 19, 19, 18, 8, 9];
    private static readonly double[] Minimum = [150, 76, 90, 86, 54, 64];
    private readonly SongColumnPreferences preferences;
    private readonly double[] weights;
    public double[] Widths { get; } = new double[6];
    public int[] Visible { get; }
    public SongColumnLayout(SongColumnPreferences preferences, SongTableKind kind, double available)
    {
        this.preferences = preferences;
        weights = preferences.Weights is { Length: 6 } saved && saved.All(w => w is > 0 and < 10000)
            ? saved : DefaultWeights;
        available = Math.Max(1, available);
        var columns = new List<int> { Title };
        if (kind != SongTableKind.Artist) columns.Add(Artist);
        if (kind != SongTableKind.Album) columns.Add(Album);
        if (preferences.ShowComposer) columns.Add(Composer);
        if (preferences.ShowYear) columns.Add(Year);
        columns.Add(Duration);
        foreach (int optional in new[] { Year, Composer, Album })
        {
            // Reserve room for a legible title and inline badges before adding optional columns.
            if (available >= columns.Sum(i => Minimum[i]) + 120) break;
            columns.Remove(optional);
        }
        Visible = columns.ToArray();
        // Pin undersized columns, then redistribute the remaining pixels proportionally.
        double totalMinimum = columns.Sum(i => Minimum[i]);
        if (available <= totalMinimum)
        {
            foreach (int i in columns) Widths[i] = available * Minimum[i] / totalMinimum;
            return;
        }
        while (columns.Count > 0)
        {
            double unit = available / columns.Sum(i => weights[i]);
            int pin = columns.FindIndex(i => weights[i] * unit < Minimum[i]);
            if (pin < 0)
            {
                foreach (int i in columns) Widths[i] = weights[i] * unit;
                break;
            }
            int index = columns[pin];
            Widths[index] = Minimum[index];
            available -= Minimum[index];
            columns.RemoveAt(pin);
        }
    }

    public SongColumnPreferences Drag(int left, double delta)
    {
        int position = Array.IndexOf(Visible, left);
        if (position < 0 || position + 1 >= Visible.Length || !double.IsFinite(delta)) return preferences;
        int right = Visible[position + 1];
        double low = Minimum[left] - Widths[left], high = Widths[right] - Minimum[right];
        if (low >= high) return preferences;
        delta = Math.Clamp(delta, low, high);
        if (Math.Abs(delta) < .001) return preferences;
        var adjusted = weights.ToArray();
        double scale = Visible.Sum(i => weights[i]) / Widths.Sum();
        foreach (int i in Visible) adjusted[i] = Widths[i] * scale;
        adjusted[left] += delta * scale;
        adjusted[right] -= delta * scale;
        return preferences with { Weights = adjusted };
    }
}
