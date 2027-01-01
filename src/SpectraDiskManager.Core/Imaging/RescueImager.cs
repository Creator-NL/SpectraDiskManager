using System.Diagnostics;
using System.Globalization;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Imaging;

public sealed class ImagingOptions
{
    /// <summary>Read size for the copy passes (rounded to whole sectors).</summary>
    public int CopyBlockSize { get; init; } = 128 * 1024;

    /// <summary>Pass 1 skips ahead (exponentially) after errors to grab healthy areas first.</summary>
    public bool SkipOnError { get; init; } = true;

    /// <summary>Run Pass 1 backwards from the end of the disk toward LBA 0 (useful when the start of the disk is badly damaged).</summary>
    public bool ReversePass1 { get; init; }

    /// <summary>
    /// Optional slow-read skip threshold during Pass 1. If a read completes slower than this duration
    /// (typical of weak NAND cells or struggling HDD heads), trigger a skip jump to rescue fast regions first.
    /// </summary>
    public TimeSpan? SlowReadThreshold { get; init; }

    /// <summary>
    /// Optional safety threshold: if this many consecutive read errors occur (e.g. a USB stick dropped off the bus),
    /// pause imaging and save the map automatically instead of hammering a disconnected device. 0 disables.
    /// </summary>
    public int MaxConsecutiveErrors { get; init; }

    public long MinSkipSize { get; init; } = 64 * 1024;

    /// <summary>Maximum skip; null = 1 % of the device (clamped to 1 GiB).</summary>
    public long? MaxSkipSize { get; init; }

    /// <summary>Trim: read sector by sector inwards from both edges of each failed block.</summary>
    public bool Trim { get; init; } = true;

    /// <summary>Scrape: read every remaining untried sector inside failed blocks individually.</summary>
    public bool Scrape { get; init; } = true;

    /// <summary>Number of retry passes over bad sectors (alternating direction).</summary>
    public int RetryPasses { get; init; } = 1;

    public TimeSpan MapSaveInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Free text written into the mapfile header.</summary>
    public string? Description { get; init; }
}

public enum ImagingLogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed class ImagingLogEventArgs(DateTime time, ImagingLogLevel level, string message) : EventArgs
{
    public DateTime Time { get; } = time;

    public ImagingLogLevel Level { get; } = level;

    public string Message { get; } = message;
}

public sealed record ImagingProgress(
    RescuePhase Phase,
    int Pass,
    string PhaseLabel,
    long CurrentPosition,
    long DeviceSize,
    long Rescued,
    long NonTried,
    long NonTrimmed,
    long NonScraped,
    long Bad,
    int BadAreas,
    long ReadErrors,
    long SessionBytesRead,
    TimeSpan Elapsed,
    string? LastError,
    long SlowReadSkips = 0)
{
    public double PercentRescued => DeviceSize <= 0 ? 0 : Rescued * 100.0 / DeviceSize;

    public double AverageRate => Elapsed.TotalSeconds <= 0 ? 0 : SessionBytesRead / Elapsed.TotalSeconds;
}

public sealed record ImagingResult(bool Completed, bool Cancelled, ImagingProgress Final, Exception? Error);

/// <summary>
/// ddrescue-style multi-pass rescue imager. The source is only ever accessed through the read-only
/// <see cref="IBlockDevice"/> interface; rescued data is written to an <see cref="IImageTarget"/> file and
/// progress is persisted to a ddrescue-compatible mapfile so runs can be stopped and resumed at any time.
/// </summary>
/// <remarks>
/// Pass layout:
/// 1. Copy (forward, large blocks, exponential skip after errors) - gets healthy data off a dying disk fast.
/// 2. Copy sweep (forward, no skipping) - fills the areas skipped in pass 1.
/// 3. Trim - per failed block, read sector by sector inwards from both edges until the first error.
/// 4. Scrape - read every remaining sector inside failed blocks individually.
/// 5. Retry N times over sectors still marked bad, alternating direction.
/// </remarks>
public sealed class RescueImager
{
    private const int MaxLoggedErrors = 300;

    private readonly IBlockDevice _source;
    private readonly IImageTarget _target;
    private readonly RescueMap _map;
    private readonly ImagingOptions _options;
    private readonly string? _mapPath;
    private readonly int _sector;
    private readonly int _blockSize;
    private readonly long _minSkip;
    private readonly long _maxSkip;
    private readonly byte[] _buffer;
    private readonly Stopwatch _clock = new();
    private TimeSpan _lastSave;
    private long _readErrors;
    private long _slowReadSkips;
    private long _sessionBytes;
    private int _consecutiveErrors;
    private int _loggedErrors;
    private volatile bool _autoPausedDisconnect;
    private volatile string _phaseLabel = "Idle";
    private volatile string? _lastError;

