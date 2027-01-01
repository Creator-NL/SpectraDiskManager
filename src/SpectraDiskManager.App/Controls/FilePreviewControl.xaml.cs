using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SpectraDiskManager.Core.Formatting;

namespace SpectraDiskManager.App.Controls;

public partial class FilePreviewControl : UserControl
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "gif", "bmp", "ico", "tif", "tiff", "webp",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "log", "md", "xml", "json", "csv", "html", "htm", "css", "js", "ts",
        "cs", "cpp", "c", "h", "py", "ps1", "bat", "ini", "cfg", "yaml", "yml", "sql",
    };

    private byte[]? _lastBytes;
    private string _lastName = string.Empty;
    private long _lastOffset;
    private bool _forceHex;

    public FilePreviewControl()
    {
        InitializeComponent();
        Clear();
    }

    public void Clear(string placeholder = "Select a file to preview (read-only)")
    {
        _lastBytes = null;
        _lastName = string.Empty;
        _lastOffset = 0;
        PreviewMetaText.Text = placeholder;
        PreviewImage.Source = null;
        ImageContainer.Visibility = Visibility.Collapsed;
        PreviewTextBox.Visibility = Visibility.Visible;
        PreviewTextBox.Text = string.Empty;
    }

    public void ShowMessage(string title, string message)
    {
        _lastBytes = null;
        PreviewMetaText.Text = title;
        PreviewImage.Source = null;
        ImageContainer.Visibility = Visibility.Collapsed;
        PreviewTextBox.Visibility = Visibility.Visible;
        PreviewTextBox.Text = message;
    }

    public void ShowBytes(string fileName, string extension, byte[] data, long baseOffset = 0)
    {
        _lastName = fileName;
        _lastBytes = data;
        _lastOffset = baseOffset;
        Render(extension);
    }

    private void Render(string extension)
    {
        if (_lastBytes is null || _lastBytes.Length == 0)
        {
            Clear("Empty file (0 bytes)");
            return;
        }

        string ext = extension.TrimStart('.');
        if (!_forceHex && (ImageExtensions.Contains(ext) || LooksLikeImageMagic(_lastBytes)))
        {
            if (TryBuildBitmap(_lastBytes, out var bmp))
            {
                PreviewImage.Source = bmp;
                ImageContainer.Visibility = Visibility.Visible;
                PreviewTextBox.Visibility = Visibility.Collapsed;
                PreviewMetaText.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_lastName}  •  IMAGE {bmp.PixelWidth}×{bmp.PixelHeight} px  •  {ByteSize.Format(_lastBytes.Length)}");
                return;
            }
        }

        if (!_forceHex && (TextExtensions.Contains(ext) || LooksLikeText(_lastBytes)))
        {
            int sliceLen = Math.Min(_lastBytes.Length, 64 * 1024);
            string decoded = DecodeText(_lastBytes.AsSpan(0, sliceLen), out string encName);
            PreviewImage.Source = null;
            ImageContainer.Visibility = Visibility.Collapsed;
            PreviewTextBox.Visibility = Visibility.Visible;
            PreviewTextBox.Text = decoded;
            PreviewMetaText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{_lastName}  •  {encName} TEXT  •  showing {ByteSize.Format(sliceLen)}");
            return;
        }

        int hexLen = Math.Min(_lastBytes.Length, 4096);
        PreviewImage.Source = null;
        ImageContainer.Visibility = Visibility.Collapsed;
        PreviewTextBox.Visibility = Visibility.Visible;
        PreviewTextBox.Text = HexFormatter.Format(_lastBytes.AsSpan(0, hexLen), _lastOffset);
        PreviewMetaText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{_lastName}  •  HEX ({hexLen:N0} B)");
    }

    private static bool TryBuildBitmap(byte[] bytes, out BitmapImage image)
    {
        image = null!;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            image = bmp;
            return bmp.PixelWidth > 0 && bmp.PixelHeight > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeImageMagic(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12)
            return false;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true; // JPEG
        if (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8)) return true; // GIF
        if (b[0] == 'B' && b[1] == 'M') return true; // BMP
        return false;
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF)))
            return true;

        int sample = Math.Min(b.Length, 1024);
        int printable = 0;
        for (int i = 0; i < sample; i++)
        {
            byte c = b[i];
            if (c == 0)
                return false;
            if (c is >= 0x20 and <= 0x7E or (byte)'\r' or (byte)'\n' or (byte)'\t' or >= 0x80)
                printable++;
        }

        return sample > 0 && (double)printable / sample >= 0.90;
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, out string encodingName)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encodingName = "UTF-8 BOM";
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encodingName = "UTF-16 LE";
            return Encoding.Unicode.GetString(bytes[2..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encodingName = "UTF-16 BE";
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        encodingName = "UTF-8";
        return Encoding.UTF8.GetString(bytes);
    }

    private void OnAutoModeClick(object sender, RoutedEventArgs e)
    {
        _forceHex = false;
        if (_lastBytes is not null)
            Render(Path.GetExtension(_lastName));
    }

    private void OnHexModeClick(object sender, RoutedEventArgs e)
    {
        _forceHex = true;
        if (_lastBytes is not null)
            Render(Path.GetExtension(_lastName));
    }
}
