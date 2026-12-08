namespace DownloadDude.Core.Utilities;

public static class FormatHelper
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long? bytes)
    {
        if (bytes is null or < 0) return "Unknown";
        double value = bytes.Value;
        int unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {SizeUnits[unit]}" : $"{value:0.##} {SizeUnits[unit]}";
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0) return "—";
        double value = bytesPerSec;
        int unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {SizeUnits[unit]}/s";
    }

    public static string FormatEta(double? seconds)
    {
        if (seconds is null or < 0 || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value))
            return "—";
        if (seconds.Value < 1) return "< 1s";

        var ts = TimeSpan.FromSeconds(Math.Min(seconds.Value, 86400 * 99));
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:00}m";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds:00}s";
        return $"{ts.Seconds}s";
    }
}
