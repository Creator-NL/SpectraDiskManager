using System.Globalization;
using System.Text;

namespace SpectraDiskManager.Core.Formatting;

public static class ByteSize
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];

    public static string Format(long bytes)
    {
        if (bytes < 0)
            return "-" + Format(-bytes);
        if (bytes < 1024)
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        string format = value >= 100 ? "0.0" : "0.00";
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + Units[unit];
    }

    /// <summary>Marketing (decimal) capacity, e.g. "2.00 TB" for a 2,000,398,934,016-byte disk.</summary>
    public static string FormatDecimal(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return value.ToString(unit == 0 ? "0" : "0.00", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string FormatRate(double bytesPerSecond)
        => bytesPerSecond <= 0 ? "--" : Format((long)bytesPerSecond) + "/s";
}

public static class HexFormatter
{
    /// <summary>
    /// Classic hex dump: <c>offset  16 hex bytes (gap after 8)  |ascii|</c>.
    /// </summary>
    public static string Format(ReadOnlySpan<byte> data, long baseOffset = 0, int bytesPerLine = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytesPerLine, 1);
        var sb = new StringBuilder((data.Length / bytesPerLine + 1) * (bytesPerLine * 4 + 24));
        for (int line = 0; line < data.Length; line += bytesPerLine)
        {
            int count = Math.Min(bytesPerLine, data.Length - line);
            sb.Append((baseOffset + line).ToString("X12", CultureInfo.InvariantCulture)).Append("  ");
            for (int i = 0; i < bytesPerLine; i++)
            {
                if (i == bytesPerLine / 2)
                    sb.Append(' ');
                if (i < count)
                    sb.Append(data[line + i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                else
                    sb.Append("   ");
            }

            sb.Append(" |");
            for (int i = 0; i < count; i++)
            {
                byte b = data[line + i];
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }

            sb.Append('|').Append('\n');
        }

        return sb.ToString();
    }
}