    public RescueImager(IBlockDevice source, IImageTarget target, RescueMap map, ImagingOptions? options = null, string? mapPath = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _options = options ?? new ImagingOptions();
        _mapPath = mapPath is null ? null : DevicePathGuard.EnsureSafeOutputPath(mapPath);

        if (map.DeviceSize != source.Length)
            throw new ArgumentException($"Rescue map size ({map.DeviceSize:N0}) does not match the source size ({source.Length:N0}).", nameof(map));

        _sector = source.SectorSize;
        _blockSize = (int)Math.Max(_sector, BlockDeviceGuard.AlignDown(Math.Max(_options.CopyBlockSize, _sector), _sector));
        _minSkip = Math.Max(_sector, BlockDeviceGuard.AlignUp(_options.MinSkipSize, _sector));
        long autoMax = Math.Clamp(source.Length / 100, _minSkip, 1L << 30);
        _maxSkip = Math.Max(_minSkip, BlockDeviceGuard.AlignUp(_options.MaxSkipSize ?? autoMax, _sector));
        _buffer = new byte[_blockSize + (2 * _sector)];
    }

    public event EventHandler<ImagingLogEventArgs>? Log;

    public RescueMap Map => _map;

    public Task<ImagingResult> RunAsync(CancellationToken cancellationToken)
        => Task.Factory.StartNew(() => Run(cancellationToken), cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public ImagingResult Run(CancellationToken ct)
    {
        _clock.Restart();
        _lastSave = TimeSpan.Zero;
        Exception? error = null;
        Emit(ImagingLogLevel.Info, $"Source {_source.Name}: {ByteSize.Format(_source.Length)} ({_source.Length:N0} bytes), {_sector}-byte sectors, copy block {ByteSize.Format(_blockSize)}.");
        long already = _map.BytesWith(BlockStatus.Finished);
        if (already > 0)
            Emit(ImagingLogLevel.Info, $"Resuming: {ByteSize.Format(already)} already rescued according to the map.");

        try
        {
            RunCopyPhase(ct);
            if (!ct.IsCancellationRequested && !_autoPausedDisconnect)
                RunTrimPhase(ct);
            if (!ct.IsCancellationRequested && !_autoPausedDisconnect)
                RunScrapePhase(ct);
            for (int r = 1; r <= _options.RetryPasses && !ct.IsCancellationRequested && !_autoPausedDisconnect; r++)
                RunRetryPass(r, ct);

            if (!ct.IsCancellationRequested && !_autoPausedDisconnect)
            {
                _map.CurrentPhase = RescuePhase.Finished;
                _phaseLabel = "Finished";
            }
        }
#pragma warning disable CA1031 // The map must be saved whatever went wrong; the error is returned to the caller.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            error = ex;
            Emit(ImagingLogLevel.Error, "Imaging aborted: " + ex.Message);
        }
        finally
        {
            SaveMap();
            _clock.Stop();
        }

        bool cancelled = (ct.IsCancellationRequested || _autoPausedDisconnect) && error is null;
        var final = GetProgress();
        if (_autoPausedDisconnect)
            Emit(ImagingLogLevel.Warning, "Auto-paused after consecutive errors / device drop-out. Map saved — reconnect and press Resume.");
        else if (cancelled)
            Emit(ImagingLogLevel.Warning, "Imaging paused. Map saved - press Resume to continue exactly where it stopped.");
        else if (error is null)
            Emit(final.Bad > 0 ? ImagingLogLevel.Warning : ImagingLogLevel.Success,
                $"Imaging finished: {final.PercentRescued:0.0000}% rescued, {ByteSize.Format(final.Bad)} in {final.BadAreas} bad area(s).");

        return new ImagingResult(error is null && !cancelled, cancelled, final, error);
    }

