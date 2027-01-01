using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.App.Controls;

/// <summary>Proportional visual partition layout bar across a physical drive or disk image.</summary>
public sealed class PartitionBarControl : Border
{
    private readonly Grid _grid = new();

    public PartitionBarControl()
    {
        Height = 46;
        CornerRadius = new CornerRadius(5);
        Background = new SolidColorBrush(Color.FromRgb(0x07, 0x0A, 0x12));
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x21, 0x2C, 0x4A));
        BorderThickness = new Thickness(1);
        Padding = new Thickness(3);
        Child = _grid;
    }

    public event Action<PartitionEntry>? PartitionClicked;

    public void SetLayout(DiskLayout? layout)
    {
        _grid.Children.Clear();
        _grid.ColumnDefinitions.Clear();

        if (layout is null || layout.DiskSize <= 0)
        {
            _grid.Children.Add(new TextBlock
            {
                Text = "Select a drive or image to view partition geometry",
                Foreground = new SolidColorBrush(Color.FromRgb(0x7E, 0x8E, 0xB5)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11.5,
            });
            return;
        }

        // Build ordered segments of real partitions and unallocated gaps.
        var segments = new List<(long Start, long Size, PartitionEntry? Partition)>();
        foreach (var p in layout.Partitions)
        {
            if (p.MbrType is byte t && PartitionTypeCatalog.IsExtendedMbrType(t))
                continue;
            if (p.SizeBytes > 0)
                segments.Add((p.OffsetBytes, p.SizeBytes, p));
        }

        foreach (var gap in layout.Unallocated)
        {
            if (gap.SizeBytes > 0)
                segments.Add((gap.OffsetBytes, gap.SizeBytes, null));
        }

        segments.Sort((a, b) => a.Start.CompareTo(b.Start));
        if (segments.Count == 0)
            segments.Add((0, layout.DiskSize, null));

        double total = segments.Sum(s => (double)s.Size);
        if (total <= 0)
            total = 1;

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            // Ensure small partitions (e.g. EFI 100MB on 2TB disk) stay visible and clickable.
            double weight = Math.Max(0.04, seg.Size / total);
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

            var tile = BuildTile(seg.Partition, seg.Start, seg.Size);
            Grid.SetColumn(tile, i);
            _grid.Children.Add(tile);
        }
    }

    private Border BuildTile(PartitionEntry? p, long offset, long size)
    {
        Color accent = p is null
            ? Color.FromRgb(0x28, 0x32, 0x4E)
            : p.FileSystem switch
            {
                FileSystemKind.Ntfs => Color.FromRgb(0x00, 0xE5, 0xFF),
                FileSystemKind.Fat32 or FileSystemKind.Fat16 or FileSystemKind.Fat12 => Color.FromRgb(0xB4, 0x4C, 0xFF),
                FileSystemKind.ExFat => Color.FromRgb(0xFF, 0x2B, 0xD6),
                FileSystemKind.BitLocker => Color.FromRgb(0xFF, 0x38, 0x60),
                FileSystemKind.ExtFs or FileSystemKind.ReFs => Color.FromRgb(0x00, 0xE6, 0x76),
                _ => Color.FromRgb(0xFF, 0xB0, 0x20),
            };

        var fill = p is null
            ? Color.FromRgb(0x10, 0x15, 0x24)
            : Color.FromArgb(0x32, accent.R, accent.G, accent.B);

        string title = p is null
            ? "Unallocated"
            : string.Create(CultureInfo.InvariantCulture, $"P{p.Number} {FileSystemDetector.Describe(p.FileSystem)}");
        string sub = ByteSize.Format(size);

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = new SolidColorBrush(p is null ? Color.FromRgb(0x7E, 0x8E, 0xB5) : accent),
            FontWeight = FontWeights.SemiBold,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = sub,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC5, 0xD3, 0xF5)),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        var border = new Border
        {
            Margin = new Thickness(1.5, 0, 1.5, 0),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(fill),
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(1, 2, 1, 1),
            Cursor = p is not null ? Cursors.Hand : Cursors.Arrow,
            Child = stack,
            ToolTip = p is null
                ? $"Unallocated space\nOffset: 0x{offset:X}\nSize: {ByteSize.Format(size)}"
                : $"Partition {p.Number}: {(string.IsNullOrWhiteSpace(p.Name) ? p.TypeName : p.Name)}\n" +
                  $"File system: {FileSystemDetector.Describe(p.FileSystem)}\n" +
                  $"LBA: {p.StartLba:N0} .. {p.EndLba:N0}\n" +
                  $"Size: {ByteSize.Format(p.SizeBytes)}",
        };

        if (p is not null)
        {
            border.MouseLeftButtonDown += (_, _) => PartitionClicked?.Invoke(p);
        }

        return border;
    }
}
