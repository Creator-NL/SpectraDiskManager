using System.Globalization;
using System.Text;

namespace SpectraDiskManager.Core.Imaging;

/// <summary>Block states. Characters match the GNU ddrescue mapfile format.</summary>
public enum BlockStatus : byte
{
    NonTried = (byte)'?',
    NonTrimmed = (byte)'*',
    NonScraped = (byte)'/',
    BadSector = (byte)'-',
    Finished = (byte)'+',
}

/// <summary>Imager phase ("current_status" in a ddrescue mapfile).</summary>
public enum RescuePhase : byte
{
    Copying = (byte)'?',
    Trimming = (byte)'*',
    Scraping = (byte)'/',
    Retrying = (byte)'-',
    Finished = (byte)'+',
}

public readonly record struct RescueBlock(long Position, long Size, BlockStatus Status)
{
    public long End => Position + Size;
}

/// <summary>Per-cell byte breakdown used to paint the sector heatmap.</summary>
public readonly record struct HeatmapCell(long Start, long Length, long NonTried, long NonTrimmed, long NonScraped, long Bad, long Finished)
{
    public double FinishedFraction => Length <= 0 ? 0 : (double)Finished / Length;

    /// <summary>The most alarming state present in the cell (any bad byte makes the whole cell "bad").</summary>
    public BlockStatus Dominant
    {
        get
        {
            if (Bad > 0) return BlockStatus.BadSector;
            if (NonScraped > 0) return BlockStatus.NonScraped;
            if (NonTrimmed > 0) return BlockStatus.NonTrimmed;
            if (Finished > 0) return BlockStatus.Finished;
            return BlockStatus.NonTried;
        }
    }
}

/// <summary>
/// Run-length map of the rescue state of every byte on the source device. Thread safe.
/// Serialises to / from the GNU ddrescue mapfile format so maps are interchangeable with ddrescue.
/// </summary>
public sealed class RescueMap
{
    private readonly object _gate = new();
    private readonly List<RescueBlock> _blocks = [];