    public ImagingProgress GetProgress() => new(
        _map.CurrentPhase,
        _map.CurrentPass,
        _phaseLabel,
        _map.CurrentPosition,
        _map.DeviceSize,
        _map.BytesWith(BlockStatus.Finished),
        _map.BytesWith(BlockStatus.NonTried),
        _map.BytesWith(BlockStatus.NonTrimmed),
        _map.BytesWith(BlockStatus.NonScraped),
        _map.BytesWith(BlockStatus.BadSector),
        _map.CountBlocks(BlockStatus.BadSector),
        Interlocked.Read(ref _readErrors),
        Interlocked.Read(ref _sessionBytes),
        _clock.Elapsed,
        _lastError,
        Interlocked.Read(ref _slowReadSkips));

    // ------------------------------------------------------------------ passes

    private void RunCopyPhase(CancellationToken ct)
    {
        for (int pass = 1; pass <= 2 && !ct.IsCancellationRequested && !_autoPausedDisconnect; pass++)
        {
            if (_map.BytesWith(BlockStatus.NonTried) == 0)
                return;

            bool skipping = pass == 1 && _options.SkipOnError;
            bool reverse = pass == 1 && _options.ReversePass1;
            _map.CurrentPhase = RescuePhase.Copying;
            _map.CurrentPass = pass;
            _phaseLabel = pass == 1
                ? (reverse ? "Copying - pass 1 (reverse, skipping)" : skipping ? "Copying - pass 1 (fast, skipping)" : "Copying - pass 1")
                : $"Copying - pass {pass} (sweep)";
            Emit(ImagingLogLevel.Info, $"{_phaseLabel}: {ByteSize.Format(_map.BytesWith(BlockStatus.NonTried))} non-tried.");

            if (reverse)
                RunReverseCopyPass(skipping, ct);
            else
                RunForwardCopyPass(pass, skipping, ct);

            if (!ct.IsCancellationRequested && !_autoPausedDisconnect)
                _map.CurrentPosition = 0;
        }
    }

    private void RunForwardCopyPass(int pass, bool skipping, CancellationToken ct)
    {
        long pos = _map.CurrentPhase == RescuePhase.Copying && _map.CurrentPass == pass ? _map.CurrentPosition : 0;
        long skip = 0;
        while (!ct.IsCancellationRequested && !_autoPausedDisconnect && _map.TryFindNext(BlockStatus.NonTried, pos, out var block))
        {
            long start = Math.Max(block.Position, pos);
            long len = Math.Min(_blockSize, block.End - start);
            long toGrid = _blockSize - (start % _blockSize);
            if (toGrid < len)
                len = toGrid;

            bool ok = ReadAndStore(start, (int)len, out var elapsed);
            if (ok)
            {
                pos = start + len;
                if (skipping && _options.SlowReadThreshold is { } slowLimit && elapsed >= slowLimit)
                {
                    Interlocked.Increment(ref _slowReadSkips);
                    skip = skip == 0 ? _minSkip : Math.Min(skip * 2, _maxSkip);
                    Emit(ImagingLogLevel.Warning, string.Create(CultureInfo.InvariantCulture, $"Slow read ({elapsed.TotalMilliseconds:0} ms) at LBA {start / _sector:N0} — skipping {ByteSize.Format(skip)} ahead."));
                    pos += skip;
                }
                else
                {
                    skip = 0;
                }
            }
            else
            {
                _map.Mark(start, len, BlockStatus.NonTrimmed);
                pos = start + len;
                if (skipping)
                {
                    skip = skip == 0 ? _minSkip : Math.Min(skip * 2, _maxSkip);
                    pos += skip;
                }
            }

            _map.CurrentPosition = Math.Min(pos, _map.DeviceSize);
            MaybeSaveMap();
        }
    }

    private void RunReverseCopyPass(bool skipping, CancellationToken ct)
    {
        long pos = _map.CurrentPosition > 0 && _map.CurrentPosition < _map.DeviceSize
            ? _map.CurrentPosition
            : _map.DeviceSize;
        long skip = 0;

        while (!ct.IsCancellationRequested && !_autoPausedDisconnect && _map.TryFindPrevious(BlockStatus.NonTried, pos, out var block))
        {
            long end = Math.Min(block.End, pos);
            long start = Math.Max(block.Position, end - _blockSize);
            long alignedStart = BlockDeviceGuard.AlignDown(end - 1, _blockSize);
            if (alignedStart > start)
                start = alignedStart;
            long len = end - start;

            bool ok = ReadAndStore(start, (int)len, out var elapsed);
            if (ok)
            {
                pos = start;
                if (skipping && _options.SlowReadThreshold is { } slowLimit && elapsed >= slowLimit)
                {
                    Interlocked.Increment(ref _slowReadSkips);
                    skip = skip == 0 ? _minSkip : Math.Min(skip * 2, _maxSkip);
                    Emit(ImagingLogLevel.Warning, string.Create(CultureInfo.InvariantCulture, $"Slow read ({elapsed.TotalMilliseconds:0} ms) at LBA {start / _sector:N0} — skipping {ByteSize.Format(skip)} back."));
                    pos = Math.Max(0, pos - skip);
                }
                else
                {
                    skip = 0;
                }
            }
            else
            {
                _map.Mark(start, len, BlockStatus.NonTrimmed);
                pos = start;
                if (skipping)
                {
                    skip = skip == 0 ? _minSkip : Math.Min(skip * 2, _maxSkip);
                    pos = Math.Max(0, pos - skip);
                }
            }

            _map.CurrentPosition = Math.Clamp(pos, 0, _map.DeviceSize);
            MaybeSaveMap();
        }
    }

