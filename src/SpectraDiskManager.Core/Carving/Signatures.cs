using System.Buffers.Binary;
using System.Text;

namespace SpectraDiskManager.Core.Carving;

public static class SignatureCatalog
{
    /// <summary>Fresh instances (MaxSize is user adjustable per scan).</summary>
    public static IReadOnlyList<FileSignature> CreateAll() =>
    [
        new JpegSignature(),
        new PngSignature(),
        new GifSignature(),
        new BmpSignature(),
        new RiffSignature("webp", "WebP image", "WEBP", "webp", "Image"),
        new PdfSignature(),
        new ZipSignature(),
        new Ole2Signature(),
        new SevenZipSignature(),
        new RiffSignature("wav", "WAV audio", "WAVE", "wav", "Audio"),
        new RiffSignature("avi", "AVI video", "AVI ", "avi", "Video"),
        new IsoBmffSignature(),
        new SqliteSignature(),
        new PeSignature(),
    ];
}

internal static class Be
{
    public static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32BigEndian(b);

    public static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16BigEndian(b);
}

public sealed class JpegSignature : FileSignature
{
    public override string Id => "jpg";

    public override string Name => "JPEG image";

    public override string Extension => "jpg";

    public override string Category => "Image";

    public override byte? FirstByte => 0xFF;

    public override long MinSize => 256;

    public override bool IsMatch(ReadOnlySpan<byte> w)
        => w.Length >= 4 && w[0] == 0xFF && w[1] == 0xD8 && w[2] == 0xFF && w[3] is 0xE0 or 0xE1 or 0xE2 or 0xE8 or 0xDB or 0xEE or 0xC0 or 0xC4 or 0xFE;

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        long pos = start + 2;
        Span<byte> h = stackalloc byte[4];
        bool sawFrame = false;
        while (pos + 2 <= limit)
        {
            if (reader.Read(pos, h) < 2 || h[0] != 0xFF)
                return null;
            byte m = h[1];
            if (m == 0xFF)
            {
                pos++;
                continue;
            }

            if (m == 0xD9)
                return sawFrame ? new CarveSize(pos + 2 - start, false) : null;
            if (m is 0x00 or 0xD8)
                return null;
            if (m == 0x01 || m is >= 0xD0 and <= 0xD7)
            {
                pos += 2;
                continue;
            }

            int segLen = (h[2] << 8) | h[3];
            if (segLen < 2)
                return null;
            if (m is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                sawFrame = true;
            pos += 2 + segLen;
            if (m == 0xDA)
            {
                pos = ScanEntropy(reader, pos, limit);
                if (pos < 0)
                    return null;
            }
        }

        return null;
    }

    private static long ScanEntropy(CarveReader reader, long pos, long limit)
    {
        var buf = new byte[64 * 1024];
        while (pos < limit)
        {
            int n = reader.Read(pos, buf.AsSpan(0, (int)Math.Min(buf.Length, limit - pos)));
            if (n < 2)
                return -1;
            var span = buf.AsSpan(0, n);
            int i = 0;
            while (i < n - 1)
            {
                int idx = span[i..(n - 1)].IndexOf((byte)0xFF);
                if (idx < 0)
                    break;
                i += idx;
                byte next = span[i + 1];
                if (next != 0x00 && next != 0xFF && next is not (>= 0xD0 and <= 0xD7))
                    return pos + i;
                i++;
            }

            pos += n - 1;
        }

        return -1;
    }
}

public sealed class PngSignature : FileSignature
{
    private static ReadOnlySpan<byte> Magic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public override string Id => "png";

    public override string Name => "PNG image";

    public override string Extension => "png";

    public override string Category => "Image";

