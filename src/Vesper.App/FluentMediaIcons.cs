using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace Vesper.App;

/// <summary>
/// Fluent Design rounded-corner filled vector media &amp; transport icons on a 24x24 design grid.
/// </summary>
internal static class FluentMediaIcons
{
    internal const string PlayData =
        "M 6.8,5.8 Q 6.8,3.4 8.9,4.64 L 18.7,10.56 Q 20.8,12 18.7,13.44 L 8.9,19.36 Q 6.8,20.6 6.8,18.2 Z";

    internal const string PauseData =
        "M 6.4,4.2 L 8.6,4.2 Q 10.4,4.2 10.4,6 L 10.4,18 Q 10.4,19.8 8.6,19.8 L 6.4,19.8 Q 4.6,19.8 4.6,18 L 4.6,6 Q 4.6,4.2 6.4,4.2 Z " +
        "M 15.4,4.2 L 17.6,4.2 Q 19.4,4.2 19.4,6 L 19.4,18 Q 19.4,19.8 17.6,19.8 L 15.4,19.8 Q 13.6,19.8 13.6,18 L 13.6,6 Q 13.6,4.2 15.4,4.2 Z";

    internal const string StopData =
        "M 7.4,4.5 L 16.6,4.5 Q 19.5,4.5 19.5,7.4 L 19.5,16.6 Q 19.5,19.5 16.6,19.5 L 7.4,19.5 Q 4.5,19.5 4.5,16.6 L 4.5,7.4 Q 4.5,4.5 7.4,4.5 Z";

    internal const string PreviousData =
        "F1 M 5.4,4.5 A 1.2,1.2 0 0 1 6.6,5.7 L 6.6,18.3 A 1.2,1.2 0 0 1 5.4,19.5 A 1.2,1.2 0 0 1 4.2,18.3 L 4.2,5.7 A 1.2,1.2 0 0 1 5.4,4.5 Z " +
        "M 19.4,6.4 Q 19.4,4.2 17.5,5.3 L 9.4,10.7 Q 7.6,12 9.4,13.3 L 17.5,18.7 Q 19.4,19.8 19.4,17.6 Z";

    internal const string NextData =
        "F1 M 4.6,6.4 Q 4.6,4.2 6.5,5.3 L 14.6,10.7 Q 16.4,12 14.6,13.3 L 6.5,18.7 Q 4.6,19.8 4.6,17.6 Z " +
        "M 18.6,4.5 A 1.2,1.2 0 0 1 19.8,5.7 L 19.8,18.3 A 1.2,1.2 0 0 1 18.6,19.5 A 1.2,1.2 0 0 1 17.4,18.3 L 17.4,5.7 A 1.2,1.2 0 0 1 18.6,4.5 Z";

    internal const string ArrowLeftData =
        "F1 M 10.73,19.78 A 1.05,1.05 0 0 1 9.25,19.78 L 2.97,13.50 A 2.12,2.12 0 0 1 2.97,10.50 L 9.25,4.22 A 1.05,1.05 0 0 1 10.73,5.70 L 5.48,10.95 L 20.0,10.95 A 1.05,1.05 0 0 1 20.0,13.05 L 5.48,13.05 L 10.73,18.30 A 1.05,1.05 0 0 1 10.73,19.78 Z";

    internal const string ArrowRightData =
        "F1 M 13.27,5.70 A 1.05,1.05 0 0 1 14.75,4.22 L 21.03,10.50 A 2.12,2.12 0 0 1 21.03,13.50 L 14.75,19.78 A 1.05,1.05 0 0 1 13.27,18.30 L 18.52,13.05 L 4.0,13.05 A 1.05,1.05 0 0 1 4.0,10.95 L 18.52,10.95 Z";

    internal const string MoreData =
        "F1 M 5.5,10 A 2,2 0 1 1 5.5,14 A 2,2 0 1 1 5.5,10 Z M 12,10 A 2,2 0 1 1 12,14 A 2,2 0 1 1 12,10 Z M 18.5,10 A 2,2 0 1 1 18.5,14 A 2,2 0 1 1 18.5,10 Z";

