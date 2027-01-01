using System.Globalization;
using System.Text.RegularExpressions;

namespace SpectraDiskManager.Core.IO;

/// <summary>
/// Path classification used to keep source devices read-only and to stop recovered data from
/// ever being written to a raw device namespace path.
/// </summary>
public static partial class DevicePathGuard
{
    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"^\\\\\.\\PhysicalDrive(?<n>\d{1,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalDriveRegex();

    /// <summary>Builds the canonical <c>\\.\PhysicalDriveN</c> path.</summary>
    public static string PhysicalDrivePath(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, 255);
        return string.Create(CultureInfo.InvariantCulture, $@"\\.\PhysicalDrive{index}");
    }

    public static bool TryParsePhysicalDrive(string? path, out int index)
    {
        index = -1;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var match = PhysicalDriveRegex().Match(path.Trim());
        if (!match.Success)
            return false;
        index = int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        return index <= 255;
    }

    /// <summary>True for anything in the Win32 device namespace or a reserved DOS device name.</summary>
    public static bool LooksLikeDevicePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\.\", StringComparison.Ordinal))
            return true;

        if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            string rest = p[4..];
            bool driveFile = rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\';
            bool unc = rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase);
            return !driveFile && !unc;
        }

        if (p.Contains("GLOBALROOT", StringComparison.OrdinalIgnoreCase))
            return true;

        string leaf = ExtractLeafSegment(p);
        string name = Path.GetFileNameWithoutExtension(leaf);
        return ReservedDosNames.Contains(name);
    }

    /// <summary>Validates and normalises a destination path for recovered data (image, extracted or carved file).</summary>
    public static string EnsureSafeOutputPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (LooksLikeDevicePath(path))
            throw new InvalidOperationException($"Refusing to write to device path '{path}'. SpectraDiskManager only writes to regular files.");
        return Path.GetFullPath(path);
    }

    /// <summary>
    /// Returns a clean file-system-safe leaf name for either a regular file path (Windows or POSIX) or a Win32 device path.
    /// Unlike <see cref="Path.GetFileName(string)"/> (which returns an empty string for <c>\\.\PhysicalDriveN</c> on Windows
    /// and fails to split Windows backslashes on Linux), this returns a clean leaf name on every OS.
    /// </summary>
    public static string SafeDisplayFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "disk";

        if (TryParsePhysicalDrive(path, out int idx))
            return string.Create(CultureInfo.InvariantCulture, $"PhysicalDrive{idx}");

        string trimmed = path.Trim();
        if (LooksLikeDevicePath(trimmed))
        {
            string stripped = trimmed.Replace('/', '\\');
            if (stripped.StartsWith(@"\\.\", StringComparison.Ordinal) || stripped.StartsWith(@"\\?\", StringComparison.Ordinal))
                stripped = stripped[4..];
            stripped = stripped.Trim('\\', ':');
            char[] invalid = Path.GetInvalidFileNameChars();
            var clean = new string(stripped.Select(c => IsInvalidLeafChar(c, invalid) ? '_' : c).ToArray()).Trim('_');
            return clean.Length > 0 ? clean : "device";
        }

        string file = ExtractLeafSegment(trimmed);
        if (string.IsNullOrWhiteSpace(file) || file.EndsWith(':'))
            return "disk";

        return file;
    }

    private static string ExtractLeafSegment(string path)
    {
        string trimmed = path.TrimEnd('\\', '/');
        int sep = trimmed.LastIndexOfAny(['\\', '/']);
        return sep >= 0 ? trimmed[(sep + 1)..] : trimmed;
    }

    private static bool IsInvalidLeafChar(char c, char[] platformInvalid)
        => c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || Array.IndexOf(platformInvalid, c) >= 0;
}