    public override byte? FirstByte => 0x89;

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 16 && w[..8].SequenceEqual(Magic) && w.Slice(12, 4).SequenceEqual("IHDR"u8);

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        long pos = start + 8;
        Span<byte> h = stackalloc byte[8];
        while (pos + 12 <= limit)
        {
            if (!reader.TryReadExact(pos, h))
                return null;
            uint len = Be.U32(h);
            var type = h[4..];
            foreach (byte c in type)
            {
                if (!char.IsAsciiLetter((char)c))
                    return null;
            }

            if (len > 0x7FFFFFFF)
                return null;
            pos += 12L + len;
            if (type.SequenceEqual("IEND"u8))
                return new CarveSize(pos - start, false);
        }

        return null;
    }
}

public sealed class GifSignature : FileSignature
{
    public override string Id => "gif";

    public override string Name => "GIF image";

    public override string Extension => "gif";

    public override string Category => "Image";

    public override byte? FirstByte => (byte)'G';

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 6 && (w[..6].SequenceEqual("GIF87a"u8) || w[..6].SequenceEqual("GIF89a"u8));

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        Span<byte> header = stackalloc byte[13];
        if (!reader.TryReadExact(start, header))
            return null;
        long pos = start + 13;
        if ((header[10] & 0x80) != 0)
            pos += 3L * (1 << ((header[10] & 7) + 1));

        Span<byte> desc = stackalloc byte[10];
        while (pos < limit)
        {
            int b = reader.ReadByte(pos);
            switch (b)
            {
                case 0x3B:
                    return new CarveSize(pos + 1 - start, false);
                case 0x21:
                    pos = SkipSubBlocks(reader, pos + 2, limit);
                    break;
                case 0x2C:
                    if (!reader.TryReadExact(pos, desc))
                        return null;
                    pos += 10;
                    if ((desc[9] & 0x80) != 0)
                        pos += 3L * (1 << ((desc[9] & 7) + 1));
                    pos = SkipSubBlocks(reader, pos + 1, limit);
                    break;
                default:
                    return null;
            }

            if (pos < 0)
                return null;
        }

        return null;
    }

    private static long SkipSubBlocks(CarveReader reader, long pos, long limit)
    {
        while (pos < limit)
        {
            int size = reader.ReadByte(pos);
            if (size < 0)
                return -1;
            if (size == 0)
                return pos + 1;
            pos += 1 + size;
        }

        return -1;
    }
}

public sealed class BmpSignature : FileSignature
{
    public override string Id => "bmp";

    public override string Name => "Bitmap image";

    public override string Extension => "bmp";

    public override string Category => "Image";

    public override byte? FirstByte => (byte)'B';

    public override bool IsMatch(ReadOnlySpan<byte> w)
    {
        if (w.Length < 18 || w[0] != 'B' || w[1] != 'M')
            return false;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(w[2..]);
        uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(w[6..]);
        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(w[10..]);
        uint dib = BinaryPrimitives.ReadUInt32LittleEndian(w[14..]);
        return reserved == 0 && size > 64 && dataOffset >= 26 && dataOffset < size && dib is 12 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        Span<byte> h = stackalloc byte[6];
        if (!reader.TryReadExact(start, h))
            return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(h[2..]);
        return size <= MaxSize ? new CarveSize(size, false) : null;
    }
}

public sealed class RiffSignature(string id, string name, string form, string extension, string category) : FileSignature
{
    private readonly byte[] _form = Encoding.ASCII.GetBytes(form);

    public override string Id => id;

    public override string Name => name;

    public override string Extension => extension;

    public override string Category => category;

    public override byte? FirstByte => (byte)'R';

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 12 && w[..4].SequenceEqual("RIFF"u8) && w.Slice(8, 4).SequenceEqual(_form);

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        Span<byte> h = stackalloc byte[8];
        if (!reader.TryReadExact(start, h))
            return null;
        long size = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]) + 8L;
        return size >= 12 && size <= MaxSize ? new CarveSize(size, false) : null;
    }
}

public sealed class PdfSignature : FileSignature
{
    public override string Id => "pdf";

    public override string Name => "PDF document";

    public override string Extension => "pdf";

    public override string Category => "Document";

