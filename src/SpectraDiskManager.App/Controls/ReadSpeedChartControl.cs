using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SpectraDiskManager.Core.Forensics;
using SpectraDiskManager.Core.Formatting;

namespace SpectraDiskManager.App.Controls;

/// <summary>Cyberpunk bar/curve visualizer for the strictly read-only 32-zone Read-Speed Profiler.</summary>
public sealed class ReadSpeedChartControl : FrameworkElement
{
    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(0x06, 0x08, 0x0F));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x3D)), 1);
    private static readonly Brush CyanBrush = new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF));
    private static readonly Brush PurpleBrush = new SolidColorBrush(Color.FromRgb(0xB4, 0x4C, 0xFF));
    private static readonly Brush AmberBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20));
    private static readonly Brush RedBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60));
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x7E, 0x8E, 0xB5));
    private static readonly Typeface MonoFont = new("Consolas");

    private readonly List<ReadSpeedSample> _samples = [];
    private readonly ToolTip _tip = new();
    private double _peakRate = 1;

    public ReadSpeedChartControl()
    {
        Height = 96;
        SnapsToDevicePixels = true;
        ToolTip = _tip;
        ToolTipService.SetInitialShowDelay(this, 80);
    }

    public void Clear()
    {
        _samples.Clear();
        _peakRate = 1;
        InvalidateVisual();
    }

    public void AddSample(ReadSpeedSample sample)
    {
        _samples.Add(sample);
        if (!sample.HadError && sample.BytesPerSecond > _peakRate)
            _peakRate = sample.BytesPerSecond;
        InvalidateVisual();
    }

    public void SetProfile(ReadSpeedProfile? profile)
    {
        _samples.Clear();
        _peakRate = 1;
        if (profile is not null)
        {
            _samples.AddRange(profile.Samples);
            _peakRate = Math.Max(1, profile.PeakBytesPerSecond);
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 8 || h <= 8)
            return;

        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        const double padLeft = 4;
        const double padRight = 4;
        const double padTop = 16;
        const double padBottom = 14;
        double plotW = Math.Max(10, w - padLeft - padRight);
        double plotH = Math.Max(10, h - padTop - padBottom);

        // Subtle horizontal reference grid (25%, 50%, 75%, 100%).
        for (int i = 0; i <= 3; i++)
        {
            double y = padTop + (plotH * i / 3.0);
            dc.DrawLine(GridPen, new Point(padLeft, y), new Point(w - padRight, y));
        }

        if (_samples.Count == 0)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var peakLabel = new FormattedText(
            "Peak: " + ByteSize.FormatRate(_peakRate),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoFont,
            10,
            CyanBrush,
            dpi);
        dc.DrawText(peakLabel, new Point(padLeft + 4, 2));

        double slotW = plotW / Math.Max(32, _samples.Count);
        double barW = Math.Max(2, slotW - 2);
        var linePoints = new List<Point>(_samples.Count);

        for (int i = 0; i < _samples.Count; i++)
        {
            var s = _samples[i];
            double x = padLeft + (i * slotW) + 1;
            if (s.HadError)
            {
                dc.DrawRectangle(RedBrush, null, new Rect(x, padTop, barW, plotH));
                continue;
            }

            double frac = Math.Clamp(s.BytesPerSecond / _peakRate, 0.04, 1.0);
            double bh = plotH * frac;
            double y = padTop + (plotH - bh);

            Brush brush = frac >= 0.65 ? CyanBrush : frac >= 0.35 ? PurpleBrush : AmberBrush;
            dc.DrawRectangle(brush, null, new Rect(x, y, barW, bh));
            linePoints.Add(new Point(x + (barW / 2), y));
        }

        // Bottom 0% / 50% / 100% axis ticks
        DrawAxis(dc, "0%", padLeft + 2, h - 13, dpi);
        DrawAxis(dc, "50%", padLeft + (plotW / 2) - 10, h - 13, dpi);
        DrawAxis(dc, "100%", w - padRight - 26, h - 13, dpi);
    }

    private static void DrawAxis(DrawingContext dc, string text, double x, double y, double dpi)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoFont, 9.5, MutedBrush, dpi);
        dc.DrawText(ft, new Point(x, y));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_samples.Count == 0)
            return;

        double plotW = Math.Max(10, ActualWidth - 8);
        double slotW = plotW / Math.Max(32, _samples.Count);
        int idx = (int)((e.GetPosition(this).X - 4) / slotW);
        if (idx >= 0 && idx < _samples.Count)
        {
            var s = _samples[idx];
            _tip.Content = s.HadError
                ? string.Create(CultureInfo.InvariantCulture, $"Zone {s.ZoneIndex + 1} ({s.PercentPosition:0.0}%  •  LBA {s.StartLba:N0})\nREAD ERROR: {s.ErrorMessage}")
                : string.Create(CultureInfo.InvariantCulture, $"Zone {s.ZoneIndex + 1} ({s.PercentPosition:0.0}%  •  LBA {s.StartLba:N0})\nSpeed: {ByteSize.FormatRate(s.BytesPerSecond)}  |  Latency: {s.LatencyMs:0.1} ms");
        }
    }
}
