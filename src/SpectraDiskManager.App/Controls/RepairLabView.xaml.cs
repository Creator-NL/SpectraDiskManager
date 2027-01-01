using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Forensics;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Platform.Windows;
using SpectraDiskManager.Repair.Imaging;
using SpectraDiskManager.Repair.IO;
using SpectraDiskManager.Repair.PartitionRepair;
using SpectraDiskManager.Repair.Safety;
using SpectraDiskManager.Repair.Testing;

namespace SpectraDiskManager.App.Controls;

public partial class RepairLabView : UserControl
{
    private readonly IRawDiskProvider _readOnlyDisks = new WindowsRawDiskProvider();
    private readonly IVolumeLocator _volumeLocator = new WindowsVolumeLocator();

    private PhysicalDriveInfo? _drive;
    private DiskLayout? _layout;
    private IReadOnlyList<LostPartitionCandidate> _lostCandidates = [];
    private RepairPlan? _currentPlan;
    private bool _unlocked;
    private bool _busy;

    private CancellationTokenSource? _opCts;

    public RepairLabView()
    {
        InitializeComponent();
        UpdateInterlockUi();
    }

    public event Action<string>? StatusChanged;

    public event Action? TargetModified;

    public event Action<string>? OpenImageRequested;

    public void SetTarget(PhysicalDriveInfo? drive, DiskLayout? layout, IReadOnlyList<LostPartitionCandidate>? lostCandidates = null)
    {
        _drive = drive;
        _layout = layout;
        _lostCandidates = lostCandidates ?? [];
        _currentPlan = null;

        // Always re-lock automatically whenever the selected drive changes!
        _unlocked = false;
        RepairDiffBox.Text = "Click a Preview button above to inspect exact sector-by-sector byte diffs before any write occurs.";
        RepairStatusText.Text = drive is null ? "No target selected." : $"Target: {drive.DisplayName} ({drive.DevicePath}) — LOCKED.";
        UpdateInterlockUi();
    }

    public void UpdateCandidates(DiskLayout? layout, IReadOnlyList<LostPartitionCandidate> lostCandidates)
    {
        _layout = layout;
        _lostCandidates = lostCandidates;
    }

    public void CancelRunningOperations() => _opCts?.Cancel();

    private bool IsSystemBlocked
    {
        get
        {
            if (_drive is null || _drive.IsImageFile)
                return false;
            if (_drive.IsSystemDisk)
                return true;
            var sysDisks = _volumeLocator.GetPhysicalDrivesForPath(Environment.SystemDirectory);
            return sysDisks.Contains(_drive.Index);
        }
    }

    private void OnToggleUnlockClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (_unlocked)
        {
            _unlocked = false;
            UpdateInterlockUi();
            return;
        }