    public override byte? FirstByte => (byte)'%';

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 8 && w[..5].SequenceEqual("%PDF-"u8) && w[5] is (byte)'1' or (byte)'2' && w[6] == '.';

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        long first = reader.IndexOf("%%EOF"u8, start + 8, limit);
        if (first < 0)
            return null;

        // Incrementally updated PDFs contain several %%EOF markers: keep the last one within reach.
        long end = first + 5;
        while (true)
        {
            long next = reader.IndexOf("%%EOF"u8, end, Math.Min(limit, end + (1024 * 1024)));
            if (next < 0)
                break;
            long header = reader.IndexOf("%PDF-"u8, end, next);
            if (header >= 0)
                break;
            end = next + 5;
        }

        for (int i = 0; i < 2; i++)
        {
            int b = reader.ReadByte(end);
            if (b is '\r' or '\n')
                end++;
        }

        return new CarveSize(end - start, false);
    }
}

public sealed class ZipSignature : FileSignature
{
    public override string Id => "zip";

    public override string Name => "ZIP / Office Open XML";

    public override string Extension => "zip";

    public override string Category => "Archive";

    public override byte? FirstByte => (byte)'P';

    public override int HeaderLength => 30;

    public override bool IsMatch(ReadOnlySpan<byte> w)
    {
        if (w.Length < 30 || !w[..4].SequenceEqual("PK\x03\x04"u8))
            return false;
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(w[4..]);
        ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(w[26..]);
        return (version & 0xFF) <= 63 && nameLength is > 0 and <= 1024;
    }

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        long from = start + 30;
        Span<byte> eocd = stackalloc byte[22];
        for (int attempt = 0; attempt < 64; attempt++)
        {
            long pos = reader.IndexOf("PK\x05\x06"u8, from, limit);
            if (pos < 0)
                return null;
            if (!reader.TryReadExact(pos, eocd))
                return null;
            uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd[12..]);
            uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd[16..]);
            ushort comment = BinaryPrimitives.ReadUInt16LittleEndian(eocd[20..]);
            bool zip64 = cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF;
            if (zip64 || start + cdOffset + cdSize == pos)
                return new CarveSize(pos + 22 + comment - start, false, GuessExtension(reader, start));
            from = pos + 4;
        }

        return null;
    }

    private static string GuessExtension(CarveReader reader, long start)
    {
        var head = new byte[8192];
        int n = reader.Read(start, head);
        var span = head.AsSpan(0, n);
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[26..]);
        string first = Encoding.ASCII.GetString(span.Slice(30, Math.Min(nameLength, Math.Max(0, n - 30))));

        if (first == "mimetype")
        {
            string text = Encoding.ASCII.GetString(span);
            if (text.Contains("opendocument.text", StringComparison.Ordinal)) return "odt";
            if (text.Contains("opendocument.spreadsheet", StringComparison.Ordinal)) return "ods";
            if (text.Contains("opendocument.presentation", StringComparison.Ordinal)) return "odp";
            if (text.Contains("epub+zip", StringComparison.Ordinal)) return "epub";
        }

        if (first.StartsWith("META-INF/", StringComparison.Ordinal)) return "jar";
        if (first == "AndroidManifest.xml") return "apk";
        if (span.IndexOf("word/"u8) >= 0) return "docx";
        if (span.IndexOf("xl/"u8) >= 0) return "xlsx";
        if (span.IndexOf("ppt/"u8) >= 0) return "pptx";
        return "zip";
    }
}

public sealed class Ole2Signature : FileSignature
{
    private static ReadOnlySpan<byte> Magic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public override string Id => "ole";

    public override string Name => "MS Office 97-2003 (OLE2)";

    public override string Extension => "ole";

    public override string Category => "Document";

    public override byte? FirstByte => 0xD0;

    public override long MinSize => 1536;

