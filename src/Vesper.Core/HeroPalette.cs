namespace Vesper.Core;

public readonly record struct HeroPaletteColors(uint Top, uint Middle, uint Bottom,
    uint Foreground, uint SecondaryForeground);

public readonly record struct CatalogAmbientColors(uint Top, byte TopAlpha, uint Middle, byte MiddleAlpha,
    uint Bottom, byte BottomAlpha);

/// <summary>Quiet artwork hues over a stable neutral surface, independent of the control accent.</summary>
public static class HeroPalette
{
    public static HeroPaletteColors Create(bool dark, uint? artworkArgb = null)
    {
        var neutral = dark
            ? new HeroPaletteColors(0xFF303034, 0xFF29292C, 0xFF242426, 0xFFF4F4F5, 0xFFC2C2C6)
            : new HeroPaletteColors(0xFFE6E4E0, 0xFFEFEEEB, 0xFFF5F4F2, 0xFF202024, 0xFF535359);
        if (artworkArgb is not { } artwork || artwork >> 24 < 128) return neutral;

        // Add only a small chromatic departure from gray. Keeping the source's
        // brightness out of the surface prevents white art from washing out dark
        // headers, and black art from turning a light theme into a dark block.
        return neutral with
        {
            Top = Tint(neutral.Top, artwork, dark ? .09 : .10),
            Middle = Tint(neutral.Middle, artwork, .045)
        };
    }

    public static CatalogAmbientColors CreateCatalogAmbient(bool dark, CatalogSwatchPair swatches = default)
    {
        uint baseArgb = dark ? 0xFF28282Cu : 0xFFF8F8FAu;
        double primaryHue, secondaryHue, satTop, satMid, topMix, midMix;
        if (swatches.Primary is not { } primary)
        {
            primaryHue = 228d;
            secondaryHue = 256d;
            satTop = dark ? 0.18 : 0.16;
            satMid = dark ? 0.14 : 0.13;
            topMix = dark ? 0.24 : 0.20;
            midMix = dark ? 0.12 : 0.10;
        }
        else
        {
            CoverPalette.ToHsl((byte)(primary >> 16), (byte)(primary >> 8), (byte)primary, out primaryHue, out double primarySat, out _);
            if (swatches.Secondary is { } secondary)
                CoverPalette.ToHsl((byte)(secondary >> 16), (byte)(secondary >> 8), (byte)secondary, out secondaryHue, out _, out _);
            else
                secondaryHue = (primaryHue + 24d) % 360d;
            satTop = Math.Clamp(0.20 + primarySat * 0.22, 0.22, 0.36);
            satMid = satTop * 0.85;
            topMix = dark ? 0.34 : 0.28;
            midMix = dark ? 0.18 : 0.14;
        }

        uint topPigment = CoverPalette.FromHsl(primaryHue, satTop, dark ? 0.44 : 0.62);
        uint midPigment = CoverPalette.FromHsl(secondaryHue, satMid, dark ? 0.40 : 0.66);
        return new(
            Top: LerpRgb(baseArgb, topPigment, topMix),
            TopAlpha: 0xFF,
            Middle: LerpRgb(baseArgb, midPigment, midMix),
            MiddleAlpha: 0x8C,
            Bottom: baseArgb,
            BottomAlpha: 0x00);
    }

    private static uint LerpRgb(uint fromArgb, uint toArgb, double amount)
    {
        static int Channel(byte a, byte b, double t) =>
            Math.Clamp((int)Math.Round(a + (b - a) * t, MidpointRounding.AwayFromZero), 0, 255);
        return 0xFF000000u
            | (uint)Channel((byte)(fromArgb >> 16), (byte)(toArgb >> 16), amount) << 16
            | (uint)Channel((byte)(fromArgb >> 8), (byte)(toArgb >> 8), amount) << 8
            | (uint)Channel((byte)fromArgb, (byte)toArgb, amount);
    }

    private static uint Tint(uint neutral, uint artwork, double amount)
    {
        int red = (byte)(artwork >> 16), green = (byte)(artwork >> 8), blue = (byte)artwork;
        double gray = red * .2126 + green * .7152 + blue * .0722;
        int Channel(int value, int source) => Math.Clamp(
            (int)Math.Round(value + (source - gray) * amount, MidpointRounding.AwayFromZero), 0, 255);
        return 0xFF000000u | (uint)Channel((byte)(neutral >> 16), red) << 16
            | (uint)Channel((byte)(neutral >> 8), green) << 8 | (uint)Channel((byte)neutral, blue);
    }
}
