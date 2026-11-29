using System;
using System.Globalization;

namespace MitigationTimeline;

public static class TimeText
{
    // 83.5 -> "1:23.5", 90 -> "1:30"
    public static string Format(double seconds)
    {
        seconds = Math.Max(0, Math.Round(seconds, 1));
        var minutes = (int)(seconds / 60);
        var rest = seconds - minutes * 60;
        return rest % 1 == 0
            ? $"{minutes}:{(int)rest:00}"
            : $"{minutes}:{rest.ToString("00.0", CultureInfo.InvariantCulture)}";
    }

    // Accepts "83.5", "1:23.5" or "1:23". Rounds to tenths.
    public static bool TryParse(string text, out double seconds)
    {
        seconds = 0;
        text = text.Trim().Replace(',', '.');
        if (text.Length == 0)
            return false;

        var parts = text.Split(':');
        if (parts.Length > 2)
            return false;

        if (!double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) || secs < 0)
            return false;

        var minutes = 0;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], out minutes) || minutes < 0 || secs >= 60)
                return false;
        }

        seconds = Math.Round(minutes * 60 + secs, 1);
        return true;
    }
}