    public override bool IsMatch(ReadOnlySpan<byte> w)
        => w.Length >= 32 && w[..8].SequenceEqual(Magic) && BinaryPrimitives.ReadUInt16LittleEndian(w[30..]) is 9 or 12;

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        var header = new byte[512];
        if (!reader.TryReadExact(start, header))
            return null;
        int sectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
        uint fatSectors = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44));
        uint dirStart = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(48));
        if (fatSectors == 0 || fatSectors > 1_000_000)
            return null;

        long maxSector = -1;
        var fat = new byte[sectorSize];
        int entriesPerSector = sectorSize / 4;
        int usable = (int)Math.Min(fatSectors, 109u);
        for (int i = 0; i < usable; i++)
        {
            uint fatSector = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(76 + (i * 4)));
            if (fatSector >= 0xFFFFFFFA)
                continue;
            maxSector = Math.Max(maxSector, fatSector);
            if (!reader.TryReadExact(start + ((fatSector + 1L) * sectorSize), fat))
                return null;
            for (int e = entriesPerSector - 1; e >= 0; e--)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(e * 4)) != 0xFFFFFFFF)
                {
                    maxSector = Math.Max(maxSector, ((long)i * entriesPerSector) + e);
                    break;
                }
            }
        }

        if (maxSector < 0)
            return null;
        long size = (maxSector + 2) * sectorSize;
        if (size > MaxSize)
            return null;
        return new CarveSize(size, fatSectors > 109, GuessExtension(reader, start, dirStart, sectorSize));
    }

    private static string GuessExtension(CarveReader reader, long start, uint dirStart, int sectorSize)
    {
        if (dirStart >= 0xFFFFFFFA)
            return "ole";
        var dir = new byte[sectorSize];
        if (!reader.TryReadExact(start + ((dirStart + 1L) * sectorSize), dir))
            return "ole";
        string names = Encoding.Unicode.GetString(dir);
        if (names.Contains("WordDocument", StringComparison.Ordinal)) return "doc";
        if (names.Contains("Workbook", StringComparison.Ordinal) || names.Contains("Book", StringComparison.Ordinal)) return "xls";
        if (names.Contains("PowerPoint Document", StringComparison.Ordinal)) return "ppt";
        if (names.Contains("__substg1.0_", StringComparison.Ordinal) || names.Contains("__properties_version1.0", StringComparison.Ordinal)) return "msg";
        return "ole";
    }
}

public sealed class SevenZipSignature : FileSignature
{
    private static ReadOnlySpan<byte> Magic => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    public override string Id => "7z";

    public override string Name => "7-Zip archive";

    public override string Extension => "7z";

    public override string Category => "Archive";

    public override byte? FirstByte => 0x37;

    public override int HeaderLength => 32;

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 32 && w[..6].SequenceEqual(Magic) && w[6] == 0;

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        Span<byte> h = stackalloc byte[32];
        if (!reader.TryReadExact(start, h))
            return null;
        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(h[12..]);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(h[20..]);
        if (offset > (ulong)MaxSize || size > (ulong)MaxSize)
            return null;
        long total = 32 + (long)offset + (long)size;
        return total > 32 && total <= MaxSize ? new CarveSize(total, false) : null;
    }
}