    private void RunTrimPhase(CancellationToken ct)
    {
        var blocks = _map.BlocksWith(BlockStatus.NonTrimmed);
        if (blocks.Count == 0)
            return;

        _map.CurrentPhase = RescuePhase.Trimming;
        _map.CurrentPass = 1;
        if (!_options.Trim)
        {
            foreach (var b in blocks)
                _map.Mark(b.Position, b.Size, BlockStatus.NonScraped);
            return;
        }

        _phaseLabel = "Trimming failed blocks";
        Emit(ImagingLogLevel.Info, $"Trimming {blocks.Count:N0} failed block(s) ({ByteSize.Format(blocks.Sum(b => b.Size))}).");
        foreach (var block in blocks)
        {
            if (ct.IsCancellationRequested)
                return;

            long lo = block.Position;
            long hi = block.End;
            while (lo < hi && !ct.IsCancellationRequested)
            {
                long sEnd = Math.Min(BlockDeviceGuard.AlignDown(lo, _sector) + _sector, hi);
                int n = (int)(sEnd - lo);
                _map.CurrentPosition = lo;
                bool ok = ReadAndStore(lo, n);
                if (!ok)
                    _map.Mark(lo, n, BlockStatus.BadSector);
                lo = sEnd;
                MaybeSaveMap();
                if (!ok)
                    break;
            }

            while (hi > lo && !ct.IsCancellationRequested)
            {
                long sStart = Math.Max(BlockDeviceGuard.AlignDown(hi - 1, _sector), lo);
                int n = (int)(hi - sStart);
                _map.CurrentPosition = sStart;
                bool ok = ReadAndStore(sStart, n);
                if (!ok)
                    _map.Mark(sStart, n, BlockStatus.BadSector);
                hi = sStart;
                MaybeSaveMap();
                if (!ok)
                    break;
            }

            if (!ct.IsCancellationRequested && hi > lo)
                _map.Mark(lo, hi - lo, BlockStatus.NonScraped);
        }
    }

    private void RunScrapePhase(CancellationToken ct)
    {
        if (!_options.Scrape)
            return;
        var blocks = _map.BlocksWith(BlockStatus.NonScraped);
        if (blocks.Count == 0)
            return;

        _map.CurrentPhase = RescuePhase.Scraping;
        _map.CurrentPass = 1;
        _phaseLabel = "Scraping sector by sector";
        Emit(ImagingLogLevel.Info, $"Scraping {ByteSize.Format(blocks.Sum(b => b.Size))} in {blocks.Count:N0} area(s).");
        foreach (var block in blocks)
        {
            long pos = block.Position;
            while (pos < block.End)
            {
                if (ct.IsCancellationRequested)
                    return;
                long sEnd = Math.Min(BlockDeviceGuard.AlignDown(pos, _sector) + _sector, block.End);
                int n = (int)(sEnd - pos);
                _map.CurrentPosition = pos;
                if (!ReadAndStore(pos, n))
                    _map.Mark(pos, n, BlockStatus.BadSector);
                pos = sEnd;
                MaybeSaveMap();
            }
        }
    }