    public RescueMap(long deviceSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deviceSize);
        DeviceSize = deviceSize;
        _blocks.Add(new RescueBlock(0, deviceSize, BlockStatus.NonTried));
        CurrentPhase = RescuePhase.Copying;
        CurrentPass = 1;
    }

    private RescueMap(long deviceSize, List<RescueBlock> blocks)
    {
        DeviceSize = deviceSize;
        _blocks = blocks;
    }

    public long DeviceSize { get; }

    public long CurrentPosition { get; set; }

    public RescuePhase CurrentPhase { get; set; }

    public int CurrentPass { get; set; }

    /// <summary>Monotonic counter incremented on each change; lets the UI skip repaints.</summary>
    public long Version { get; private set; }

    public int BlockCount
    {
        get
        {
            lock (_gate)
                return _blocks.Count;
        }
    }

    public IReadOnlyList<RescueBlock> Snapshot()
    {
        lock (_gate)
            return _blocks.ToArray();
    }

    /// <summary>Sets the status of <c>[position, position + size)</c>, splitting and merging runs as needed.</summary>
    public void Mark(long position, long size, BlockStatus status)
    {
        if (size <= 0)
            return;
        if (position < 0 || position >= DeviceSize)
            throw new ArgumentOutOfRangeException(nameof(position));
        long end = Math.Min(position + size, DeviceSize);

        lock (_gate)
        {
            int first = IndexOf(position);
            int last = IndexOf(end - 1);
            var firstBlock = _blocks[first];
            var lastBlock = _blocks[last];

            var replacement = new List<RescueBlock>(3);
            if (firstBlock.Position < position)
                replacement.Add(firstBlock with { Size = position - firstBlock.Position });
            replacement.Add(new RescueBlock(position, end - position, status));
            if (lastBlock.End > end)
                replacement.Add(new RescueBlock(end, lastBlock.End - end, lastBlock.Status));

            _blocks.RemoveRange(first, last - first + 1);
            _blocks.InsertRange(first, replacement);

            // Merge with neighbours that share a status.
            int lo = Math.Max(0, first - 1);
            int hi = Math.Min(_blocks.Count - 1, first + replacement.Count);
            for (int i = hi; i > lo; i--)
            {
                var a = _blocks[i - 1];
                var b = _blocks[i];
                if (a.Status == b.Status)
                {
                    _blocks[i - 1] = a with { Size = a.Size + b.Size };
                    _blocks.RemoveAt(i);
                }
            }

            Version++;
        }
    }

    public BlockStatus StatusAt(long position)
    {
        lock (_gate)
            return _blocks[IndexOf(position)].Status;
    }

    public long BytesWith(BlockStatus status)
    {
        lock (_gate)
        {
            long total = 0;
            foreach (var b in _blocks)
                if (b.Status == status)
                    total += b.Size;
            return total;
        }
    }

    public int CountBlocks(BlockStatus status)
    {
        lock (_gate)
            return _blocks.Count(b => b.Status == status);
    }

    /// <summary>Returns the first block with <paramref name="status"/> whose end lies after <paramref name="from"/>.</summary>
    public bool TryFindNext(BlockStatus status, long from, out RescueBlock block)
    {
        lock (_gate)
        {
            int start = from <= 0 ? 0 : from >= DeviceSize ? _blocks.Count : IndexOf(from);
            for (int i = start; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                if (b.Status == status && b.End > from)
                {
                    block = b;
                    return true;
                }
            }
        }

        block = default;
        return false;
    }

    /// <summary>Returns the last block with <paramref name="status"/> whose start lies before <paramref name="beforeEnd"/>.</summary>
    public bool TryFindPrevious(BlockStatus status, long beforeEnd, out RescueBlock block)
    {
        lock (_gate)
        {
            if (beforeEnd <= 0 || _blocks.Count == 0)
            {
                block = default;
                return false;
            }

            long probe = Math.Min(beforeEnd - 1, DeviceSize - 1);
            int start = IndexOf(probe);
            for (int i = start; i >= 0; i--)
            {
                var b = _blocks[i];
                if (b.Status == status && b.Position < beforeEnd)
                {
                    block = b;
                    return true;
                }
            }
        }

        block = default;
        return false;
    }

    public IReadOnlyList<RescueBlock> BlocksWith(BlockStatus status)
    {
        lock (_gate)
            return _blocks.Where(b => b.Status == status).ToArray();
    }

    /// <summary>Distributes the map over <paramref name="cellCount"/> equally sized cells for the heatmap.</summary>
    public HeatmapCell[] Summarize(int cellCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellCount);
        var nonTried = new long[cellCount];
        var nonTrimmed = new long[cellCount];
        var nonScraped = new long[cellCount];
        var bad = new long[cellCount];
        var finished = new long[cellCount];

        long CellStart(int i) => (long)((Int128)DeviceSize * i / cellCount);
        int CellOf(long pos) => (int)Math.Min(cellCount - 1, (long)((Int128)pos * cellCount / DeviceSize));

        lock (_gate)
        {
            foreach (var b in _blocks)
            {
                int c0 = CellOf(b.Position);
                int c1 = CellOf(b.End - 1);
                long[] target = b.Status switch
                {
                    BlockStatus.NonTried => nonTried,
                    BlockStatus.NonTrimmed => nonTrimmed,
                    BlockStatus.NonScraped => nonScraped,
                    BlockStatus.BadSector => bad,
                    _ => finished,
                };
                for (int c = c0; c <= c1; c++)
                {
                    long cs = CellStart(c);
                    long ce = c == cellCount - 1 ? DeviceSize : CellStart(c + 1);
                    long overlap = Math.Min(ce, b.End) - Math.Max(cs, b.Position);
                    if (overlap > 0)
                        target[c] += overlap;
                }
            }
        }

        var cells = new HeatmapCell[cellCount];
        for (int c = 0; c < cellCount; c++)
        {
            long cs = CellStart(c);
            long ce = c == cellCount - 1 ? DeviceSize : CellStart(c + 1);
            cells[c] = new HeatmapCell(cs, ce - cs, nonTried[c], nonTrimmed[c], nonScraped[c], bad[c], finished[c]);
        }

        return cells;
    }

    // ---------------------------------------------------------------- ddrescue mapfile I/O

    public string Serialize(string? commandLine = null)
    {
        var sb = new StringBuilder();
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        sb.Append("# Mapfile. Created by SpectraDiskManager (Biohazard Corp) - GNU ddrescue compatible\n");
        if (!string.IsNullOrWhiteSpace(commandLine))
            sb.Append("# Command line: ").Append(commandLine.Replace('\n', ' ')).Append('\n');
        sb.Append("# Current time: ").Append(now).Append('\n');
        sb.Append("# current_pos  current_status  current_pass\n");
        sb.Append(CultureInfo.InvariantCulture, $"0x{CurrentPosition:X8}     {(char)CurrentPhase}               {CurrentPass}\n");
        sb.Append("#      pos        size  status\n");
        foreach (var b in Snapshot())
            sb.Append(CultureInfo.InvariantCulture, $"0x{b.Position:X8}  0x{b.Size:X8}  {(char)b.Status}\n");
        return sb.ToString();
    }

    /// <summary>
    /// Parses a ddrescue mapfile. If <paramref name="deviceSize"/> is larger than the mapped range the tail is
    /// added as non-tried; a map larger than the device is rejected.
    /// </summary>
    public static RescueMap Parse(string text, long deviceSize)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deviceSize);

        long currentPos = 0;
        var phase = RescuePhase.Copying;
        int pass = 1;
        bool haveStatusLine = false;
        var blocks = new List<RescueBlock>();
        int lineNo = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            lineNo++;
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (!haveStatusLine)
            {
                if (tokens.Length < 2)
                    throw new FormatException($"Mapfile line {lineNo}: invalid status line.");
                currentPos = ParseNumber(tokens[0], lineNo);
                phase = ParsePhase(tokens[1], lineNo);
                if (tokens.Length >= 3)
                    pass = (int)ParseNumber(tokens[2], lineNo);
                haveStatusLine = true;
                continue;
            }

            if (tokens.Length < 3)
                throw new FormatException($"Mapfile line {lineNo}: expected 'pos size status'.");
            long pos = ParseNumber(tokens[0], lineNo);
            long size = ParseNumber(tokens[1], lineNo);
            var status = ParseStatus(tokens[2], lineNo);
            long expected = blocks.Count == 0 ? 0 : blocks[^1].End;
            if (pos != expected)
                throw new FormatException($"Mapfile line {lineNo}: block at 0x{pos:X} is not contiguous (expected 0x{expected:X}).");
            if (size <= 0)
                continue;

            if (blocks.Count > 0 && blocks[^1].Status == status)
                blocks[^1] = blocks[^1] with { Size = blocks[^1].Size + size };
            else
                blocks.Add(new RescueBlock(pos, size, status));
        }

        if (!haveStatusLine)
            throw new FormatException("Mapfile contains no status line.");

        long mapped = blocks.Count == 0 ? 0 : blocks[^1].End;
        if (mapped > deviceSize)
            throw new FormatException($"Mapfile covers {mapped:N0} bytes but the device is only {deviceSize:N0} bytes. Wrong source drive?");
        if (mapped < deviceSize)
        {
            if (blocks.Count > 0 && blocks[^1].Status == BlockStatus.NonTried)
                blocks[^1] = blocks[^1] with { Size = blocks[^1].Size + (deviceSize - mapped) };
            else
                blocks.Add(new RescueBlock(mapped, deviceSize - mapped, BlockStatus.NonTried));
        }

        return new RescueMap(deviceSize, blocks)
        {
            CurrentPosition = Math.Clamp(currentPos, 0, deviceSize),
            CurrentPhase = phase,
            CurrentPass = Math.Max(1, pass),
        };
    }

    /// <summary>Writes the map atomically (temp file + replace) so a crash never leaves a truncated map.</summary>
    public void SaveAtomic(string path, string? commandLine = null)
    {
        string full = IO.DevicePathGuard.EnsureSafeOutputPath(path);
        string temp = full + ".tmp";
        string text = Serialize(commandLine);
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
        {
            writer.Write(text);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        File.Move(temp, full, overwrite: true);
    }

    public static RescueMap Load(string path, long deviceSize) => Parse(File.ReadAllText(path), deviceSize);

    private int IndexOf(long position)
    {
        int lo = 0;
        int hi = _blocks.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_blocks[mid].Position <= position)
                lo = mid;
            else
                hi = mid - 1;
        }

        return lo;
    }

    private static long ParseNumber(string token, int lineNo)
    {
        bool ok = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(token.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long value)
            : long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        if (!ok || value < 0)
            throw new FormatException($"Mapfile line {lineNo}: invalid number '{token}'.");
        return value;
    }

    private static BlockStatus ParseStatus(string token, int lineNo) => token switch
    {
        "?" => BlockStatus.NonTried,
        "*" => BlockStatus.NonTrimmed,
        "/" => BlockStatus.NonScraped,
        "-" => BlockStatus.BadSector,
        "+" => BlockStatus.Finished,
        _ => throw new FormatException($"Mapfile line {lineNo}: unknown block status '{token}'."),
    };

    private static RescuePhase ParsePhase(string token, int lineNo) => token switch
    {
        "?" => RescuePhase.Copying,
        "*" => RescuePhase.Trimming,
        "/" => RescuePhase.Scraping,
        "-" => RescuePhase.Retrying,
        "+" => RescuePhase.Finished,
        // ddrescue also knows 'F' (filling) and 'G' (generating); resume those as a fresh copy pass.
        "F" or "G" => RescuePhase.Copying,
        _ => throw new FormatException($"Mapfile line {lineNo}: unknown status '{token}'."),
    };
}
