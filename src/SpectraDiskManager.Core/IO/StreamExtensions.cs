namespace SpectraDiskManager.Core.IO;

public static class StreamExtensions
{
    /// <summary>Seeks to <paramref name="offset"/> and fills <paramref name="buffer"/> completely or throws.</summary>
    public static void ReadExactlyAt(this Stream stream, long offset, Span<byte> buffer)
    {
        stream.Position = offset;
        stream.ReadExactly(buffer);
    }

    public static byte[] ReadBytesAt(this Stream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.ReadExactlyAt(offset, buffer);
        return buffer;
    }

    /// <summary>Reads as many bytes as available (up to buffer length) at <paramref name="offset"/>. Never throws on EOF.</summary>
    public static int ReadAtMost(this Stream stream, long offset, Span<byte> buffer)
    {
        if (offset >= stream.Length || buffer.IsEmpty)
            return 0;
        stream.Position = offset;
        return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    }
}
