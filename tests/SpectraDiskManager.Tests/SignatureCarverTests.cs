using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SpectraDiskManager.Core.Carving;

namespace SpectraDiskManager.Tests;

public sealed class SignatureCarverTests
{
    [Fact]
    public void SignatureCarver_CarvesAndExtractsMultipleFormatsWithExactLengths()
    {
        const int sector = 512;
        var image = new byte[256 * sector];
        new Random(7).NextBytes(image);
        // Zero first byte of each sector so random noise cannot accidentally match a valid format.
        for (int s = 0; s < 256; s++)
            image[s * sector] = 0x00;

        byte[] jpeg = BuildMinimalJpeg();
        byte[] png = BuildMinimalPng();
        byte[] pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj << /Type /Catalog >> endobj\n%%EOF\n");
        byte[] docx = BuildMinimalDocxZip();
        byte[] wav = BuildMinimalWav();
        byte[] mp4 = BuildMinimalMp4();
        byte[] sqlite = BuildMinimalSqlite();

        // Plant each file at a known sector offset.
        var planted = new (int Sector, string ExpectedExt, byte[] Payload)[]
        {
            (4, "jpg", jpeg),
            (16, "png", png),
            (32, "pdf", pdf),
            (48, "docx", docx),
            (80, "wav", wav),
            (100, "mp4", mp4),
            (120, "sqlite", sqlite),
        };

        foreach (var (sec, _, data) in planted)
            data.CopyTo(image, sec * sector);

        // Also plant a false-positive JPEG header with no EOI marker at sector 200.
        image[200 * sector + 0] = 0xFF;
        image[200 * sector + 1] = 0xD8;
        image[200 * sector + 2] = 0xFF;
        image[200 * sector + 3] = 0xE0;

        using var ms = new MemoryStream(image, writable: false);
        var options = new CarveOptions
        {
            Signatures = SignatureCatalog.CreateAll(),
            SectorAligned = true,
            Alignment = sector,
            SkipCarvedData = true,
        };

        var found = SignatureCarver.Scan(ms, options, null, null, CancellationToken.None);
        Assert.Equal(planted.Length, found.Count);

        for (int i = 0; i < planted.Length; i++)
        {
            var expected = planted[i];
            var hit = found[i];
            Assert.Equal(expected.Sector * sector, hit.Offset);
            Assert.Equal(expected.ExpectedExt, hit.Extension);
            Assert.Equal(expected.Payload.Length, hit.Length);

            using var outMs = new MemoryStream();
            SignatureCarver.Extract(ms, hit, outMs, CancellationToken.None);
            Assert.Equal(expected.Payload, outMs.ToArray());
        }
    }

    private static byte[] BuildMinimalJpeg()
    {
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xE0, 0x00, 0x04, 0x01, 0x02]); // APP0
        ms.Write([0xFF, 0xC0, 0x00, 0x0B, 8, 0, 1, 0, 1, 1, 1, 0x11, 0]); // SOF0
        ms.Write([0xFF, 0xDA, 0x00, 0x06, 1, 1, 0, 0]); // SOS
        // Entropy data containing stuffed 0xFF 0x00 + padding to exceed MinSize (256)
        var entropy = new byte[260];
        Array.Fill(entropy, (byte)0x42);
        entropy[50] = 0xFF;
        entropy[51] = 0x00;
        ms.Write(entropy);
        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    private static byte[] BuildMinimalPng()
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR", new byte[13]);
        WritePngChunk(ms, "IDAT", [1, 2, 3, 4, 5, 6, 7, 8]);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.Write(data);
        s.Write([0, 0, 0, 0]); // dummy CRC (carver checks structure & IEND)
    }

    private static byte[] BuildMinimalDocxZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("<w:document><w:body><w:p>Biohazard Corp</w:p></w:body></w:document>");
        }

        return ms.ToArray();
    }

    private static byte[] BuildMinimalWav()
    {
        var wav = new byte[64];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)(wav.Length - 8));
        "WAVE"u8.CopyTo(wav.AsSpan(8));
        return wav;
    }

    private static byte[] BuildMinimalMp4()
    {
        using var ms = new MemoryStream();
        WriteMp4Box(ms, "ftyp", "isom\0\0\x02\0isom"u8);
        WriteMp4Box(ms, "moov", new byte[24]);
        WriteMp4Box(ms, "mdat", new byte[40]);
        return ms.ToArray();
    }

    private static void WriteMp4Box(Stream s, string type, ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)(8 + payload.Length));
        s.Write(len);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.Write(payload);
    }

    private static byte[] BuildMinimalSqlite()
    {
        var db = new byte[4096 * 2]; // 2 pages of 4096 bytes
        "SQLite format 3\0"u8.CopyTo(db);
        BinaryPrimitives.WriteUInt16BigEndian(db.AsSpan(16), 4096);
        BinaryPrimitives.WriteUInt32BigEndian(db.AsSpan(28), 2);
        return db;
    }
}