    internal const string MixerData =
        "F1 M 6,4 A 0.95,0.95 0 0 1 6.95,4.95 L 6.95,19.05 A 0.95,0.95 0 0 1 6,20 A 0.95,0.95 0 0 1 5.05,19.05 L 5.05,4.95 A 0.95,0.95 0 0 1 6,4 Z " +
        "M 6,7.1 A 2.4,2.4 0 1 1 6,11.9 A 2.4,2.4 0 1 1 6,7.1 Z " +
        "M 12,4 A 0.95,0.95 0 0 1 12.95,4.95 L 12.95,19.05 A 0.95,0.95 0 0 1 12,20 A 0.95,0.95 0 0 1 11.05,19.05 L 11.05,4.95 A 0.95,0.95 0 0 1 12,4 Z " +
        "M 12,12.6 A 2.4,2.4 0 1 1 12,17.4 A 2.4,2.4 0 1 1 12,12.6 Z " +
        "M 18,4 A 0.95,0.95 0 0 1 18.95,4.95 L 18.95,19.05 A 0.95,0.95 0 0 1 18,20 A 0.95,0.95 0 0 1 17.05,19.05 L 17.05,4.95 A 0.95,0.95 0 0 1 18,4 Z " +
        "M 18,6.1 A 2.4,2.4 0 1 1 18,10.9 A 2.4,2.4 0 1 1 18,6.1 Z";

    internal const string LyricsData =
        "F0 M 5.5,4.5 L 18.5,4.5 A 3,3 0 0 1 21.5,7.5 L 21.5,16.5 A 3,3 0 0 1 18.5,19.5 L 5.5,19.5 A 3,3 0 0 1 2.5,16.5 L 2.5,7.5 A 3,3 0 0 1 5.5,4.5 Z " +
        "M 5.8,6.4 L 18.2,6.4 A 1.4,1.4 0 0 1 19.6,7.8 L 19.6,16.2 A 1.4,1.4 0 0 1 18.2,17.6 L 5.8,17.6 A 1.4,1.4 0 0 1 4.4,16.2 L 4.4,7.8 A 1.4,1.4 0 0 1 5.8,6.4 Z " +
        "M 7.7,9.2 L 16.3,9.2 A 0.9,0.9 0 0 1 16.3,11.0 L 7.7,11.0 A 0.9,0.9 0 0 1 7.7,9.2 Z " +
        "M 7.7,13.0 L 12.9,13.0 A 0.9,0.9 0 0 1 12.9,14.8 L 7.7,14.8 A 0.9,0.9 0 0 1 7.7,13.0 Z";

    internal const string ReverbData =
        "F1 M 4,9 A 1,1 0 0 1 5,10 L 5,14 A 1,1 0 0 1 4,15 A 1,1 0 0 1 3,14 L 3,10 A 1,1 0 0 1 4,9 Z " +
        "M 8,6 A 1,1 0 0 1 9,7 L 9,17 A 1,1 0 0 1 8,18 A 1,1 0 0 1 7,17 L 7,7 A 1,1 0 0 1 8,6 Z " +
        "M 12,3.5 A 1,1 0 0 1 13,4.5 L 13,19.5 A 1,1 0 0 1 12,20.5 A 1,1 0 0 1 11,19.5 L 11,4.5 A 1,1 0 0 1 12,3.5 Z " +
        "M 16,6 A 1,1 0 0 1 17,7 L 17,17 A 1,1 0 0 1 16,18 A 1,1 0 0 1 15,17 L 15,7 A 1,1 0 0 1 16,6 Z " +
        "M 20,9 A 1,1 0 0 1 21,10 L 21,14 A 1,1 0 0 1 20,15 A 1,1 0 0 1 19,14 L 19,10 A 1,1 0 0 1 20,9 Z";

    internal const string VolumeData =
        "F1 M 11.4,4.9 Q 13.0,3.6 13.0,5.7 L 13.0,18.3 Q 13.0,20.4 11.4,19.1 L 7.1,15.5 L 4.6,15.5 Q 2.6,15.5 2.6,13.5 L 2.6,10.5 Q 2.6,8.5 4.6,8.5 L 7.1,8.5 Z " +
        "M 14.70,10.30 A 0.9,0.9 0 0 1 15.97,9.03 A 4.2,4.2 0 0 1 15.97,14.97 A 0.9,0.9 0 0 1 14.70,13.70 A 2.4,2.4 0 0 0 14.70,10.30 Z " +
        "M 17.10,7.90 A 0.9,0.9 0 0 1 18.37,6.63 A 7.6,7.6 0 0 1 18.37,17.37 A 0.9,0.9 0 0 1 17.10,16.10 A 5.8,5.8 0 0 0 17.10,7.90 Z";