        if (_drive is null || !_drive.HasMedia)
        {
            MessageBox.Show(Window.GetWindow(this), "Select a valid non-system drive or disk image first.", "Repair Lab", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (IsSystemBlocked)
        {
            MessageBox.Show(Window.GetWindow(this), "SAFETY BLOCK: The selected drive is your OS System Disk. Write access is permanently disabled.", "Repair Lab — System Disk Blocked", MessageBoxButton.OK, MessageBoxImage.Stop);
            return;
        }

        _unlocked = true;
        UpdateInterlockUi();
        StatusChanged?.Invoke($"Repair Lab UNLOCKED for {_drive.DisplayName}. Confirmation phrase still required before every write.");
    }

    private void UpdateInterlockUi()
    {
        bool hasMedia = _drive is { HasMedia: true, SizeBytes: > 0 };
        bool sysBlocked = IsSystemBlocked;
        bool canWrite = _unlocked && hasMedia && !sysBlocked && !_busy;

        PlanRestoreGptButton.IsEnabled = hasMedia && !_busy;
        PlanRebuildGptButton.IsEnabled = hasMedia && !_busy;
        PlanRebuildMbrButton.IsEnabled = hasMedia && !_busy;
        ExecuteRepairPlanButton.IsEnabled = canWrite && _currentPlan is not null;
        RollbackBackupButton.IsEnabled = canWrite;
        StartCapacityTestButton.IsEnabled = canWrite;
        StartCloneButton.IsEnabled = canWrite;
        StartWipeButton.IsEnabled = canWrite;

        if (sysBlocked)
        {
            InterlockBanner.Background = new SolidColorBrush(Color.FromRgb(0x30, 0x0E, 0x1A));
            InterlockBanner.BorderBrush = (Brush)FindResource("Red");
            InterlockTitleText.Text = $"⛔ OS SYSTEM DISK ({_drive!.DevicePath}) — PERMANENTLY HARD-BLOCKED";
            InterlockTitleText.Foreground = (Brush)FindResource("Red");
            InterlockDetailText.Text = "SpectraDiskManager refuses all Phase 3 writes to the drive hosting Windows. Select a secondary USB/test drive or a .img file instead.";
            ToggleUnlockButton.IsEnabled = false;
            ToggleUnlockButton.Content = "⛔ System Disk Blocked";
        }
        else if (_unlocked && _drive is not null)
        {
            InterlockBanner.Background = new SolidColorBrush(Color.FromRgb(0x36, 0x13, 0x20));
            InterlockBanner.BorderBrush = (Brush)FindResource("Red");
            InterlockTitleText.Text = $"⚠ REPAIR & WRITE LAB UNLOCKED — TARGET: {_drive.DisplayName} ({_drive.DevicePath})";
            InterlockTitleText.Foreground = (Brush)FindResource("Red");
            InterlockDetailText.Text = "Write tools armed. Every operation still requires typing an exact confirmation phrase and automatically creates a CRC-32 .bak backup before partition-table edits.";
            ToggleUnlockButton.IsEnabled = !_busy;
            ToggleUnlockButton.Content = "🔒 Lock Repair Lab";
        }
        else
        {
            InterlockBanner.Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x12, 0x24));
            InterlockBanner.BorderBrush = (Brush)FindResource("Amber");
            InterlockTitleText.Text = "🔒 PHASE 3 REPAIR & WRITE LAB — LOCKED (READ-ONLY SAFE)";
            InterlockTitleText.Foreground = (Brush)FindResource("Amber");
            InterlockDetailText.Text = "Dry-run diff previews work while locked. Click Unlock Repair Lab only when targeting a verified non-system disk or offline .img file.";
            ToggleUnlockButton.IsEnabled = hasMedia && !_busy;
            ToggleUnlockButton.Content = "🔓 Unlock Repair Lab";
        }
    }

    private void OnCreateDamagedGptTestClick(object sender, RoutedEventArgs e)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SpectraDiskManager");
        Directory.CreateDirectory(dir);
        var dlg = new SaveFileDialog
        {
            Title = "Create Safe 16 MiB Damaged-GPT Test Image",
            Filter = "Raw Disk Image (*.img)|*.img",
            InitialDirectory = dir,
            FileName = "SpectraDamagedGptLab.img",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            PracticeImageBuilder.CreateDamagedGpt(dlg.FileName);
            OpenImageRequested?.Invoke(dlg.FileName);
            StatusChanged?.Invoke($"Created Damaged-GPT test image: {dlg.FileName}. Click 'Preview Primary GPT Restore' to inspect the diff!");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), "Could not create test image: " + ex.Message, "Repair Lab", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ========================================================================= A. PARTITION TABLE REPAIR

    private async void OnPlanRestoreGptClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;
        await BuildPlanAsync(() =>
        {
            using var ro = OpenReadOnly(_drive);
            return PartitionRepairPlanner.PlanRestorePrimaryGptFromBackup(ro);
        });
    }

    private async void OnPlanRebuildGptClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;
        var parts = GatherRepairPartitions();
        if (parts.Count == 0)
        {
            MessageBox.Show(Window.GetWindow(this), "No partitions or lost-partition candidates found yet. Run 'Scan Lost Partitions' on the Partitions & Files tab first.", "Repair Lab", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await BuildPlanAsync(() =>
        {
            using var ro = OpenReadOnly(_drive);
            return PartitionRepairPlanner.PlanRebuildGpt(ro, parts);
        });
    }

    private async void OnPlanRebuildMbrClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;
        var parts = GatherRepairPartitions().Take(4).ToList();
        if (parts.Count == 0)
        {
            MessageBox.Show(Window.GetWindow(this), "No partitions or lost-partition candidates available to place into MBR.", "Repair Lab", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await BuildPlanAsync(() =>
        {
            using var ro = OpenReadOnly(_drive);
            return PartitionRepairPlanner.PlanRebuildMbr(ro, parts);
        });
    }

    private List<PartitionEntry> GatherRepairPartitions()
    {
        var list = new List<PartitionEntry>();
        if (_layout is not null)
        {
            foreach (var p in _layout.Partitions)
            {
                if (p.MbrType is byte t && PartitionTypeCatalog.IsExtendedMbrType(t))
                    continue;
                if (p.StartLba > 0 && p.SectorCount > 0)
                    list.Add(p);
            }
        }

        int nextNum = list.Count + 1;
        foreach (var c in _lostCandidates.Where(x => !x.AlreadyInPartitionTable))
        {
            bool overlaps = list.Any(p => c.StartLba <= p.EndLba && c.EndLba >= p.StartLba);
            if (!overlaps)
                list.Add(c.ToVirtualPartition(nextNum++));
        }

        return list.OrderBy(p => p.StartLba).ToList();
    }

    private async Task BuildPlanAsync(Func<RepairPlan> builder)
    {
        _currentPlan = null;
        RepairDiffBox.Text = "Computing non-destructive dry-run diff...";
        try
        {
            var plan = await Task.Run(builder);
            _currentPlan = plan;
            RepairDiffBox.Text = plan.FormatFullPreview();
            RepairStatusText.Text = $"DRY-RUN READY: {plan.Title} — {plan.TotalChangedBytes:N0} byte(s) across {plan.Patches.Count} region(s). Nothing has been written yet.";
            UpdateInterlockUi();
        }
        catch (Exception ex)
        {
            RepairDiffBox.Text = "Cannot build repair plan:\n" + ex.Message;
            RepairStatusText.Text = "Preview failed: " + ex.Message;
            UpdateInterlockUi();
        }
    }

    private async void OnExecuteRepairPlanClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null || _currentPlan is null || !ConfirmWrite(_currentPlan.Title, _currentPlan.Summary + "\n\nAn automatic CRC-32 .bak backup of the original metadata sectors will be saved before writing."))
            return;

        var drive = _drive;
        var plan = _currentPlan;
        string backupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SpectraDiskManager", "Backups");
        _busy = true;
        UpdateInterlockUi();

        try
        {
            var res = await Task.Run(() =>
            {
                using var rw = OpenWritable(drive);
                return PartitionRepairPlanner.ExecutePlan(rw, plan, backupDir);
            });

            RepairStatusText.Text = $"REPAIR APPLIED & VERIFIED ({res.VerifiedLayout.SchemeLabel}, {res.VerifiedLayout.Partitions.Count} partition(s)). Backup saved: {res.BackupPath}";
            StatusChanged?.Invoke($"Partition repair completed on {drive.DisplayName}. Backup saved to {Path.GetFileName(res.BackupPath)}.");
            TargetModified?.Invoke();
            MessageBox.Show(Window.GetWindow(this), $"Repair completed and verified!\n\nScheme: {res.VerifiedLayout.SchemeLabel}\nPartitions: {res.VerifiedLayout.Partitions.Count}\nRollback backup:\n{res.BackupPath}", "Repair Lab — Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            RepairStatusText.Text = "Repair failed: " + ex.Message;
            MessageBox.Show(Window.GetWindow(this), "Repair execution failed: " + ex.Message, "Repair Lab — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            UpdateInterlockUi();
        }
    }

    private async void OnRollbackBackupClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;

        string backupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SpectraDiskManager", "Backups");
        var dlg = new OpenFileDialog
        {
            Title = "Select SpectraDiskManager Pre-Repair Metadata Backup (.bak)",
            Filter = "Metadata Backup (*.bak)|*.bak",
            InitialDirectory = Directory.Exists(backupDir) ? backupDir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            return;

        if (!ConfirmWrite("Rollback Metadata from Backup (.bak)", $"Restores original sectors stored in '{Path.GetFileName(dlg.FileName)}' back onto {_drive.DevicePath}."))
            return;

        var drive = _drive;
        _busy = true;
        UpdateInterlockUi();
        try
        {
            var layout = await Task.Run(() =>
            {
                using var rw = OpenWritable(drive);
                return PartitionRepairPlanner.RollbackFromBackup(rw, dlg.FileName);
            });
            RepairStatusText.Text = $"Rollback completed ({layout.SchemeLabel}).";
            StatusChanged?.Invoke($"Rolled back metadata on {drive.DisplayName} from {Path.GetFileName(dlg.FileName)}.");
            TargetModified?.Invoke();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), "Rollback failed: " + ex.Message, "Repair Lab — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            UpdateInterlockUi();
        }
    }

    // ========================================================================= B. FAKE-CAPACITY TESTER

    private async void OnStartCapacityTestClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;

        var mode = (CapacityModeCombo.SelectedItem as ComboBoxItem)?.Tag as string == "Full"
            ? CapacityTestMode.FullSurfaceVerify
            : CapacityTestMode.QuickProbe;

        if (!ConfirmWrite(
                $"Fake-Capacity Test ({mode})",
                $"DESTRUCTIVE TEST: Writes unique verification blocks to {_drive.DisplayName} ({ByteSize.Format(_drive.SizeBytes)}) to detect counterfeit wrap-around or black-hole flash. ALL EXISTING DATA ON THIS TARGET WILL BE OVERWRITTEN!"))
        {
            return;
        }

        var drive = _drive;
        _opCts?.Cancel();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        _busy = true;
        StopCapacityTestButton.IsEnabled = true;
        UpdateInterlockUi();
        CapVerdictText.Text = "TESTING...";
        CapVerdictText.Foreground = (Brush)FindResource("Cyan");
        CapacityProgressBar.Value = 0;
        CapacityLogBox.Text = $"[{DateTime.Now:HH:mm:ss}] Starting {mode} on {drive.DisplayName} ({ByteSize.Format(drive.SizeBytes)})...\n";

        var progress = new Progress<CapacityTestProgress>(p =>
        {
            CapacityProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            CapSpeedText.Text = $"{ByteSize.FormatRate(p.WriteRateBps)} / {ByteSize.FormatRate(p.ReadRateBps)}";
            CapWrappedText.Text = p.WrappedSectors.ToString("N0", CultureInfo.InvariantCulture);
            CapCorruptText.Text = string.Create(CultureInfo.InvariantCulture, $"{p.CorruptSectors:N0} / {p.IoErrors:N0}");
            StatusChanged?.Invoke($"Capacity test: {p.Phase} ({p.Percent:0.0}%)...");
        });

        try
        {
            var result = await Task.Run(() =>
            {
                using var rw = OpenWritable(drive);
                return FakeCapacityTester.Run(rw, mode, progress, ct);
            }, ct);

            (string label, Brush brush) = result.Verdict switch
            {
                CapacityVerdict.Genuine => ("GENUINE", (Brush)FindResource("Green")),
                CapacityVerdict.FakeCapacityDetected => ("FAKE CAPACITY!", (Brush)FindResource("Red")),
                CapacityVerdict.CorruptOrFailing => ("CORRUPT / BAD", (Brush)FindResource("Amber")),
                _ => ("CANCELLED", (Brush)FindResource("Muted")),
            };
            CapVerdictText.Text = label;
            CapVerdictText.Foreground = brush;
            CapVerdictCard.BorderBrush = brush;
            CapRealText.Text = result.EstimatedRealBytes is long real ? ByteSize.Format(real) : "-";
            CapSpeedText.Text = $"{ByteSize.FormatRate(result.WriteRateBps)} / {ByteSize.FormatRate(result.ReadRateBps)}";
            CapWrappedText.Text = result.WrappedSectors.ToString("N0", CultureInfo.InvariantCulture);
            CapCorruptText.Text = string.Create(CultureInfo.InvariantCulture, $"{result.CorruptSectors:N0} / {result.IoErrors:N0}");
            CapacityLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {result.Summary}\n");
            StatusChanged?.Invoke(result.Summary);
            TargetModified?.Invoke();
        }
        catch (Exception ex)
        {
            CapVerdictText.Text = "ERROR";
            CapVerdictText.Foreground = (Brush)FindResource("Red");
            CapacityLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] Error: {ex.Message}\n");
        }
        finally
        {
            _busy = false;
            StopCapacityTestButton.IsEnabled = false;
            UpdateInterlockUi();
        }
    }

    private void OnStopCapacityTestClick(object sender, RoutedEventArgs e) => _opCts?.Cancel();

    // ========================================================================= C. IMAGE-TO-DISK CLONER

    private void OnBrowseCloneSourceClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Source Disk Image to Clone",
            Filter = "Raw Disk Images (*.img;*.dd;*.raw;*.bin)|*.img;*.dd;*.raw;*.bin|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            CloneSourceBox.Text = dlg.FileName;
    }

    private async void OnStartCloneClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;

        string src = CloneSourceBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
        {
            MessageBox.Show(Window.GetWindow(this), "Select an existing source .img/.dd file first.", "Image Cloner", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_drive.IsImageFile && string.Equals(Path.GetFullPath(src), Path.GetFullPath(_drive.DevicePath), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(Window.GetWindow(this), "Source image and target image cannot be the same file.", "Image Cloner", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long srcLen = new FileInfo(src).Length;
        bool verify = CloneVerifyShaCheck.IsChecked == true;
        bool truncate = CloneAllowTruncateCheck.IsChecked == true;

        if (!ConfirmWrite(
                "Clone Image to Target Drive",
                $"Source: {src} ({ByteSize.Format(srcLen)})\nTarget: {_drive.DisplayName} ({_drive.DevicePath}, {ByteSize.Format(_drive.SizeBytes)})\n\nEVERY SECTOR WRITTEN ON THE TARGET DRIVE WILL BE PERMANENTLY OVERWRITTEN!"))
        {
            return;
        }

        var drive = _drive;
        _opCts?.Cancel();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        _busy = true;
        StopCloneButton.IsEnabled = true;
        UpdateInterlockUi();
        CloneProgressBar.Value = 0;
        CloneLogBox.Text = $"[{DateTime.Now:HH:mm:ss}] Cloning '{Path.GetFileName(src)}' -> {drive.DevicePath}...\n";

        var progress = new Progress<WriteOperationProgress>(p =>
        {
            CloneProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ClonePhaseText.Text = $"{p.Phase} ({p.Percent:0.0}% • {ByteSize.FormatRate(p.RateBytesPerSecond)})";
        });

        try
        {
            var result = await Task.Run(() =>
            {
                using var rw = OpenWritable(drive);
                return ImageCloner.Clone(src, rw, verify, truncate, progress, ct);
            }, ct);

            ClonePhaseText.Text = result.VerifiedMatch ? "Verified Match" : result.Cancelled ? "Cancelled" : "Mismatch / Incomplete";
            CloneLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {result.Summary}\n");
            if (!string.IsNullOrEmpty(result.SourceSha256))
                CloneLogBox.AppendText($"  Source SHA-256: {result.SourceSha256}\n");
            if (!string.IsNullOrEmpty(result.TargetSha256))
                CloneLogBox.AppendText($"  Target SHA-256: {result.TargetSha256}\n");
            StatusChanged?.Invoke(result.Summary);
            TargetModified?.Invoke();
        }
        catch (Exception ex)
        {
            ClonePhaseText.Text = "Error";
            CloneLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] Error: {ex.Message}\n");
        }
        finally
        {
            _busy = false;
            StopCloneButton.IsEnabled = false;
            UpdateInterlockUi();
        }
    }

    private void OnStopCloneClick(object sender, RoutedEventArgs e) => _opCts?.Cancel();

    // ========================================================================= D. SECURE WIPE / HEADER RESET

    private async void OnStartWipeClick(object sender, RoutedEventArgs e)
    {
        if (_drive is null)
            return;

        WipeMode mode = ((WipeModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "FullZero" => WipeMode.FullZeroFill,
            "ZeroVerify" => WipeMode.ZeroAndVerify,
            "FullRandom" => WipeMode.FullRandomFill,
            _ => WipeMode.QuickHeaderReset,
        };

        if (!ConfirmWrite(
                $"Wipe / Sanitize ({mode})",
                $"Target: {_drive.DisplayName} ({_drive.DevicePath}, {ByteSize.Format(_drive.SizeBytes)})\n\nMode: {mode}. THIS CANNOT BE UNDONE!"))
        {
            return;
        }

        var drive = _drive;
        _opCts?.Cancel();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        _busy = true;
        StopWipeButton.IsEnabled = true;
        UpdateInterlockUi();
        WipeProgressBar.Value = 0;
        WipeLogBox.Text = $"[{DateTime.Now:HH:mm:ss}] Starting {mode} on {drive.DevicePath}...\n";

        var progress = new Progress<WriteOperationProgress>(p =>
        {
            WipeProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            WipePhaseText.Text = $"{p.Phase} ({p.Percent:0.0}% • {ByteSize.FormatRate(p.RateBytesPerSecond)})";
        });

        try
        {
            var result = await Task.Run(() =>
            {
                using var rw = OpenWritable(drive);
                return DiskWiper.Wipe(rw, mode, progress, ct);
            }, ct);

            WipePhaseText.Text = result.Completed ? "Complete" : result.Cancelled ? "Cancelled" : "Warning";
            WipeLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {result.Summary}\n");
            StatusChanged?.Invoke(result.Summary);
            TargetModified?.Invoke();
        }
        catch (Exception ex)
        {
            WipePhaseText.Text = "Error";
            WipeLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] Error: {ex.Message}\n");
        }
        finally
        {
            _busy = false;
            StopWipeButton.IsEnabled = false;
            UpdateInterlockUi();
        }
    }

    private void OnStopWipeClick(object sender, RoutedEventArgs e) => _opCts?.Cancel();

    // ========================================================================= HELPERS

    private bool ConfirmWrite(string operationTitle, string warningBody)
    {
        if (_drive is null)
            return false;

        RepairSafetyGuard.EnsureNotSystemDisk(_drive, _volumeLocator);
        string phrase = RepairSafetyGuard.RequiredConfirmationPhrase(_drive);
        string summary = $"Target: {_drive.DisplayName}\nDevice Path: {_drive.DevicePath}\nCapacity: {ByteSize.Format(_drive.SizeBytes)}  •  Bus: {_drive.BusLabel}" +
                         (_drive.VolumeLetters.Count > 0 ? $"\nMounted Volumes (will be dismounted): {string.Join(", ", _drive.VolumeLetters)}" : string.Empty);

        var dlg = new WriteConfirmDialog(operationTitle, summary, warningBody, phrase)
        {
            Owner = Window.GetWindow(this),
        };
        return dlg.ShowDialog() == true;
    }

    private IBlockDevice OpenReadOnly(PhysicalDriveInfo drive)
        => drive.IsImageFile
            ? new FileBlockDevice(drive.DevicePath, drive.LogicalSectorSize)
            : _readOnlyDisks.OpenPhysicalDrive(drive.Index);

    private static IWritableBlockDevice OpenWritable(PhysicalDriveInfo drive)
        => drive.IsImageFile
            ? new FileWritableBlockDevice(drive.DevicePath, drive.LogicalSectorSize)
            : WindowsWritableDisk.Open(drive);
}