    private void RunRetryPass(int pass, CancellationToken ct)
    {
        var blocks = _map.BlocksWith(BlockStatus.BadSector).ToList();
        if (blocks.Count == 0)
            return;

        bool reverse = pass % 2 == 0;
        if (reverse)
            blocks.Reverse();
        _map.CurrentPhase = RescuePhase.Retrying;
        _map.CurrentPass = pass;
        _phaseLabel = $"Retrying bad sectors - pass {pass}/{_options.RetryPasses} ({(reverse ? "reverse" : "forward")})";
        Emit(ImagingLogLevel.Info, $"{_phaseLabel}: {ByteSize.Format(blocks.Sum(b => b.Size))} in {blocks.Count:N0} area(s).");

        long recovered = 0;
        foreach (var block in blocks)
        {
            var sectors = new List<(long Pos, int Len)>();
            for (long p = block.Position; p < block.End;)
            {
                long e = Math.Min(BlockDeviceGuard.AlignDown(p, _sector) + _sector, block.End);
                sectors.Add((p, (int)(e - p)));
                p = e;
            }

            if (reverse)
                sectors.Reverse();

            foreach (var (pos, len) in sectors)
            {
                if (ct.IsCancellationRequested)
                    return;
                _map.CurrentPosition = pos;
                if (ReadAndStore(pos, len))
                {
                    recovered += len;
                    Emit(ImagingLogLevel.Success, string.Create(CultureInfo.InvariantCulture, $"Recovered LBA {pos / _sector:N0} on retry pass {pass}."));
                }

                MaybeSaveMap();
            }
        }

        Emit(ImagingLogLevel.Info, $"Retry pass {pass} recovered {ByteSize.Format(recovered)}.");
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Reads [start, start+len) from the source (sector aligned under the hood) and stores it on success.</summary>
    private bool ReadAndStore(long start, int len) => ReadAndStore(start, len, out _);

    private bool ReadAndStore(long start, int len, out TimeSpan elapsed)
    {
        long aStart = BlockDeviceGuard.AlignDown(start, _sector);
        long deviceEnd = BlockDeviceGuard.AlignUp(_source.Length, _sector);
        long aEnd = Math.Min(BlockDeviceGuard.AlignUp(start + len, _sector), deviceEnd);
        var span = _buffer.AsSpan(0, (int)(aEnd - aStart));

        long t0 = Stopwatch.GetTimestamp();
        var result = _source.Read(aStart, span);
        elapsed = Stopwatch.GetElapsedTime(t0);

        if (!result.IsSuccess)
        {
            Interlocked.Increment(ref _readErrors);
            _consecutiveErrors++;
            string message = string.Create(CultureInfo.InvariantCulture, $"Read error at LBA {aStart / _sector:N0} (+{span.Length / _sector} sectors): {result.ErrorMessage} [code {result.ErrorCode}]");
            _lastError = message;
            if (_loggedErrors < MaxLoggedErrors)
            {
                _loggedErrors++;
                Emit(ImagingLogLevel.Error, message);
                if (_loggedErrors == MaxLoggedErrors)
                    Emit(ImagingLogLevel.Warning, "Further read errors are counted but no longer logged individually.");
            }

            if (Diagnostics.ScsiSenseDecoder.IsDisconnectWin32Error(result.ErrorCode))
            {
                Emit(ImagingLogLevel.Error, $"Device drop-out / disconnect detected [Win32 {result.ErrorCode}] — halting reads to protect hardware.");
                _autoPausedDisconnect = true;
            }
            else if (_options.MaxConsecutiveErrors > 0 && _consecutiveErrors >= _options.MaxConsecutiveErrors)
            {
                Emit(ImagingLogLevel.Warning, $"Reached {_consecutiveErrors} consecutive read errors — auto-pausing.");
                _autoPausedDisconnect = true;
            }

            return false;
        }

        _consecutiveErrors = 0;
        _target.WriteAt(start, span.Slice((int)(start - aStart), len));
        _map.Mark(start, len, BlockStatus.Finished);
        Interlocked.Add(ref _sessionBytes, len);
        return true;
    }

    private void MaybeSaveMap()
    {
        if (_clock.Elapsed - _lastSave >= _options.MapSaveInterval)
            SaveMap();
    }

    private void SaveMap()
    {
        _lastSave = _clock.Elapsed;
        if (_mapPath is null)
            return;
        try
        {
            // Flush image data first: the map must never claim data that is not yet on disk.
            _target.Flush();
            _map.SaveAtomic(_mapPath, _options.Description);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Emit(ImagingLogLevel.Error, "Could not save the rescue map: " + ex.Message);
        }
    }

    private void Emit(ImagingLogLevel level, string message) => Log?.Invoke(this, new ImagingLogEventArgs(DateTime.Now, level, message));
}
