using System.Globalization;

namespace PhantomDM.Shared;

public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long? bytes)
    {
        if (!bytes.HasValue)
        {
            return "unknown";
        }

        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes.Value} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.00} {Units[unit]}");
    }

    public static string FormatSpeed(double bytesPerSecond) =>
        Format((long)bytesPerSecond) + "/s";
}