/// <summary>MP4 / MOV / M4A / HEIC / 3GP (ISO base media file format), detected by the 'ftyp' box.</summary>
public sealed class IsoBmffSignature : FileSignature
{
    private static readonly HashSet<string> TopLevelBoxes =
        ["ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "pdin", "moof", "mfra", "styp", "sidx", "pnot", "junk", "prfl", "emsg", "iinf"];

    public override string Id => "mp4";

    public override string Name => "MP4 / MOV / HEIC";

    public override string Extension => "mp4";

    public override string Category => "Video";

    public override byte? FirstByte => null;

    public override bool IsMatch(ReadOnlySpan<byte> w)
    {
        if (w.Length < 12 || !w.Slice(4, 4).SequenceEqual("ftyp"u8))
            return false;
        uint size = Be.U32(w);
        return size is >= 16 and <= 256;
    }

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        long limit = Math.Min(reader.Length, start + MaxSize);
        Span<byte> h = stackalloc byte[16];
        if (!reader.TryReadExact(start, h))
            return null;
        string brand = Encoding.ASCII.GetString(h.Slice(8, 4));

        long pos = start;
        bool media = false;
        while (pos + 8 <= limit)
        {
            if (!reader.TryReadExact(pos, h[..8]))
                break;
            long size = Be.U32(h);
            string type = Encoding.ASCII.GetString(h.Slice(4, 4));
            if (!TopLevelBoxes.Contains(type))
                break;
            if (size == 1)
            {
                if (!reader.TryReadExact(pos + 8, h.Slice(8, 8)))
                    break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(h[8..]);
            }
            else if (size == 0)
            {
                break;
            }

            if (size < 8 || pos + size > limit)
                break;
            media |= type is "moov" or "mdat" or "meta" or "moof";
            pos += size;
        }

        if (!media || pos <= start)
            return null;

        string ext = brand switch
        {
            "qt  " => "mov",
            "heic" or "heix" or "mif1" or "msf1" or "heim" or "hevc" => "heic",
            "avif" => "avif",
            "M4A " or "M4B " => "m4a",
            "crx " => "cr3",
            _ when brand.StartsWith("3g", StringComparison.Ordinal) => "3gp",
            _ => "mp4",
        };
        return new CarveSize(pos - start, false, ext);
    }
}

public sealed class SqliteSignature : FileSignature
{
    public override string Id => "sqlite";

    public override string Name => "SQLite database";

    public override string Extension => "sqlite";

    public override string Category => "Database";

    public override byte? FirstByte => (byte)'S';

    public override int HeaderLength => 32;

    public override bool IsMatch(ReadOnlySpan<byte> w) => w.Length >= 32 && w[..16].SequenceEqual("SQLite format 3\0"u8);

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        Span<byte> h = stackalloc byte[32];
        if (!reader.TryReadExact(start, h))
            return null;
        int pageSize = Be.U16(h[16..]);
        if (pageSize == 1)
            pageSize = 65536;
        uint pages = Be.U32(h[28..]);
        if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0 || pages == 0)
            return null;
        long size = (long)pageSize * pages;
        return size <= MaxSize ? new CarveSize(size, false) : null;
    }
}

public sealed class PeSignature : FileSignature
{
    public override string Id => "exe";

    public override string Name => "Windows executable (PE)";

    public override string Extension => "exe";

    public override string Category => "Executable";

    public override byte? FirstByte => (byte)'M';

    public override int HeaderLength => 64;

    public override long MinSize => 1024;

    public override bool IsMatch(ReadOnlySpan<byte> w)
    {
        if (w.Length < 64 || w[0] != 'M' || w[1] != 'Z')
            return false;
        uint lfanew = BinaryPrimitives.ReadUInt32LittleEndian(w[60..]);
        return lfanew is >= 64 and < 4000 && lfanew + 4 <= w.Length && w.Slice((int)lfanew, 4).SequenceEqual("PE\0\0"u8);
    }

    public override CarveSize? DetermineSize(CarveReader reader, long start)
    {
        var head = new byte[8192];
        int n = reader.Read(start, head);
        var span = head.AsSpan(0, n);
        int pe = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[60..]);
        if (pe + 24 > n)
            return null;
        int sections = BinaryPrimitives.ReadUInt16LittleEndian(span[(pe + 6)..]);
        int optSize = BinaryPrimitives.ReadUInt16LittleEndian(span[(pe + 20)..]);
        ushort characteristics = BinaryPrimitives.ReadUInt16LittleEndian(span[(pe + 22)..]);
        int table = pe + 24 + optSize;
        if (sections is 0 or > 96 || table + (sections * 40) > n)
            return null;

        long end = 0;
        for (int i = 0; i < sections; i++)
        {
            var s = span.Slice(table + (i * 40), 40);
            long rawSize = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
            long rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
            end = Math.Max(end, rawPtr + rawSize);
        }

        if (end <= table || end > MaxSize)
            return null;
        return new CarveSize(end, false, (characteristics & 0x2000) != 0 ? "dll" : "exe");
    }
}