    internal const string MuteData =
        "F1 M 11.4,4.9 Q 13.0,3.6 13.0,5.7 L 13.0,18.3 Q 13.0,20.4 11.4,19.1 L 7.1,15.5 L 4.6,15.5 Q 2.6,15.5 2.6,13.5 L 2.6,10.5 Q 2.6,8.5 4.6,8.5 L 7.1,8.5 Z " +
        "M 15.06,10.14 A 0.9,0.9 0 0 1 16.34,8.86 L 21.34,13.86 A 0.9,0.9 0 0 1 20.06,15.14 Z " +
        "M 20.06,8.86 A 0.9,0.9 0 0 1 21.34,10.14 L 16.34,15.14 A 0.9,0.9 0 0 1 15.06,13.86 Z";

    internal const string ReturnData =
        "F1 M 15.27,5.63 A 1.0,1.0 0 0 1 16.68,4.22 L 21.20,8.74 A 1.78,1.78 0 0 1 21.20,11.26 L 16.68,15.78 A 1.0,1.0 0 0 1 15.27,14.37 L 18.64,11.0 L 8.5,11.0 A 3.5,3.5 0 0 0 8.5,18.0 L 14.5,18.0 A 1.0,1.0 0 0 1 14.5,20.0 L 8.5,20.0 A 5.5,5.5 0 0 1 8.5,9.0 L 18.64,9.0 Z";

    internal const string AccompanimentData =
        "F1 M 9.5,3.5 A 3.2,3.2 0 0 1 12.7,6.7 L 12.7,10.5 A 3.2,3.2 0 0 1 6.3,10.5 L 6.3,6.7 A 3.2,3.2 0 0 1 9.5,3.5 Z " +
        "M 4.4,10.2 A 0.9,0.9 0 0 1 6.2,10.2 A 3.3,3.3 0 0 0 12.8,10.2 A 0.9,0.9 0 0 1 14.6,10.2 A 5.1,5.1 0 0 1 10.4,15.2 L 10.4,18.2 L 12.5,18.2 A 0.9,0.9 0 0 1 12.5,20.0 L 6.5,20.0 A 0.9,0.9 0 0 1 6.5,18.2 L 8.6,18.2 L 8.6,15.2 A 5.1,5.1 0 0 1 4.4,10.2 Z " +
        "M 17.6,5.2 A 0.9,0.9 0 0 1 19.4,5.2 L 19.4,16.5 A 2.6,2.6 0 1 1 17.6,14.0 Z";

    internal const string KeyShiftData =
        "F1 M 7.2,5.0 L 10.4,8.6 A 0.9,0.9 0 0 1 9.1,9.9 L 8.1,8.8 L 8.1,18.8 A 0.9,0.9 0 0 1 6.3,18.8 L 6.3,8.8 L 5.3,9.9 A 0.9,0.9 0 0 1 4.0,8.6 Z " +
        "M 16.8,19.0 L 13.6,15.4 A 0.9,0.9 0 0 1 14.9,14.1 L 15.9,15.2 L 15.9,5.2 A 0.9,0.9 0 0 1 17.7,5.2 L 17.7,15.2 L 18.7,14.1 A 0.9,0.9 0 0 1 20.0,15.4 Z";

    internal static PathIcon Create(string kind, double size, Brush? foreground = null)
    {
        string data = kind switch
        {
            "pause" => PauseData,
            "stop" => StopData,
            "previous" => PreviousData,
            "next" => NextData,
            "arrow-left" => ArrowLeftData,
            "arrow-right" => ArrowRightData,
            "more" => MoreData,
            "mixer" => MixerData,
            "lyrics" => LyricsData,
            "reverb" => ReverbData,
            "volume" => VolumeData,
            "mute" => MuteData,
            "return" => ReturnData,
            "accompaniment" => AccompanimentData,
            "key-shift" => KeyShiftData,
            _ => PlayData
        };
        string sizeStr = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var icon = (PathIcon)XamlReader.Load(
            $"<PathIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='{sizeStr}' Height='{sizeStr}' Data='{data}'/>");
        double scale = size / 24.0;
        icon.Data.Transform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        if (foreground is not null)
            icon.Foreground = foreground;
        return icon;
    }
}
