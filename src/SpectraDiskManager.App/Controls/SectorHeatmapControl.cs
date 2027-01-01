using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.Imaging;

namespace SpectraDiskManager.App.Controls;

/// <summary>
/// High-performance live sector heatmap rendered via <see cref="WriteableBitmap"/>.
/// Supports hovering any cell for byte/LBA breakdown and clicking a cell to inspect that LBA.
/// </summary>
public sealed class SectorHeatmapControl : FrameworkElement
{
    private const int CellPitch = 9;
    private const int CellInner = 7;

    // BGR32 packed colors (0x00RRGGBB) matching Biohazard Corp dark cyberpunk theme.
    private const uint BgPixel = 0x00070A12;
    private const uint GridPixel = 0x000F1526;
    private const uint NonTriedPixel = 0x00161F36;
    private const uint FinishedPixel = 0x0000E5FF;   // Neon cyan
    private const uint NonTrimmedPixel = 0x00FFB020; // Amber
    private const uint NonScrapedPixel = 0x00B44CFF; // Cyber purple
    private const uint BadPixel = 0x00FF3860;        // Crimson red
    private const uint CursorPixel = 0x00FF2BD6;     // Hot magenta head cursor
    private const uint CursorCore = 0x00FFFFFF;

    private RescueMap? _map;
    private int _sectorSize = 512;
    private long _lastRenderedVersion = -1;
    private long _lastRenderedHead = -1;
    private HeatmapCell[] _cells = [];
    private int _cols = 64;
    private int _rows = 24;
    private WriteableBitmap? _bitmap;
    private uint[] _pixels = [];
    private readonly ToolTip _hoverTip = new();

    public SectorHeatmapControl()
    {
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
        ToolTip = _hoverTip;
        ToolTipService.SetInitialShowDelay(this, 100);
        ToolTipService.SetBetweenShowDelay(this, 50);
    }

    /// <summary>Fired when the user clicks a heatmap cell, passing the cell's starting byte offset.</summary>
    public event Action<long>? CellClicked;

    public void Attach(RescueMap? map, int sectorSize = 512)
    {
        _map = map;
        _sectorSize = Math.Max(512, sectorSize);
        _lastRenderedVersion = -1;
        _lastRenderedHead = -1;
        Refresh(force: true);
    }

    public void Refresh(bool force = false)
    {
        int w = Math.Max(64, (int)Math.Floor(ActualWidth));
        int h = Math.Max(64, (int)Math.Floor(ActualHeight));
        int cols = Math.Max(16, (w - 2) / CellPitch);
        int rows = Math.Max(6, (h - 2) / CellPitch);
        int totalCells = cols * rows;

        bool sizeChanged = cols != _cols || rows != _rows || _bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h;
        long ver = _map?.Version ?? -2;
        long head = _map?.CurrentPosition ?? -1;

        if (!force && !sizeChanged && ver == _lastRenderedVersion && head == _lastRenderedHead)
            return;

        _cols = cols;
        _rows = rows;
        _lastRenderedVersion = ver;
        _lastRenderedHead = head;

        if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            _pixels = new uint[w * h];
        }

        Array.Fill(_pixels, BgPixel);

