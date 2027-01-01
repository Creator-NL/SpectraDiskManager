using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Imaging;

/// <summary>Destination for rescued data. Always a regular file - never a device.</summary>
public interface IImageTarget : IDisposable
{
    void WriteAt(long offset, ReadOnlySpan<byte> data);

    void Flush();
}

/// <summary>Raw (dd-style) image file. Data lands at the same byte offset it had on the source.</summary>
public sealed class FileImageTarget : IImageTarget
{
    private readonly FileStream _stream;

    public FileImageTarget(string path, long deviceSize)
    {
        FilePath = DevicePathGuard.EnsureSafeOutputPath(path);
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _stream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess);
        if (_stream.Length < deviceSize)
            _stream.SetLength(deviceSize);
    }

    public string FilePath { get; }

    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        _stream.Position = offset;
        _stream.Write(data);
    }

    public void Flush() => _stream.Flush(flushToDisk: true);

    public void Dispose() => _stream.Dispose();
}

/// <summary>Discards data (used for "scan only" surface tests).</summary>
public sealed class NullImageTarget : IImageTarget
{
    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
    }

    public void Flush()
    {
    }

    public void Dispose()
    {
    }
}