        if (_map is null)
        {
            _cells = [];
            DrawEmptyMatrix(w, h, cols, rows);
        }
        else
        {
            _cells = _map.Summarize(totalCells);
            int headCell = _map.DeviceSize > 0
                ? (int)Math.Clamp((long)((Int128)_map.CurrentPosition * totalCells / _map.DeviceSize), 0, totalCells - 1)
                : -1;
            bool showHead = _map.CurrentPhase != RescuePhase.Finished && _map.CurrentPosition < _map.DeviceSize;

            for (int i = 0; i < _cells.Length; i++)
            {
                int r = i / cols;
                int c = i % cols;
                int x0 = 1 + (c * CellPitch);
                int y0 = 1 + (r * CellPitch);
                uint color = CellColor(_cells[i]);
                FillRect(w, h, x0, y0, CellInner, CellInner, color);

                if (showHead && i == headCell)
                {
                    DrawBorder(w, h, x0 - 1, y0 - 1, CellInner + 2, CellInner + 2, CursorPixel);
                    FillRect(w, h, x0 + 2, y0 + 2, 3, 3, CursorCore);
                }
            }
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), _pixels, w * 4, 0);
        InvalidateVisual();
    }

    private void DrawEmptyMatrix(int w, int h, int cols, int rows)
    {
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
                FillRect(w, h, 1 + (c * CellPitch), 1 + (r * CellPitch), CellInner, CellInner, GridPixel);
        }
    }

    private static uint CellColor(HeatmapCell cell)
    {
        if (cell.Bad > 0)
            return BadPixel;
        if (cell.NonScraped > 0)
            return NonScrapedPixel;
        if (cell.NonTrimmed > 0)
            return NonTrimmedPixel;
        if (cell.Finished <= 0)
            return NonTriedPixel;
        if (cell.NonTried <= 0)
            return FinishedPixel;

        // Smooth blend between NonTried and Neon Cyan for partially copied cells.
        double t = Math.Clamp(cell.FinishedFraction, 0.15, 1.0);
        return Blend(NonTriedPixel, FinishedPixel, t);
    }

    private static uint Blend(uint a, uint b, double t)
    {
        byte ar = (byte)((a >> 16) & 0xFF), ag = (byte)((a >> 8) & 0xFF), ab = (byte)(a & 0xFF);
        byte br = (byte)((b >> 16) & 0xFF), bg = (byte)((b >> 8) & 0xFF), bb = (byte)(b & 0xFF);
        uint r = (uint)(ar + ((br - ar) * t));
        uint g = (uint)(ag + ((bg - ag) * t));
        uint bl = (uint)(ab + ((bb - ab) * t));
        return (r << 16) | (g << 8) | bl;
    }

    private void FillRect(int w, int h, int x, int y, int rw, int rh, uint color)
    {
        int x1 = Math.Min(w, x + rw);
        int y1 = Math.Min(h, y + rh);
        int x0 = Math.Max(0, x);
        int y0 = Math.Max(0, y);
        for (int py = y0; py < y1; py++)
        {
            int row = py * w;
            for (int px = x0; px < x1; px++)
                _pixels[row + px] = color;
        }
    }

    private void DrawBorder(int w, int h, int x, int y, int rw, int rh, uint color)
    {
        FillRect(w, h, x, y, rw, 1, color);
        FillRect(w, h, x, y + rh - 1, rw, 1, color);
        FillRect(w, h, x, y, 1, rh, color);
        FillRect(w, h, x + rw - 1, y, 1, rh, color);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Refresh(force: true);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_bitmap is not null)
            drawingContext.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (TryHitCell(e.GetPosition(this), out var cell))
        {
            long startLba = cell.Start / _sectorSize;
            long endLba = (cell.Start + cell.Length - 1) / _sectorSize;
            _hoverTip.Content = string.Create(
                CultureInfo.InvariantCulture,
                $"LBA {startLba:N0} .. {endLba:N0}  (0x{cell.Start:X})\n" +
                $"Span: {ByteSize.Format(cell.Length)}  |  Rescued: {cell.FinishedFraction * 100:0.0}%\n" +
                $"Bad: {ByteSize.Format(cell.Bad)}  |  Non-trimmed: {ByteSize.Format(cell.NonTrimmed)}  |  Non-scraped: {ByteSize.Format(cell.NonScraped)}\n" +
                $"Click to inspect LBA {startLba:N0} in Raw Hex Inspector");
        }
        else
        {
            _hoverTip.Content = "Start or load a rescue map to inspect live sector states.";
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (TryHitCell(e.GetPosition(this), out var cell))
            CellClicked?.Invoke(cell.Start);
    }

    private bool TryHitCell(Point p, out HeatmapCell cell)
    {
        cell = default;
        if (_cells.Length == 0 || _cols <= 0 || _rows <= 0)
            return false;

        int c = (int)((p.X - 1) / CellPitch);
        int r = (int)((p.Y - 1) / CellPitch);
        if (c < 0 || c >= _cols || r < 0 || r >= _rows)
            return false;
        int idx = (r * _cols) + c;
        if (idx < 0 || idx >= _cells.Length)
            return false;

        cell = _cells[idx];
        return true;
    }
}
