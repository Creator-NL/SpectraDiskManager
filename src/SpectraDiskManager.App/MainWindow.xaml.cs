using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SpectraDiskManager.App.Interop;
using SpectraDiskManager.App.Models;
using SpectraDiskManager.Core.Carving;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Forensics;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Core.Smart;
using SpectraDiskManager.Platform.Windows;

namespace SpectraDiskManager.App;

public partial class MainWindow : Window
{
    private const int TabDriveSmart = 0;
    private const int TabUsbBench = 1;
    private const int TabImager = 2;
    private const int TabPartitions = 3;
    private const int TabCarver = 4;
    private const int TabHex = 5;
    private const int MaxPreviewBytes = 8 * 1024 * 1024;

    private readonly IDriveEnumerator _enumerator = new WindowsDriveEnumerator();
    private readonly ISmartReader _smartReader = new WindowsSmartReader();
    private readonly IUsbDiagnosticsReader _usbDiagnostics = new WindowsUsbDiagnostics();
    private readonly IRawDiskProvider _rawDisks = new WindowsRawDiskProvider();
    private readonly IVolumeLocator _volumeLocator = new WindowsVolumeLocator();
    private readonly DeviceChangeMonitor _hotPlugMonitor = new();

    private readonly ObservableCollection<DriveListItem> _drives = [];
    private readonly List<PhysicalDriveInfo> _openedImages = [];
    private readonly ObservableCollection<SmartRow> _smartRows = [];
    private readonly ObservableCollection<UsbBenchRow> _usbBenchRows = [];
    private readonly ObservableCollection<HotPlugEventRow> _hotPlugRows = [];
    private readonly ObservableCollection<PartitionRow> _partitionRows = [];
    private readonly ObservableCollection<LostPartitionRow> _lostPartitionRows = [];
    private readonly ObservableCollection<FsEntryRow> _fsVisibleRows = [];
    private readonly ObservableCollection<CarvedFileRow> _carvedRows = [];
    private readonly ObservableCollection<SignatureOption> _signatureOptions = [];
    private readonly ObservableCollection<LogRow> _imagerLogs = [];

    private readonly DispatcherTimer _imagerTimer;

    private PhysicalDriveInfo? _selectedDrive;
    private SmartReport? _lastSmartReport;
    private UsbDeviceDiagnostics? _lastDriveUsbDiag;
    private ReadSpeedProfile? _lastSpeedProfile;
    private DiskLayout? _currentLayout;
    private IReadOnlyList<LostPartitionCandidate> _lastLostCandidates = [];
    private PartitionEntry? _browsedPartition;
    private bool _browsedUsingMftCarver;
    private IReadOnlyList<FsEntry> _allFsEntries = [];
    private Dictionary<FsEntry, FileImpactEntry>? _fsImpactMap;
    private IReadOnlyList<FileImpactEntry>? _lastFileImpact;
    private HashResult? _lastHashResult;
    private long _currentHexLba;

    // Active background operations.
    private RescueImager? _activeImager;
    private RescueMap? _activeMap;
    private CancellationTokenSource? _imagerCts;
    private IBlockDevice? _imagerSourceDevice;
    private IImageTarget? _imagerTarget;
    private string? _lastCompletedImagePath;

    private CancellationTokenSource? _fsCts;
    private CancellationTokenSource? _carveCts;
    private CancellationTokenSource? _hashCts;
    private CancellationTokenSource? _lostScanCts;
    private CancellationTokenSource? _speedCts;
    private DateTime _lastAutoHotPlugRefresh = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();

        DriveListBox.ItemsSource = _drives;
        SmartGrid.ItemsSource = _smartRows;
        UsbBenchGrid.ItemsSource = _usbBenchRows;
        HotPlugLogList.ItemsSource = _hotPlugRows;
        PartitionsGrid.ItemsSource = _partitionRows;
        LostPartitionsGrid.ItemsSource = _lostPartitionRows;
        FsEntriesGrid.ItemsSource = _fsVisibleRows;
        CarvedGrid.ItemsSource = _carvedRows;
        ImagerLogList.ItemsSource = _imagerLogs;

        foreach (var sig in SignatureCatalog.CreateAll())
            _signatureOptions.Add(new SignatureOption(sig));
        SignatureListControl.ItemsSource = _signatureOptions;

        Heatmap.CellClicked += OnHeatmapCellClicked;
        PartitionBar.PartitionClicked += OnPartitionBarClicked;
        _hotPlugMonitor.DeviceEvent += OnHotPlugDeviceEvent;
        RepairLab.StatusChanged += SetStatus;
        RepairLab.OpenImageRequested += AddAndSelectImageFile;
        RepairLab.TargetModified += async () =>
        {
            if (_selectedDrive is not null)
            {
                await LoadPartitionsAsync(_selectedDrive);
                await LoadHexAsync(_selectedDrive, _currentHexLba);
            }
        };

        _imagerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _imagerTimer.Tick += (_, _) => PollImagerUi();

        SourceInitialized += (_, _) =>
        {
            DarkTitleBar.Apply(this);
            _hotPlugMonitor.Attach(this);
        };
        Loaded += async (_, _) => await InitializeAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _imagerTimer.Stop();
        _hotPlugMonitor.Dispose();
        _imagerCts?.Cancel();
        _fsCts?.Cancel();
        _carveCts?.Cancel();
        _hashCts?.Cancel();
        _lostScanCts?.Cancel();
        _speedCts?.Cancel();
        RepairLab.CancelRunningOperations();
        base.OnClosing(e);
    }

    private async Task InitializeAsync()
    {
        UpdateElevationBadge();
        await RefreshDrivesAsync();
        await RefreshUsbBenchAsync();
    }

    private void UpdateElevationBadge()
    {
        bool elevated = WindowsEnvironment.IsElevated();
        if (elevated)
        {
            ElevationText.Text = "ADMIN ELEVATED";
            ElevationText.Foreground = (Brush)FindResource("Cyan");
            ElevationBadge.BorderBrush = (Brush)FindResource("Cyan");
            ElevationBadge.Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x25, 0x38));
            ElevationBadge.ToolTip = "Process has Administrator rights required for read-only raw \\\\.\\PhysicalDriveN access.";
        }
        else
        {
            ElevationText.Text = "LIMITED TOKEN";
            ElevationText.Foreground = (Brush)FindResource("Amber");
            ElevationBadge.BorderBrush = (Brush)FindResource("Amber");
            ElevationBadge.Background = new SolidColorBrush(Color.FromRgb(0x36, 0x25, 0x0A));
            ElevationBadge.ToolTip = "Not elevated. Drive enumeration and disk image files work, but raw \\\\.\\PhysicalDriveN access requires Administrator privileges.";
        }
    }

    // ========================================================================= DRIVE RAIL & PRACTICE IMAGE

    private async void OnRefreshDrivesClick(object sender, RoutedEventArgs e)
    {
        await RefreshDrivesAsync();
        await RefreshUsbBenchAsync();
    }

    private async Task RefreshDrivesAsync()
    {
        string? prevPath = _selectedDrive?.DevicePath;
        SetStatus("Enumerating physical drives and USB devices...");
        RefreshDrivesButton.IsEnabled = false;

        try
        {
            var found = await Task.Run(() => _enumerator.EnumerateDrives());
            _drives.Clear();
            foreach (var d in found)
                _drives.Add(new DriveListItem(d));
            foreach (var img in _openedImages)
                _drives.Add(new DriveListItem(img));

            DriveCountText.Text = string.Create(CultureInfo.InvariantCulture, $"{_drives.Count} device{(_drives.Count == 1 ? "" : "s")}");
            var toSelect = _drives.FirstOrDefault(d => string.Equals(d.Info.DevicePath, prevPath, StringComparison.OrdinalIgnoreCase))
                           ?? _drives.FirstOrDefault();
            DriveListBox.SelectedItem = toSelect;
            SetStatus($"Enumerated {found.Count} physical drive(s) and {_openedImages.Count} image file(s).");
        }
        catch (Exception ex)
        {
            SetStatus("Drive enumeration error: " + ex.Message);
        }
        finally
        {
            RefreshDrivesButton.IsEnabled = true;
        }
    }

    private void OnCreatePracticeImageClick(object sender, RoutedEventArgs e)
    {
        string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SpectraDiskManager");
        Directory.CreateDirectory(defaultDir);

        var dlg = new SaveFileDialog
        {
            Title = "Create Safe 16 MiB Synthetic Practice Disk Image",
            Filter = "Raw Disk Image (*.img)|*.img",
            InitialDirectory = defaultDir,
            FileName = "SpectraPracticeLab.img",
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            string imgPath = DevicePathGuard.EnsureSafeOutputPath(dlg.FileName);
            string mapPath = Path.ChangeExtension(imgPath, ".map");
            PracticeImageBuilder.Create(imgPath, mapPath);

            AddAndSelectImageFile(imgPath);
            MapPathBox.Text = mapPath;
            if (_selectedDrive is not null && File.Exists(mapPath))
            {
                _activeMap = RescueMap.Load(mapPath, _selectedDrive.SizeBytes);
                Heatmap.Attach(_activeMap, _selectedDrive.LogicalSectorSize);
                UpdateImagerStatsFromMap(_activeMap);
            }

            MainTabs.SelectedIndex = TabPartitions;
            SetStatus($"Created safe 16 MiB practice image + mapfile at {imgPath}.");
            MessageBox.Show(
                this,
                "Created a safe 16 MiB forensic practice image (plus companion .map):\n" +
                $"{imgPath}\n\n" +
                "Try these features safely without touching your real SSDs:\n" +
                "• Partitions & Files: Browse FAT16/exFAT, click LOGO.PNG / README.TXT for Live Preview, check deleted files\n" +
                "• Scan Lost Partitions: Discover the hidden NTFS partition in unallocated space & mount it read-only\n" +
                "• Deep MFT Carve: Carve NTFS MFT records directly\n" +
                "• Signature Carver: Carve embedded PNG, PDF, DOCX, WAV, and SQLite files with live preview\n" +
                "• Bad-Sector Imager: Inspect the pre-loaded .map heatmap & export bad LBAs\n" +
                "• Drive & S.M.A.R.T.: Run streaming SHA-256 / MD5 hash",
                "SpectraDiskManager — Practice Lab Ready",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not create practice image: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenImageClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open Raw Disk Image (Read-Only)",
            Filter = "Disk Images (*.img;*.dd;*.raw;*.bin)|*.img;*.dd;*.raw;*.bin|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true)
            return;

        AddAndSelectImageFile(dlg.FileName);
    }

    private void AddAndSelectImageFile(string path)
    {
        try
        {
            if (DevicePathGuard.LooksLikeDevicePath(path))
            {
                MessageBox.Show(this, "Device paths are enumerated automatically on the left rail.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string full = Path.GetFullPath(path);
            var fi = new FileInfo(full);
            if (!fi.Exists || fi.Length == 0)
            {
                MessageBox.Show(this, "Selected image file is empty or does not exist.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var existing = _drives.FirstOrDefault(d => string.Equals(d.Info.DevicePath, full, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                DriveListBox.SelectedItem = existing;
                return;
            }

            var info = new PhysicalDriveInfo
            {
                Index = -1,
                DevicePath = full,
                Model = fi.Name,
                Vendor = "Disk Image",
                BusType = StorageBusType.ImageFile,
                MediaKind = MediaKind.ImageFile,
                HasMedia = true,
                SizeBytes = fi.Length,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 512,
            };
            _openedImages.Add(info);
            var item = new DriveListItem(info);
            _drives.Add(item);
            DriveCountText.Text = string.Create(CultureInfo.InvariantCulture, $"{_drives.Count} device{(_drives.Count == 1 ? "" : "s")}");
            DriveListBox.SelectedItem = item;
            SetStatus($"Opened read-only disk image: {fi.Name} ({ByteSize.Format(fi.Length)}).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not open image: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnDriveSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DriveListBox.SelectedItem is not DriveListItem item)
            return;

        _selectedDrive = item.Info;
        RenderDriveIdentity(item.Info);
        PrepareDefaultImagerPaths(item.Info);

        // Reset FS / Carver / Lost-Partition state for the new drive.
        _allFsEntries = [];
        _fsImpactMap = null;
        _lastFileImpact = null;
        _fsVisibleRows.Clear();
        _browsedPartition = null;
        _browsedUsingMftCarver = false;
        CrossCheckBadSectorsButton.IsEnabled = false;
        ExportImpactCsvButton.Visibility = Visibility.Collapsed;
        FsPreviewControl.Clear();
        FsVolumeInfoText.Text = "Select a partition and click Browse File System (or double-click a partition)";
        FsCountText.Text = "0 entries";

        _lostPartitionRows.Clear();
        _lastLostCandidates = [];
        LostPartitionsPanel.Visibility = Visibility.Collapsed;

        _lastDriveUsbDiag = null;
        _lastSpeedProfile = null;
        SpeedChart.Clear();
        SpeedCurveCard.Visibility = Visibility.Collapsed;
        RepairLab.SetTarget(item.Info, null, []);

        _carvedRows.Clear();
        CarvePreviewControl.Clear();
        CarveProgressBar.Value = 0;

        await Task.WhenAll(
            LoadSmartAndBusAsync(item.Info),
            LoadPartitionsAsync(item.Info),
            LoadHexAsync(item.Info, 0));
    }

    private void RenderDriveIdentity(PhysicalDriveInfo d)
    {
        DriveNameText.Text = d.DisplayName;
        DrivePathText.Text = d.DevicePath;
        DriveBusMediaText.Text = $"{d.BusLabel}  •  {d.MediaKind}" + (d.IsSystemDisk ? "  •  OS SYSTEM DISK" : string.Empty);
        DriveSerialText.Text = "Serial: " + (string.IsNullOrWhiteSpace(d.SerialNumber) ? "-" : d.SerialNumber);
        DriveFirmwareText.Text = "Firmware: " + (string.IsNullOrWhiteSpace(d.Firmware) ? "-" : d.Firmware);
        DriveUsbIdText.Text = d.IsImageFile ? "Source: Offline raw disk image" : "USB / Adapter: querying...";
        DriveVolumesText.Text = "Volumes: " + (d.VolumeLetters.Count > 0 ? string.Join(", ", d.VolumeLetters) : "None / unmounted");
        DriveCapacityText.Text = d.HasMedia
            ? $"Capacity: {ByteSize.Format(d.SizeBytes)} ({ByteSize.FormatDecimal(d.SizeBytes)})"
            : "Capacity: No media";
        DriveSectorsText.Text = string.Create(CultureInfo.InvariantCulture, $"Sectors: {d.SectorCount:N0} ({d.LogicalSectorSize}B / {d.PhysicalSectorSize}B)");
    }

    private IBlockDevice OpenDeviceReadOnly(PhysicalDriveInfo drive)
        => drive.IsImageFile
            ? new FileBlockDevice(drive.DevicePath, drive.LogicalSectorSize)
            : _rawDisks.OpenPhysicalDrive(drive.Index);

    // ========================================================================= TAB 0: S.M.A.R.T. & HASHING

    private async void OnRefreshSmartClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is not null)
            await LoadSmartAndBusAsync(_selectedDrive);
    }

    private async Task LoadSmartAndBusAsync(PhysicalDriveInfo drive)
    {
        SmartSourceText.Text = "Querying S.M.A.R.T. (read-only)...";
        SmartSummaryFindingText.Text = string.Empty;
        _smartRows.Clear();

        try
        {
            var smartTask = Task.Run(() => _smartReader.ReadSmart(drive));
            var diagTask = Task.Run(() => _usbDiagnostics.ReadForDrive(drive));
            await Task.WhenAll(smartTask, diagTask);

            if (_selectedDrive?.DevicePath != drive.DevicePath)
                return;

            _lastSmartReport = smartTask.Result;
            RenderSmartReport(smartTask.Result);

            var diag = diagTask.Result;
            _lastDriveUsbDiag = diag;
            var busParts = new List<string>();
            if (diag.VidPid != "-")
                busParts.Add($"USB {diag.VidPid} ({diag.VendorName})");
            if (diag.IsWriteProtected == true)
                busParts.Add("WRITE-PROTECTED");
            if (!string.IsNullOrWhiteSpace(diag.AdapterInfo))
                busParts.Add(diag.AdapterInfo);
            DriveUsbIdText.Text = busParts.Count > 0 ? string.Join("  •  ", busParts) : "Bus: " + drive.BusLabel;
        }
        catch (Exception ex)
        {
            SmartSourceText.Text = "S.M.A.R.T. query error";
            SmartSummaryFindingText.Text = ex.Message;
        }
    }

    private void RenderSmartReport(SmartReport report)
    {
        (string label, Brush brush) = report.Health.Status switch
        {
            HealthStatus.Good => ("GOOD", (Brush)FindResource("Green")),
            HealthStatus.Caution => ("CAUTION", (Brush)FindResource("Amber")),
            HealthStatus.Bad => ("CRITICAL / BAD", (Brush)FindResource("Red")),
            _ => ("UNKNOWN", (Brush)FindResource("Muted")),
        };

        SmartStatusText.Text = label;
        SmartStatusText.Foreground = brush;
        SmartHealthCard.BorderBrush = brush;

        SmartTempText.Text = report.TemperatureCelsius is int t
            ? string.Create(CultureInfo.InvariantCulture, $"{t} °C")
            : "-- °C";
        SmartTempText.Foreground = report.TemperatureCelsius switch
        {
            >= 60 => (Brush)FindResource("Red"),
            >= 50 => (Brush)FindResource("Amber"),
            _ => (Brush)FindResource("Cyan"),
        };

        SmartPohText.Text = report.PowerOnHours is long poh
            ? string.Create(CultureInfo.InvariantCulture, $"{poh:N0} h")
            : "--";

        SmartSourceText.Text = report.Source + (report.PredictFailure == true ? "  [FAILURE PREDICTED]" : string.Empty);
        SmartSummaryFindingText.Text = report.Health.Findings.FirstOrDefault()?.Message ?? report.Note ?? string.Empty;

        var extraFindings = report.Health.Findings.Skip(1).Select(f => $"[{f.Severity.ToString().ToUpperInvariant()}] {f.Message}").ToList();
        if (!string.IsNullOrWhiteSpace(report.Note) && !string.Equals(report.Note, SmartSummaryFindingText.Text, StringComparison.Ordinal))
            extraFindings.Add("[NOTE] " + report.Note);

        if (extraFindings.Count > 0)
        {
            SmartFindingsList.ItemsSource = extraFindings;
            SmartFindingsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            SmartFindingsPanel.Visibility = Visibility.Collapsed;
        }

        _smartRows.Clear();
        if (report.Nvme is not null)
        {
            int idx = 1;
            foreach (var row in report.Nvme.ToRows())
                _smartRows.Add(SmartRow.FromNvme(idx++, row));
        }
        else
        {
            foreach (var attr in report.Attributes)
                _smartRows.Add(SmartRow.FromAta(attr));
        }
    }

    private async void OnHashSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || !_selectedDrive.HasMedia)
            return;

        if (!_selectedDrive.IsImageFile && _selectedDrive.SizeBytes > 32L * 1024 * 1024 * 1024)
        {
            var confirm = MessageBox.Show(
                this,
                $"Hashing {_selectedDrive.DisplayName} ({ByteSize.Format(_selectedDrive.SizeBytes)}) reads the entire drive sequentially (strictly read-only) and may take several minutes.\n\nContinue?",
                "SpectraDiskManager — Forensic Hash",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        await RunHashAsync(_selectedDrive.DevicePath, () => OpenDeviceReadOnly(_selectedDrive));
    }

    private async void OnHashOutputImageClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastCompletedImagePath) || !File.Exists(_lastCompletedImagePath))
            return;

        string path = _lastCompletedImagePath;
        MainTabs.SelectedIndex = TabDriveSmart;
        await RunHashAsync(path, () => new FileBlockDevice(path, 512));
    }

    private async Task RunHashAsync(string targetName, Func<IBlockDevice> openDevice)
    {
        _hashCts?.Cancel();
        _hashCts = new CancellationTokenSource();
        var ct = _hashCts.Token;

        _lastHashResult = null;
        HashResultCard.Visibility = Visibility.Visible;
        CancelHashButton.Visibility = Visibility.Visible;
        SaveHashManifestButton.IsEnabled = false;
        HashDriveButton.IsEnabled = false;
        HashProgressBar.Value = 0;
        string displayName = DevicePathGuard.SafeDisplayFileName(targetName);
        HashTitleText.Text = $"HASHING {displayName} (SHA-256 + MD5)...";
        HashValuesBox.Text = "Streaming read-only pass in progress...";

        var progress = new Progress<HashProgress>(p =>
        {
            HashProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            HashTitleText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"HASHING {displayName} — {ByteSize.Format(p.BytesHashed)} / {ByteSize.Format(p.TotalBytes)} ({p.Percent:0.0}%)");
        });

        try
        {
            var result = await Task.Run(() =>
            {
                using var dev = openDevice();
                using var stream = new BlockDeviceStream(dev) { ZeroFillOnError = true };
                return HashCalculator.Compute(stream, targetName, progress, ct);
            }, ct);

            _lastHashResult = result;
            HashProgressBar.Value = 100;
            string errSuffix = result.ReadErrors > 0
                ? string.Create(CultureInfo.InvariantCulture, $"  •  {result.ReadErrors:N0} bad sector(s) zero-filled")
                : string.Empty;
            HashTitleText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"FORENSIC HASH COMPLETE — {ByteSize.Format(result.BytesHashed)} in {result.Elapsed.TotalSeconds:0.00}s ({ByteSize.FormatRate(result.RateBytesPerSecond)}){errSuffix}");
            HashValuesBox.Text = $"SHA-256: {result.Sha256Hex}\r\nMD5:     {result.Md5Hex}";
            SaveHashManifestButton.IsEnabled = true;
            SetStatus($"Computed SHA-256 & MD5 for {displayName}.");
        }
        catch (OperationCanceledException)
        {
            HashTitleText.Text = "HASH CANCELLED";
            HashValuesBox.Text = "Hash computation was cancelled.";
        }
        catch (Exception ex)
        {
            HashTitleText.Text = "HASH FAILED";
            HashValuesBox.Text = ex.Message;
        }
        finally
        {
            CancelHashButton.Visibility = Visibility.Collapsed;
            HashDriveButton.IsEnabled = true;
        }
    }

    private void OnCancelHashClick(object sender, RoutedEventArgs e) => _hashCts?.Cancel();

    private void OnSaveHashManifestClick(object sender, RoutedEventArgs e)
    {
        if (_lastHashResult is null)
            return;

        var dlg = new SaveFileDialog
        {
            Title = "Save Forensic Hash Manifest",
            Filter = "SHA-256 Manifest (*.sha256;*.txt)|*.sha256;*.txt",
            FileName = DevicePathGuard.SafeDisplayFileName(_lastHashResult.TargetName) + ".sha256",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        File.WriteAllText(dlg.FileName, _lastHashResult.ToManifestText());
        SetStatus("Saved forensic hash manifest to " + dlg.FileName);
    }

    private async void OnRunReadSpeedCurveClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || !_selectedDrive.HasMedia)
            return;

        var drive = _selectedDrive;
        _speedCts?.Cancel();
        _speedCts = new CancellationTokenSource();
        var ct = _speedCts.Token;

        SpeedCurveCard.Visibility = Visibility.Visible;
        CancelSpeedCurveButton.Visibility = Visibility.Visible;
        SpeedCurveButton.IsEnabled = false;
        SpeedChart.Clear();
        SpeedCurveTitleText.Text = $"PROFILING 32 ZONES ACROSS {drive.DisplayName} (STRICTLY READ-ONLY)...";

        var progress = new Progress<ReadSpeedSample>(s =>
        {
            SpeedChart.AddSample(s);
            SpeedCurveTitleText.Text = string.Create(CultureInfo.InvariantCulture, $"PROFILING ZONE {s.ZoneIndex + 1}/32 ({s.PercentPosition:0}%  •  {ByteSize.FormatRate(s.BytesPerSecond)})...");
        });

        try
        {
            var profile = await Task.Run(() =>
            {
                using var dev = OpenDeviceReadOnly(drive);
                return ReadSpeedProfiler.Run(dev, sampleCount: 32, sampleSizeBytes: 512 * 1024, progress, ct);
            }, ct);

            _lastSpeedProfile = profile;
            SpeedChart.SetProfile(profile);
            SpeedCurveTitleText.Text = $"READ-SPEED PROFILE: {profile.Diagnosis}";
            SetStatus($"Read-speed curve complete for {drive.DisplayName}: avg {ByteSize.FormatRate(profile.AverageBytesPerSecond)}, peak {ByteSize.FormatRate(profile.PeakBytesPerSecond)}.");
        }
        catch (OperationCanceledException)
        {
            SpeedCurveTitleText.Text = "READ-SPEED PROFILE CANCELLED";
        }
        catch (Exception ex)
        {
            SpeedCurveTitleText.Text = "READ-SPEED PROFILE ERROR: " + ex.Message;
        }
        finally
        {
            CancelSpeedCurveButton.Visibility = Visibility.Collapsed;
            SpeedCurveButton.IsEnabled = true;
        }
    }

    private void OnCancelSpeedCurveClick(object sender, RoutedEventArgs e) => _speedCts?.Cancel();

    private void OnExportCaseReportClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null)
            return;

        var dlg = new SaveFileDialog
        {
            Title = "Export Complete Forensic & Bench Case Report",
            Filter = "Markdown Report (*.md)|*.md|JSON Data (*.json)|*.json",
            FileName = $"SpectraCase_{(_selectedDrive.Index >= 0 ? "Disk" + _selectedDrive.Index.ToString(CultureInfo.InvariantCulture) : Path.GetFileNameWithoutExtension(_selectedDrive.DevicePath))}_{DateTime.Now:yyyyMMdd_HHmmss}.md",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        var input = new CaseReportInput
        {
            Drive = _selectedDrive,
            Smart = _lastSmartReport,
            UsbDiagnostics = _lastDriveUsbDiag,
            Layout = _currentLayout,
            RescueMap = _activeMap,
            Hash = _lastHashResult,
            SpeedProfile = _lastSpeedProfile,
        };

        bool isJson = dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(dlg.FileName, isJson ? CaseReportBuilder.BuildJson(input) : CaseReportBuilder.BuildMarkdown(input));
        SetStatus("Exported full forensic case report to " + dlg.FileName);
    }

    private void OnExportSmartClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || _lastSmartReport is null)
            return;

        var dlg = new SaveFileDialog
        {
            Title = "Export S.M.A.R.T. Report",
            Filter = "Text Report (*.txt)|*.txt",
            FileName = $"smart_disk_{(_selectedDrive.Index >= 0 ? _selectedDrive.Index.ToString(CultureInfo.InvariantCulture) : "image")}_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        var sb = new StringBuilder();
        sb.AppendLine("SpectraDiskManager Phase 2 (Biohazard Corp) - S.M.A.R.T. Health Report");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Device:    {_selectedDrive.DisplayName} ({_selectedDrive.DevicePath})");
        sb.AppendLine($"Serial:    {_selectedDrive.SerialNumber}");
        sb.AppendLine($"Firmware:  {_selectedDrive.Firmware}");
        sb.AppendLine($"Capacity:  {ByteSize.Format(_selectedDrive.SizeBytes)} ({_selectedDrive.SizeBytes:N0} bytes)");
        sb.AppendLine($"Source:    {_lastSmartReport.Source}");
        sb.AppendLine($"Verdict:   {_lastSmartReport.Health.Status}");
        sb.AppendLine();
        sb.AppendLine("Findings:");
        foreach (var f in _lastSmartReport.Health.Findings)
            sb.AppendLine($"  - [{f.Severity}] {f.Message}");
        sb.AppendLine();
        sb.AppendLine("Attributes:");
        foreach (var row in _smartRows)
            sb.AppendLine($"  {row.Id,-6} {row.Name,-34} Cur={row.Current,-4} Wst={row.Worst,-4} Thr={row.Threshold,-4} Val={row.RawDisplay,-22} Raw={row.RawHex,-12} [{row.Status}]");

        File.WriteAllText(dlg.FileName, sb.ToString());
        SetStatus("Exported S.M.A.R.T. report to " + dlg.FileName);
    }

    // ========================================================================= TAB 1: USB BENCH & DIAGNOSTICS

    private async void OnScanUsbBenchClick(object sender, RoutedEventArgs e) => await RefreshUsbBenchAsync();

    private async Task RefreshUsbBenchAsync()
    {
        ScanUsbBenchButton.IsEnabled = false;
        try
        {
            var items = await Task.Run(() => _usbDiagnostics.EnumerateUsbBenchDevices());
            _usbBenchRows.Clear();
            foreach (var d in items)
                _usbBenchRows.Add(new UsbBenchRow(d));

            if (_usbBenchRows.Count > 0 && UsbBenchGrid.SelectedItem is null)
                UsbBenchGrid.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetStatus("USB bench scan error: " + ex.Message);
        }
        finally
        {
            ScanUsbBenchButton.IsEnabled = true;
        }
    }

    private void OnUsbBenchSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UsbBenchGrid.SelectedItem is not UsbBenchRow row)
            return;

        var d = row.Diagnostics;
        BenchPnpText.Text = "PNP ID: " + d.PnpDeviceId;
        BenchUsbParentText.Text = "USB Parent: " + (d.UsbParentPnpId ?? "(not a USB parent)");
        BenchVpdAdapterText.Text = $"VPD 0x83: {d.VpdIdentifier ?? "-"}   |   Adapter: {d.AdapterInfo ?? "-"}   |   Service: {(string.IsNullOrWhiteSpace(d.Service) ? "-" : d.Service)}";

        if (d.SenseDiagnosis is { } sense)
        {
            BenchSenseTitleText.Text = $"{sense.SenseCode} ({sense.SenseKeyName}) — {sense.Summary}";
            BenchAdviceText.Text = $"{sense.BenchAdvice}\nController Hint: {d.ControllerHint}";
        }
        else
        {
            BenchSenseTitleText.Text = d.StatusSummary;
            BenchAdviceText.Text = d.ControllerHint;
        }
    }

    private void OnDecodeSenseClick(object sender, RoutedEventArgs e)
    {
        var tokens = SenseInputBox.Text.Split([' ', ',', '/', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3
            || !byte.TryParse(tokens[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte sk)
            || !byte.TryParse(tokens[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte asc)
            || !byte.TryParse(tokens[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte ascq))
        {
            MessageBox.Show(this, "Enter 3 hex bytes separated by spaces (e.g. '02 3A 00' or '03 11 00').", "SCSI Sense Decoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var diag = ScsiSenseDecoder.Decode(sk, asc, ascq);
        BenchSenseTitleText.Text = $"[MANUAL DECODE] {diag.SenseCode} ({diag.SenseKeyName}) — {diag.Summary}";
        BenchAdviceText.Text = diag.BenchAdvice;
    }

    private void OnExportBenchReportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export USB & Storage Bench Report",
            Filter = "Text Report (*.txt)|*.txt",
            FileName = $"usb_bench_report_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        var sb = new StringBuilder();
        sb.AppendLine("SpectraDiskManager Phase 2 (Biohazard Corp) - USB & Storage Bench Report");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        foreach (var row in _usbBenchRows)
        {
            var d = row.Diagnostics;
            sb.AppendLine($"[{row.Status}] {row.Name}");
            sb.AppendLine($"  VID:PID:  {row.VidPid} ({row.Vendor})");
            sb.AppendLine($"  Disk:     {row.DiskPath}   WP: {row.WriteProtect}   Service: {d.Service}");
            sb.AppendLine($"  PNP ID:   {d.PnpDeviceId}");
            if (!string.IsNullOrEmpty(d.UsbParentPnpId))
                sb.AppendLine($"  USB Node: {d.UsbParentPnpId}");
            if (!string.IsNullOrEmpty(d.VpdIdentifier))
                sb.AppendLine($"  VPD 0x83: {d.VpdIdentifier}");
            sb.AppendLine($"  Sense:    {row.SenseCode} — {d.SenseDiagnosis?.Summary}");
            sb.AppendLine($"  Hint:     {d.ControllerHint}");
            sb.AppendLine();
        }

        sb.AppendLine("Hot-Plug Timeline:");
        foreach (var h in _hotPlugRows)
            sb.AppendLine($"  {h.Time}  [{h.EventType,-8}]  {h.VidPid,-10}  {h.Message}");

        File.WriteAllText(dlg.FileName, sb.ToString());
        SetStatus("Exported USB bench report to " + dlg.FileName);
    }

    private void OnHotPlugDeviceEvent(HotPlugEvent evt)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            _hotPlugRows.Add(new HotPlugEventRow(evt));
            if (_hotPlugRows.Count > 400)
                _hotPlugRows.RemoveAt(0);
            HotPlugLogList.ScrollIntoView(_hotPlugRows[^1]);

            if (AutoRefreshHotPlugCheck.IsChecked == true && _activeImager is null)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastAutoHotPlugRefresh).TotalMilliseconds >= 1500)
                {
                    _lastAutoHotPlugRefresh = now;
                    await Task.Delay(500); // Give Windows PnP a moment to settle LUN creation.
                    await RefreshDrivesAsync();
                    await RefreshUsbBenchAsync();
                }
            }
        });
    }

    private void OnClearHotPlugLogClick(object sender, RoutedEventArgs e) => _hotPlugRows.Clear();

    // ========================================================================= TAB 2: BAD-SECTOR IMAGER

    private void PrepareDefaultImagerPaths(PhysicalDriveInfo drive)
    {
        if (_activeImager is not null)
            return;

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string safeName = drive.Index >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"PhysicalDrive{drive.Index}")
            : Path.GetFileNameWithoutExtension(drive.DevicePath);
        string basePath = Path.Combine(docs, "SpectraDiskManager", safeName);
        ImagePathBox.Text = basePath + ".img";
        MapPathBox.Text = basePath + ".map";

        _activeMap = drive.HasMedia && drive.SizeBytes > 0 ? new RescueMap(drive.SizeBytes) : null;
        Heatmap.Attach(_activeMap, drive.LogicalSectorSize);
        UpdateImagerStats(null);
    }

    private void OnScanOnlyToggled(object sender, RoutedEventArgs e)
    {
        bool scanOnly = ScanOnlyCheck.IsChecked == true;
        ImagePathBox.IsEnabled = !scanOnly;
        BrowseImageButton.IsEnabled = !scanOnly;
    }

    private void OnBrowseImagePathClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Choose Destination Raw Disk Image",
            Filter = "Raw Disk Image (*.img;*.dd)|*.img;*.dd|All Files (*.*)|*.*",
            FileName = Path.GetFileName(ImagePathBox.Text),
        };
        if (dlg.ShowDialog(this) != true)
            return;

        ImagePathBox.Text = dlg.FileName;
        if (string.IsNullOrWhiteSpace(MapPathBox.Text))
            MapPathBox.Text = Path.ChangeExtension(dlg.FileName, ".map");
    }

    private void OnBrowseMapPathClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Choose Rescue Mapfile (GNU ddrescue compatible)",
            Filter = "Rescue Mapfile (*.map;*.log)|*.map;*.log|All Files (*.*)|*.*",
            OverwritePrompt = false,
            FileName = Path.GetFileName(MapPathBox.Text),
        };
        if (dlg.ShowDialog(this) == true)
            MapPathBox.Text = dlg.FileName;
    }

    private void OnLoadMapClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || !_selectedDrive.HasMedia || _selectedDrive.SizeBytes <= 0)
        {
            MessageBox.Show(this, "Select a drive with valid media first.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Load GNU ddrescue Compatible Mapfile",
            Filter = "Rescue Mapfile (*.map;*.log)|*.map;*.log|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var map = RescueMap.Load(dlg.FileName, _selectedDrive.SizeBytes);
            MapPathBox.Text = dlg.FileName;
            _activeMap = map;
            Heatmap.Attach(map, _selectedDrive.LogicalSectorSize);
            ImagerPhaseText.Text = $"Loaded map: {map.CurrentPhase} (pass {map.CurrentPass})";
            UpdateImagerStatsFromMap(map);
            AppendImagerLog(ImagingLogLevel.Success, $"Loaded mapfile '{Path.GetFileName(dlg.FileName)}' ({ByteSize.Format(map.BytesWith(BlockStatus.Finished))} already rescued).");
            SetStatus("Rescue map loaded — press Start / Resume Imaging to continue.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not load rescue map: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnExportBadLbasClick(object sender, RoutedEventArgs e)
    {
        if (_activeMap is null || _selectedDrive is null)
        {
            MessageBox.Show(this, "No active rescue map is loaded.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export Bad-Sector LBA Ranges",
            Filter = "CSV Spreadsheet (*.csv)|*.csv|JSON Report (*.json)|*.json",
            FileName = "bad_sectors.csv",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        int sectorSize = Math.Max(512, _selectedDrive.LogicalSectorSize);
        bool isJson = dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        string content = isJson
            ? BadSectorAnalyzer.ExportJson(_activeMap, sectorSize, includeUnfinished: true)
            : BadSectorAnalyzer.ExportCsv(_activeMap, sectorSize, includeUnfinished: true);

        File.WriteAllText(dlg.FileName, content);
        SetStatus("Exported bad-sector LBA list to " + dlg.FileName);
    }

    private async void OnStartImagingClick(object sender, RoutedEventArgs e)
    {
        if (_activeImager is not null)
            return;
        if (_selectedDrive is null || !_selectedDrive.HasMedia)
        {
            MessageBox.Show(this, "Select a physical drive or disk image with valid media first.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool scanOnly = ScanOnlyCheck.IsChecked == true;
        string imgPath = ImagePathBox.Text.Trim();
        string mapPath = MapPathBox.Text.Trim();

        if (!scanOnly && !EnsureSafeDestination(imgPath))
            return;
        if (!string.IsNullOrWhiteSpace(mapPath) && !EnsureSafeDestination(mapPath))
            return;

        var drive = _selectedDrive;
        int copyBlock = GetComboTagInt(BlockSizeCombo, 128 * 1024);
        int retries = GetComboTagInt(RetriesCombo, 1);
        int slowMs = GetComboTagInt(SlowSkipCombo, 0);
        int maxConsec = GetComboTagInt(MaxConsecErrorsCombo, 50);

        var options = new ImagingOptions
        {
            CopyBlockSize = copyBlock,
            SkipOnError = SkipOnErrorCheck.IsChecked == true,
            ReversePass1 = ReversePass1Check.IsChecked == true,
            SlowReadThreshold = slowMs > 0 ? TimeSpan.FromMilliseconds(slowMs) : null,
            MaxConsecutiveErrors = maxConsec,
            Trim = TrimCheck.IsChecked == true,
            Scrape = ScrapeCheck.IsChecked == true,
            RetryPasses = retries,
            Description = $"{drive.DevicePath} -> {(scanOnly ? "SCAN-ONLY" : imgPath)}",
        };

        try
        {
            _imagerSourceDevice = OpenDeviceReadOnly(drive);
            RescueMap map;
            if (!string.IsNullOrWhiteSpace(mapPath) && File.Exists(mapPath))
            {
                map = RescueMap.Load(mapPath, _imagerSourceDevice.Length);
                AppendImagerLog(ImagingLogLevel.Info, $"Resuming from existing mapfile: {mapPath}");
            }
            else
            {
                map = new RescueMap(_imagerSourceDevice.Length);
            }

            if (!string.IsNullOrWhiteSpace(mapPath))
            {
                string? mapDir = Path.GetDirectoryName(Path.GetFullPath(mapPath));
                if (!string.IsNullOrEmpty(mapDir))
                    Directory.CreateDirectory(mapDir);
            }

            _imagerTarget = scanOnly ? new NullImageTarget() : new FileImageTarget(imgPath, _imagerSourceDevice.Length);
            _activeMap = map;
            Heatmap.Attach(map, _imagerSourceDevice.SectorSize);

            var imager = new RescueImager(_imagerSourceDevice, _imagerTarget, map, options, string.IsNullOrWhiteSpace(mapPath) ? null : mapPath);
            imager.Log += (_, log) => Dispatcher.BeginInvoke(() => AppendImagerLog(log.Level, log.Message));
            _activeImager = imager;
            _imagerCts = new CancellationTokenSource();

            SetImagingUiState(running: true);
            _imagerTimer.Start();
            SetStatus($"Imaging {drive.DevicePath}...");

            var result = await imager.RunAsync(_imagerCts.Token);

            _imagerTimer.Stop();
            UpdateImagerStats(result.Final);
            Heatmap.Refresh(force: true);

            if (!scanOnly && File.Exists(imgPath))
            {
                _lastCompletedImagePath = imgPath;
                OpenOutputImageButton.IsEnabled = true;
                HashOutputImageButton.IsEnabled = true;
            }

            SetStatus(result.Cancelled
                ? "Imaging paused and mapfile saved."
                : result.Error is not null
                    ? "Imaging failed: " + result.Error.Message
                    : $"Imaging complete: {result.Final.PercentRescued:0.00}% rescued.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Cannot start imaging: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
            AppendImagerLog(ImagingLogLevel.Error, ex.Message);
        }
        finally
        {
            _imagerTimer.Stop();
            _activeImager = null;
            _imagerCts?.Dispose();
            _imagerCts = null;
            _imagerTarget?.Dispose();
            _imagerTarget = null;
            _imagerSourceDevice?.Dispose();
            _imagerSourceDevice = null;
            SetImagingUiState(running: false);
        }
    }

    private void OnPauseImagingClick(object sender, RoutedEventArgs e)
    {
        if (_imagerCts is null || _imagerCts.IsCancellationRequested)
            return;
        PauseImagingButton.IsEnabled = false;
        ImagerPhaseText.Text = "Pausing and flushing mapfile...";
        _imagerCts.Cancel();
    }

    private void OnOpenOutputImageClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastCompletedImagePath) && File.Exists(_lastCompletedImagePath))
        {
            AddAndSelectImageFile(_lastCompletedImagePath);
            MainTabs.SelectedIndex = TabPartitions;
        }
    }

    private void SetImagingUiState(bool running)
    {
        StartImagingButton.IsEnabled = !running;
        PauseImagingButton.IsEnabled = running;
        LoadMapButton.IsEnabled = !running;
        ScanOnlyCheck.IsEnabled = !running;
        BlockSizeCombo.IsEnabled = !running;
        RetriesCombo.IsEnabled = !running;
        ReversePass1Check.IsEnabled = !running;
        SlowSkipCombo.IsEnabled = !running;
        MaxConsecErrorsCombo.IsEnabled = !running;
        DriveListBox.IsEnabled = !running;
    }

    private void PollImagerUi()
    {
        if (_activeImager is null)
            return;
        UpdateImagerStats(_activeImager.GetProgress());
        Heatmap.Refresh();
    }

    private void UpdateImagerStats(ImagingProgress? p)
    {
        if (p is null)
        {
            if (_activeMap is not null)
                UpdateImagerStatsFromMap(_activeMap);
            return;
        }

        ImagerPhaseText.Text = p.PhaseLabel;
        ImagerProgressBar.Value = Math.Clamp(p.PercentRescued, 0, 100);
        StatRescuedText.Text = string.Create(CultureInfo.InvariantCulture, $"{p.PercentRescued:0.00}%");
        StatRescuedBytesText.Text = ByteSize.Format(p.Rescued);
        StatRateText.Text = ByteSize.FormatRate(p.AverageRate);
        StatElapsedText.Text = p.Elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        StatNonTriedText.Text = ByteSize.Format(p.NonTried);
        StatTrimScrapeText.Text = $"{ByteSize.Format(p.NonTrimmed)} / {ByteSize.Format(p.NonScraped)}";
        StatSlowSkipsText.Text = string.Create(CultureInfo.InvariantCulture, $"Slow skips: {p.SlowReadSkips:N0}");
        StatBadBytesText.Text = ByteSize.Format(p.Bad);
        StatBadAreasText.Text = string.Create(CultureInfo.InvariantCulture, $"{p.BadAreas:N0} bad area{(p.BadAreas == 1 ? "" : "s")}");
        StatErrorsText.Text = p.ReadErrors.ToString("N0", CultureInfo.InvariantCulture);
        StatHeadPosText.Text = string.Create(CultureInfo.InvariantCulture, $"Pos: 0x{p.CurrentPosition:X}");
    }

    private void UpdateImagerStatsFromMap(RescueMap map)
    {
        long rescued = map.BytesWith(BlockStatus.Finished);
        double pct = map.DeviceSize <= 0 ? 0 : rescued * 100.0 / map.DeviceSize;
        ImagerProgressBar.Value = Math.Clamp(pct, 0, 100);
        StatRescuedText.Text = string.Create(CultureInfo.InvariantCulture, $"{pct:0.00}%");
        StatRescuedBytesText.Text = ByteSize.Format(rescued);
        StatNonTriedText.Text = ByteSize.Format(map.BytesWith(BlockStatus.NonTried));
        StatTrimScrapeText.Text = $"{ByteSize.Format(map.BytesWith(BlockStatus.NonTrimmed))} / {ByteSize.Format(map.BytesWith(BlockStatus.NonScraped))}";
        StatSlowSkipsText.Text = "Slow skips: 0";
        StatBadBytesText.Text = ByteSize.Format(map.BytesWith(BlockStatus.BadSector));
        StatBadAreasText.Text = string.Create(CultureInfo.InvariantCulture, $"{map.CountBlocks(BlockStatus.BadSector):N0} bad areas");
        StatHeadPosText.Text = string.Create(CultureInfo.InvariantCulture, $"Pos: 0x{map.CurrentPosition:X}");
    }

    private void AppendImagerLog(ImagingLogLevel level, string message)
    {
        _imagerLogs.Add(new LogRow(DateTime.Now, level, message));
        if (_imagerLogs.Count > 500)
            _imagerLogs.RemoveAt(0);
        ImagerLogList.ScrollIntoView(_imagerLogs[^1]);
    }

    private async void OnHeatmapCellClicked(long byteOffset)
    {
        if (_selectedDrive is null)
            return;
        long lba = byteOffset / Math.Max(512, _selectedDrive.LogicalSectorSize);
        MainTabs.SelectedIndex = TabHex;
        await LoadHexAsync(_selectedDrive, lba);
    }

    // ========================================================================= TAB 3: PARTITIONS, LOST SCAN, MFT CARVE & FILES

    private async Task LoadPartitionsAsync(PhysicalDriveInfo drive)
    {
        _partitionRows.Clear();
        _currentLayout = null;
        PartitionBar.SetLayout(null);
        CarveScopeCombo.ItemsSource = null;
        PartitionSchemeText.Text = "Reading partition table (read-only)...";
        PartitionIdText.Text = string.Empty;
        PartitionNotesText.Text = string.Empty;
        DeepMftCarveButton.IsEnabled = drive.HasMedia && drive.SizeBytes > 0;
        ScanLostPartitionsButton.IsEnabled = drive.HasMedia && drive.SizeBytes > 0;

        if (!drive.HasMedia || drive.SizeBytes <= 0)
        {
            PartitionSchemeText.Text = "No media present";
            return;
        }

        try
        {
            var layout = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device) { ZeroFillOnError = true };
                return PartitionTableReader.Read(stream, device.SectorSize);
            });

            if (_selectedDrive?.DevicePath != drive.DevicePath)
                return;

            _currentLayout = layout;
            PartitionSchemeText.Text = layout.SchemeLabel;
            PartitionIdText.Text = layout.DiskGuid is Guid g
                ? "Disk GUID: " + g.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant()
                : layout.MbrDiskSignature is uint sig
                    ? "MBR Signature: 0x" + sig.ToString("X8", CultureInfo.InvariantCulture)
                    : string.Empty;
            PartitionNotesText.Text = string.Join("  |  ", layout.Notes);

            foreach (var p in layout.Partitions)
                _partitionRows.Add(new PartitionRow(p));

            PartitionBar.SetLayout(layout);
            PopulateCarveScopes(drive, layout);
            RepairLab.UpdateCandidates(layout, _lastLostCandidates);
        }
        catch (Exception ex)
        {
            PartitionSchemeText.Text = "Could not read partition table";
            PartitionNotesText.Text = ex.Message;
            PopulateCarveScopes(drive, null);
        }
    }

    private void PopulateCarveScopes(PhysicalDriveInfo drive, DiskLayout? layout)
    {
        var scopes = new List<CarveScopeOption>();
        if (drive.SizeBytes > 0)
        {
            scopes.Add(new CarveScopeOption
            {
                Label = $"Whole Drive / Image ({ByteSize.Format(drive.SizeBytes)})",
                StartOffset = 0,
                Length = drive.SizeBytes,
            });
        }

        if (layout is not null)
        {
            foreach (var p in layout.Partitions)
            {
                if (p.MbrType is byte t && PartitionTypeCatalog.IsExtendedMbrType(t))
                    continue;
                string name = string.IsNullOrWhiteSpace(p.Name) ? FileSystemDetector.Describe(p.FileSystem) : p.Name;
                scopes.Add(new CarveScopeOption
                {
                    Label = $"Partition {p.Number}: {name} ({ByteSize.Format(p.SizeBytes)})",
                    StartOffset = p.OffsetBytes,
                    Length = p.SizeBytes,
                });
            }

            int gapIndex = 1;
            foreach (var gap in layout.Unallocated)
            {
                scopes.Add(new CarveScopeOption
                {
                    Label = $"Unallocated Gap {gapIndex++} @ LBA {gap.StartLba:N0} ({ByteSize.Format(gap.SizeBytes)})",
                    StartOffset = gap.OffsetBytes,
                    Length = gap.SizeBytes,
                });
            }
        }

        CarveScopeCombo.ItemsSource = scopes;
        if (scopes.Count > 0)
            CarveScopeCombo.SelectedIndex = 0;
    }

    private void OnPartitionBarClicked(PartitionEntry entry)
    {
        var match = _partitionRows.FirstOrDefault(r => r.Entry.Number == entry.Number && r.Entry.StartLba == entry.StartLba);
        if (match is not null)
            PartitionsGrid.SelectedItem = match;
    }

    private void OnPartitionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PartitionRow? row = PartitionsGrid.SelectedItem as PartitionRow;
        bool hasSelection = row is not null;
        BrowseFsButton.IsEnabled = row?.IsBrowsable == true;
        InspectPartitionHexButton.IsEnabled = hasSelection;
        SendPartitionToCarverButton.IsEnabled = hasSelection;
    }

    private async void OnPartitionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PartitionsGrid.SelectedItem is PartitionRow row && row.IsBrowsable)
            await BrowsePartitionAsync(row.Entry, useDeepMftCarver: false);
    }

    private async void OnBrowseFsClick(object sender, RoutedEventArgs e)
    {
        if (PartitionsGrid.SelectedItem is PartitionRow row)
            await BrowsePartitionAsync(row.Entry, useDeepMftCarver: false);
    }

    private async void OnDeepMftCarveClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || !_selectedDrive.HasMedia)
            return;

        PartitionEntry target = PartitionsGrid.SelectedItem is PartitionRow row
            ? row.Entry
            : new PartitionEntry
            {
                Number = 0,
                Scheme = PartitionScheme.None,
                StartLba = 0,
                SectorCount = _selectedDrive.SectorCount,
                SectorSize = _selectedDrive.LogicalSectorSize,
                Name = "Whole Device (Deep MFT Carve)",
                FileSystem = FileSystemKind.Ntfs,
            };

        await BrowsePartitionAsync(target, useDeepMftCarver: true);
    }

    private async void OnScanLostPartitionsClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || !_selectedDrive.HasMedia)
            return;

        var drive = _selectedDrive;
        var existing = _currentLayout;
        _lostScanCts?.Cancel();
        _lostScanCts = new CancellationTokenSource();
        var ct = _lostScanCts.Token;

        _lostPartitionRows.Clear();
        LostPartitionsPanel.Visibility = Visibility.Visible;
        MountLostCandidateButton.IsEnabled = false;
        ScanLostPartitionsButton.IsEnabled = false;
        LostPartitionsHeaderText.Text = "SCANNING FOR LOST / ORPHANED PARTITIONS (0%)...";

        var progress = new Progress<double>(pct =>
        {
            LostPartitionsHeaderText.Text = string.Create(CultureInfo.InvariantCulture, $"SCANNING FOR LOST / ORPHANED PARTITIONS ({pct:0.0}%)...");
        });

        try
        {
            var found = await Task.Run(() =>
            {
                using var dev = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(dev) { ZeroFillOnError = true };
                return LostPartitionScanner.Scan(stream, dev.SectorSize, 0, existing, progress, ct);
            }, ct);

            _lastLostCandidates = found;
            foreach (var c in found)
                _lostPartitionRows.Add(new LostPartitionRow(c));
            RepairLab.UpdateCandidates(_currentLayout, found);

            int orphanCount = found.Count(c => !c.AlreadyInPartitionTable);
            LostPartitionsHeaderText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"FOUND {found.Count:N0} VOLUME HEADER(S) — {orphanCount:N0} LOST / ORPHANED (DOUBLE-CLICK TO BROWSE READ-ONLY)");
            SetStatus($"Lost partition scan found {orphanCount:N0} orphaned volume(s) and {found.Count - orphanCount:N0} existing volume(s).");
        }
        catch (OperationCanceledException)
        {
            LostPartitionsHeaderText.Text = "LOST PARTITION SCAN CANCELLED";
        }
        catch (Exception ex)
        {
            LostPartitionsHeaderText.Text = "LOST PARTITION SCAN ERROR: " + ex.Message;
        }
        finally
        {
            ScanLostPartitionsButton.IsEnabled = true;
        }
    }

    private void OnLostCandidateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MountLostCandidateButton.IsEnabled = LostPartitionsGrid.SelectedItem is LostPartitionRow r
                                             && FileSystemDetector.IsBrowsable(r.Candidate.FileSystem);
    }

    private async void OnLostCandidateDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LostPartitionsGrid.SelectedItem is LostPartitionRow r && FileSystemDetector.IsBrowsable(r.Candidate.FileSystem))
            await BrowsePartitionAsync(r.Candidate.ToVirtualPartition(99), useDeepMftCarver: false);
    }

    private async void OnMountLostCandidateClick(object sender, RoutedEventArgs e)
    {
        if (LostPartitionsGrid.SelectedItem is LostPartitionRow r && FileSystemDetector.IsBrowsable(r.Candidate.FileSystem))
            await BrowsePartitionAsync(r.Candidate.ToVirtualPartition(99), useDeepMftCarver: false);
    }

    private void OnCloseLostPanelClick(object sender, RoutedEventArgs e)
    {
        _lostScanCts?.Cancel();
        LostPartitionsPanel.Visibility = Visibility.Collapsed;
    }

    private async void OnInspectPartitionHexClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || PartitionsGrid.SelectedItem is not PartitionRow row)
            return;
        MainTabs.SelectedIndex = TabHex;
        await LoadHexAsync(_selectedDrive, row.Entry.StartLba);
    }

    private void OnSendPartitionToCarverClick(object sender, RoutedEventArgs e)
    {
        if (PartitionsGrid.SelectedItem is not PartitionRow row)
            return;

        if (CarveScopeCombo.ItemsSource is IEnumerable<CarveScopeOption> scopes)
        {
            var match = scopes.FirstOrDefault(s => s.StartOffset == row.Entry.OffsetBytes && s.Length == row.Entry.SizeBytes);
            if (match is not null)
                CarveScopeCombo.SelectedItem = match;
        }

        MainTabs.SelectedIndex = TabCarver;
    }

    private async Task BrowsePartitionAsync(PartitionEntry partition, bool useDeepMftCarver)
    {
        if (_selectedDrive is null)
            return;

        _fsCts?.Cancel();
        _fsCts = new CancellationTokenSource();
        var ct = _fsCts.Token;
        var drive = _selectedDrive;

        _browsedPartition = partition;
        _browsedUsingMftCarver = useDeepMftCarver;
        _allFsEntries = [];
        _fsImpactMap = null;
        _lastFileImpact = null;
        _fsVisibleRows.Clear();
        FsPreviewControl.Clear();
        StopFsScanButton.Visibility = Visibility.Visible;
        BrowseFsButton.IsEnabled = false;
        ExtractFsButton.IsEnabled = false;
        CrossCheckBadSectorsButton.IsEnabled = false;
        ExportImpactCsvButton.Visibility = Visibility.Collapsed;
        FsVolumeInfoText.Text = useDeepMftCarver
            ? $"Deep-carving NTFS MFT records from LBA {partition.StartLba:N0} (read-only)..."
            : $"Scanning {FileSystemDetector.Describe(partition.FileSystem)} @ LBA {partition.StartLba:N0} (read-only)...";

        var scanOptions = new FsScanOptions
        {
            IncludeDeleted = FsIncludeDeletedCheck.IsChecked == true,
            IncludeSystemFiles = FsIncludeSystemCheck.IsChecked == true,
        };

        var progress = new Progress<int>(count =>
        {
            FsCountText.Text = string.Create(CultureInfo.InvariantCulture, $"{count:N0} scanned...");
        });

        try
        {
            var (label, details, entries) = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device, partition.OffsetBytes, partition.SizeBytes) { ZeroFillOnError = true };
                IFileSystemReader reader = useDeepMftCarver
                    ? new NtfsMftCarver(stream)
                    : FileSystemOpener.TryOpen(stream)
                      ?? throw new InvalidDataException($"Partition at LBA {partition.StartLba:N0} could not be opened as NTFS, FAT, or exFAT.");
                var list = reader.ReadEntries(scanOptions, progress, ct);
                string summary = string.Join("  •  ", reader.Details.Take(3).Select(kv => $"{kv.Key}: {kv.Value}"));
                return (reader.VolumeLabel, summary, list);
            }, ct);

            _allFsEntries = entries;
            FsVolumeInfoText.Text = (string.IsNullOrWhiteSpace(label) ? $"LBA {partition.StartLba:N0}" : label) + "  •  " + details;
            CrossCheckBadSectorsButton.IsEnabled = entries.Count > 0;
            ApplyFsFilter();
            SetStatus($"Loaded {entries.Count:N0} file-system entries (read-only).");
        }
        catch (OperationCanceledException)
        {
            FsVolumeInfoText.Text = "File system scan cancelled.";
        }
        catch (Exception ex)
        {
            FsVolumeInfoText.Text = "Error: " + ex.Message;
            MessageBox.Show(this, "Could not browse file system: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StopFsScanButton.Visibility = Visibility.Collapsed;
            BrowseFsButton.IsEnabled = PartitionsGrid.SelectedItem is PartitionRow r && r.IsBrowsable;
        }
    }

    private void OnCrossCheckBadSectorsClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || _browsedPartition is null || _allFsEntries.Count == 0)
            return;

        RescueMap? map = _activeMap;
        if (map is null || map.BytesWith(BlockStatus.Finished) == 0)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select Rescue Mapfile (.map) for Bad-Sector Impact Check",
                Filter = "Rescue Mapfile (*.map;*.log)|*.map;*.log|All Files (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) != true)
                return;
            try
            {
                map = RescueMap.Load(dlg.FileName, _selectedDrive.SizeBytes);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not load rescue map: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        var impacts = BadSectorAnalyzer.AnalyzeFileImpact(map, _browsedPartition, _allFsEntries);
        _lastFileImpact = impacts;
        _fsImpactMap = impacts.ToDictionary(x => x.Entry, x => x);
        ExportImpactCsvButton.Visibility = Visibility.Visible;
        ApplyFsFilter();

        int damaged = impacts.Count(i => i.Status == FileImpactStatus.Damaged);
        int incomplete = impacts.Count(i => i.Status == FileImpactStatus.Incomplete);
        int clean = impacts.Count(i => i.Status == FileImpactStatus.Clean && !i.Entry.IsDirectory);
        SetStatus($"Bad-sector impact check: {clean:N0} clean, {damaged:N0} damaged, {incomplete:N0} incomplete.");
    }

    private void OnExportImpactCsvClick(object sender, RoutedEventArgs e)
    {
        if (_lastFileImpact is null)
            return;

        var dlg = new SaveFileDialog
        {
            Title = "Export File Integrity Impact Report",
            Filter = "CSV Spreadsheet (*.csv)|*.csv",
            FileName = "file_bad_sector_impact.csv",
        };
        if (dlg.ShowDialog(this) != true || !EnsureSafeDestination(dlg.FileName))
            return;

        File.WriteAllText(dlg.FileName, BadSectorAnalyzer.ExportFileImpactCsv(_lastFileImpact));
        SetStatus("Exported file integrity impact CSV to " + dlg.FileName);
    }

    private void OnStopFsScanClick(object sender, RoutedEventArgs e) => _fsCts?.Cancel();

    private void OnFsFilterChanged(object sender, RoutedEventArgs e) => ApplyFsFilter();

    private void ApplyFsFilter()
    {
        string query = FsFilterBox.Text.Trim();
        bool deletedOnly = FsDeletedOnlyCheck.IsChecked == true;
        bool filesOnly = FsFilesOnlyCheck.IsChecked == true;

        _fsVisibleRows.Clear();
        int shown = 0;
        foreach (var entry in _allFsEntries)
        {
            if (deletedOnly && !entry.IsDeleted)
                continue;
            if (filesOnly && entry.IsDirectory)
                continue;
            if (query.Length > 0
                && !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FileImpactEntry? impact = _fsImpactMap is not null && _fsImpactMap.TryGetValue(entry, out var imp) ? imp : null;
            _fsVisibleRows.Add(new FsEntryRow(entry, impact));
            shown++;
            if (shown >= 50_000)
                break;
        }

        int deletedCount = _allFsEntries.Count(e => e.IsDeleted);
        FsCountText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"Showing {shown:N0} / {_allFsEntries.Count:N0} ({deletedCount:N0} deleted)");
    }

    private async void OnFsEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ExtractFsButton.IsEnabled = FsEntriesGrid.SelectedItems.Cast<FsEntryRow>().Any(r => r.Entry.CanExtract);

        if (_selectedDrive is null || _browsedPartition is null || FsEntriesGrid.SelectedItem is not FsEntryRow row)
        {
            FsPreviewControl.Clear();
            return;
        }

        if (row.Entry.IsDirectory || !row.Entry.CanExtract || row.Entry.Size == 0)
        {
            FsPreviewControl.Clear(row.Entry.IsDirectory ? "Directory selected" : "0-byte or unallocated entry");
            return;
        }

        var drive = _selectedDrive;
        var part = _browsedPartition;
        var entry = row.Entry;
        bool useMftCarver = _browsedUsingMftCarver;

        try
        {
            byte[] data = await Task.Run(() =>
            {
                using var dev = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(dev, part.OffsetBytes, part.SizeBytes) { ZeroFillOnError = true };
                IFileSystemReader reader = useMftCarver
                    ? new NtfsMftCarver(stream)
                    : FileSystemOpener.TryOpen(stream)
                      ?? new NtfsMftCarver(stream);

                using var ms = new MemoryStream((int)Math.Min(entry.Size, MaxPreviewBytes));
                var capped = entry.Size > MaxPreviewBytes ? new FsEntry
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    Size = MaxPreviewBytes,
                    Extents = entry.Extents,
                    ResidentData = entry.ResidentData,
                } : entry;
                reader.Extract(capped, ms, CancellationToken.None);
                return ms.ToArray();
            });

            long firstOff = entry.Extents.Count > 0 && !entry.Extents[0].IsSparse ? part.OffsetBytes + entry.Extents[0].VolumeOffset : 0;
            FsPreviewControl.ShowBytes(entry.Name, entry.Extension, data, firstOff);
        }
        catch (Exception ex)
        {
            FsPreviewControl.ShowMessage("Preview failed", ex.Message);
        }
    }

    private async void OnExtractFsClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || _browsedPartition is null)
            return;

        var selected = FsEntriesGrid.SelectedItems.Cast<FsEntryRow>().Select(r => r.Entry).Where(x => x.CanExtract).ToList();
        if (selected.Count == 0)
            return;

        string? targetFolder = PickFolder("Choose Destination Folder for Extracted Files (Different Drive Recommended)");
        if (targetFolder is null || !EnsureSafeDestination(targetFolder))
            return;

        var drive = _selectedDrive;
        var partition = _browsedPartition;
        bool useMftCarver = _browsedUsingMftCarver;
        ExtractFsButton.IsEnabled = false;
        SetStatus($"Extracting {selected.Count:N0} file(s)...");

        try
        {
            int extracted = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device, partition.OffsetBytes, partition.SizeBytes) { ZeroFillOnError = true };
                IFileSystemReader reader = useMftCarver
                    ? new NtfsMftCarver(stream)
                    : FileSystemOpener.TryOpen(stream)
                      ?? throw new InvalidDataException("Could not reopen partition for extraction.");

                int count = 0;
                foreach (var entry in selected)
                {
                    string rel = SanitizeRelativePath(entry.Path);
                    string dest = Path.Combine(targetFolder, rel);
                    string? dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    dest = MakeUniquePath(dest);
                    using var outFs = File.Create(dest);
                    reader.Extract(entry, outFs, CancellationToken.None);
                    count++;
                }

                return count;
            });

            SetStatus($"Extracted {extracted:N0} file(s) to {targetFolder}.");
            MessageBox.Show(this, $"Extracted {extracted:N0} file(s) to:\n{targetFolder}", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Extraction failed: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ExtractFsButton.IsEnabled = FsEntriesGrid.SelectedItems.Cast<FsEntryRow>().Any(r => r.Entry.CanExtract);
        }
    }

    // ========================================================================= TAB 4: SIGNATURE CARVER

    private void OnCarveSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var opt in _signatureOptions)
            opt.IsSelected = true;
    }

    private void OnCarveSelectNoneClick(object sender, RoutedEventArgs e)
    {
        foreach (var opt in _signatureOptions)
            opt.IsSelected = false;
    }

    private void OnCarveSelectCategoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string cat })
            return;
        foreach (var opt in _signatureOptions)
        {
            opt.IsSelected = cat == "Media"
                ? opt.Category is "Audio" or "Video"
                : string.Equals(opt.Category, cat, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async void OnStartCarveClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || CarveScopeCombo.SelectedItem is not CarveScopeOption scope)
        {
            MessageBox.Show(this, "Select a drive/image and target scope first.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var activeSigs = _signatureOptions.Where(o => o.IsSelected).Select(o => o.Signature).ToList();
        if (activeSigs.Count == 0)
        {
            MessageBox.Show(this, "Select at least one file signature to carve.", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!long.TryParse(CarveMaxMbBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long maxMb) || maxMb < 1)
            maxMb = 256;
        foreach (var sig in activeSigs)
            sig.MaxSize = maxMb * 1024L * 1024L;

        var drive = _selectedDrive;
        int sectorSize = Math.Max(512, drive.LogicalSectorSize);
        var options = new CarveOptions
        {
            Signatures = activeSigs,
            SectorAligned = CarveSectorAlignedCheck.IsChecked == true,
            Alignment = sectorSize,
            SkipCarvedData = CarveSkipInteriorCheck.IsChecked == true,
            BaseOffset = scope.StartOffset,
        };

        _carvedRows.Clear();
        CarvePreviewControl.Clear();
        CarveProgressBar.Value = 0;
        _carveCts?.Cancel();
        _carveCts = new CancellationTokenSource();
        var ct = _carveCts.Token;

        StartCarveButton.IsEnabled = false;
        StopCarveButton.IsEnabled = true;
        ExtractCarvedSelectedButton.IsEnabled = false;
        ExtractCarvedAllButton.IsEnabled = false;
        CarveStatusText.Text = $"Carving {scope.Label}...";

        var pendingBatch = new List<CarvedFileRow>();
        object batchGate = new();
        var progress = new Progress<CarveProgress>(p =>
        {
            CarveProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            CarveStatusText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"Scanned {ByteSize.Format(p.Scanned)} / {ByteSize.Format(p.Total)} ({p.Percent:0.0}%)  •  {p.Found:N0} candidate(s)");
            FlushCarvedBatch(pendingBatch, batchGate);
        });

        try
        {
            var results = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device, scope.StartOffset, scope.Length) { ZeroFillOnError = true };
                return SignatureCarver.Scan(
                    stream,
                    options,
                    progress,
                    hit =>
                    {
                        lock (batchGate)
                            pendingBatch.Add(new CarvedFileRow(hit, sectorSize));
                    },
                    ct);
            }, ct);

            FlushCarvedBatch(pendingBatch, batchGate);
            CarveStatusText.Text = string.Create(CultureInfo.InvariantCulture, $"Carve complete — found {results.Count:N0} file candidate(s).");
            SetStatus($"Signature carve completed: {results.Count:N0} candidate(s) found.");
        }
        catch (OperationCanceledException)
        {
            FlushCarvedBatch(pendingBatch, batchGate);
            CarveStatusText.Text = string.Create(CultureInfo.InvariantCulture, $"Carve stopped — {_carvedRows.Count:N0} candidate(s) found so far.");
        }
        catch (Exception ex)
        {
            CarveStatusText.Text = "Carve error: " + ex.Message;
            MessageBox.Show(this, "Signature carve failed: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StartCarveButton.IsEnabled = true;
            StopCarveButton.IsEnabled = false;
            ExtractCarvedAllButton.IsEnabled = _carvedRows.Count > 0;
            ExtractCarvedSelectedButton.IsEnabled = CarvedGrid.SelectedItems.Count > 0;
        }
    }

    private void FlushCarvedBatch(List<CarvedFileRow> batch, object gate)
    {
        List<CarvedFileRow> copy;
        lock (gate)
        {
            if (batch.Count == 0)
                return;
            copy = new List<CarvedFileRow>(batch);
            batch.Clear();
        }

        foreach (var row in copy)
            _carvedRows.Add(row);
    }

    private void OnStopCarveClick(object sender, RoutedEventArgs e) => _carveCts?.Cancel();

    private async void OnCarvedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ExtractCarvedSelectedButton.IsEnabled = CarvedGrid.SelectedItems.Count > 0;
        if (_selectedDrive is null || CarvedGrid.SelectedItem is not CarvedFileRow row)
        {
            CarvePreviewControl.Clear();
            return;
        }

        var drive = _selectedDrive;
        long offset = row.File.AbsoluteOffset;
        int len = (int)Math.Min(MaxPreviewBytes, row.File.Length);
        try
        {
            byte[] data = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device) { ZeroFillOnError = true };
                var buf = new byte[len];
                int n = stream.ReadAtMost(offset, buf);
                return n == len ? buf : buf[..n];
            });
            CarvePreviewControl.ShowBytes(row.SuggestedName, row.File.Extension, data, offset);
        }
        catch (Exception ex)
        {
            CarvePreviewControl.ShowMessage("Preview failed", ex.Message);
        }
    }

    private async void OnExtractCarvedSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = CarvedGrid.SelectedItems.Cast<CarvedFileRow>().ToList();
        await ExtractCarvedAsync(items);
    }

    private async void OnExtractCarvedAllClick(object sender, RoutedEventArgs e)
    {
        await ExtractCarvedAsync(_carvedRows.ToList());
    }

    private async Task ExtractCarvedAsync(List<CarvedFileRow> items)
    {
        if (_selectedDrive is null || items.Count == 0)
            return;

        string? folder = PickFolder("Choose Destination Folder for Carved Files");
        if (folder is null || !EnsureSafeDestination(folder))
            return;

        var drive = _selectedDrive;
        SetStatus($"Carving & writing {items.Count:N0} file(s)...");
        ExtractCarvedSelectedButton.IsEnabled = false;
        ExtractCarvedAllButton.IsEnabled = false;

        try
        {
            int done = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                using var stream = new BlockDeviceStream(device) { ZeroFillOnError = true };
                int count = 0;
                foreach (var row in items)
                {
                    string catDir = Path.Combine(folder, row.Category);
                    Directory.CreateDirectory(catDir);
                    string dest = MakeUniquePath(Path.Combine(catDir, row.SuggestedName));
                    var absFile = row.File with { Offset = row.File.AbsoluteOffset };
                    using var outFs = File.Create(dest);
                    SignatureCarver.Extract(stream, absFile, outFs, CancellationToken.None);
                    count++;
                }

                return count;
            });

            SetStatus($"Extracted {done:N0} carved file(s) to {folder}.");
            MessageBox.Show(this, $"Extracted {done:N0} carved file(s) to:\n{folder}", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Carve extraction failed: " + ex.Message, "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ExtractCarvedAllButton.IsEnabled = _carvedRows.Count > 0;
            ExtractCarvedSelectedButton.IsEnabled = CarvedGrid.SelectedItems.Count > 0;
        }
    }

    // ========================================================================= TAB 5: RAW HEX INSPECTOR

    private async void OnHexReadClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null)
            return;
        if (!TryParseLba(HexLbaBox.Text, out long lba))
        {
            MessageBox.Show(this, "Enter a valid non-negative LBA (decimal or 0x hex).", "SpectraDiskManager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await LoadHexAsync(_selectedDrive, lba);
    }

    private void OnHexLbaKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            OnHexReadClick(sender, e);
    }

    private async void OnHexStepClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is null || sender is not Button { Tag: string raw })
            return;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long delta))
            await LoadHexAsync(_selectedDrive, Math.Max(0, _currentHexLba + delta));
    }

    private async void OnHexJumpMbrClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is not null)
            await LoadHexAsync(_selectedDrive, 0);
    }

    private async void OnHexJumpGptClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is not null)
            await LoadHexAsync(_selectedDrive, 1);
    }

    private async void OnHexJumpLastClick(object sender, RoutedEventArgs e)
    {
        if (_selectedDrive is not null && _selectedDrive.SectorCount > 0)
            await LoadHexAsync(_selectedDrive, _selectedDrive.SectorCount - 1);
    }

    private async void OnHexSectorCountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selectedDrive is not null && IsLoaded)
            await LoadHexAsync(_selectedDrive, _currentHexLba);
    }

    private async Task LoadHexAsync(PhysicalDriveInfo drive, long lba)
    {
        if (!drive.HasMedia || drive.SizeBytes <= 0)
        {
            HexInfoText.Text = "No media present.";
            HexDumpBox.Text = string.Empty;
            return;
        }

        long maxLba = Math.Max(0, drive.SectorCount - 1);
        lba = Math.Clamp(lba, 0, maxLba);
        _currentHexLba = lba;
        HexLbaBox.Text = lba.ToString(CultureInfo.InvariantCulture);
        int sectorCount = GetComboTagInt(HexSectorCountCombo, 1);

        try
        {
            var (text, error, byteOffset, readBytes) = await Task.Run(() =>
            {
                using var device = OpenDeviceReadOnly(drive);
                int sec = device.SectorSize;
                long off = lba * sec;
                long maxBytes = BlockDeviceGuard.AlignUp(device.Length, sec) - off;
                int len = (int)Math.Min((long)sectorCount * sec, maxBytes);
                if (len <= 0)
                    return (string.Empty, "Offset is beyond end of device.", off, 0);

                var buffer = new byte[len];
                var res = device.Read(off, buffer);
                if (!res.IsSuccess)
                    return (string.Empty, $"Read error [code {res.ErrorCode}]: {res.ErrorMessage}", off, 0);

                return (HexFormatter.Format(buffer, off), (string?)null, off, len);
            });

            if (_selectedDrive?.DevicePath != drive.DevicePath)
                return;

            string owner = DescribeLbaOwner(lba);
            if (error is not null)
            {
                HexInfoText.Text = string.Create(CultureInfo.InvariantCulture, $"LBA {lba:N0} (0x{byteOffset:X})  •  {owner}  •  {error}");
                HexDumpBox.Text = $"[UNREADABLE SECTOR]\n{error}";
            }
            else
            {
                HexInfoText.Text = string.Create(CultureInfo.InvariantCulture, $"LBA {lba:N0} (byte 0x{byteOffset:X})  •  {readBytes:N0} bytes  •  {owner}");
                HexDumpBox.Text = text;
            }
        }
        catch (Exception ex)
        {
            HexInfoText.Text = "Raw read failed: " + ex.Message;
            HexDumpBox.Text = ex.Message;
        }
    }

    private string DescribeLbaOwner(long lba)
    {
        if (lba == 0)
            return "LBA 0 (MBR / Boot Sector)";
        if (_currentLayout is null)
            return "Raw disk region";
        if (_currentLayout.Scheme == PartitionScheme.Gpt && lba == 1)
            return "Primary GPT Header";
        if (_currentLayout.BackupGpt is { } b && lba == b.CurrentLba)
            return "Backup GPT Header";
        var part = _currentLayout.Partitions.FirstOrDefault(p => lba >= p.StartLba && lba <= p.EndLba);
        if (part is not null)
            return $"Partition {part.Number} ({FileSystemDetector.Describe(part.FileSystem)})";
        return "Unallocated / Metadata";
    }

    // ========================================================================= SAFETY & HELPERS

    private bool EnsureSafeDestination(string path)
    {
        try
        {
            string full = DevicePathGuard.EnsureSafeOutputPath(path);
            if (_selectedDrive is { Index: >= 0 } src)
            {
                var destDisks = _volumeLocator.GetPhysicalDrivesForPath(full);
                if (destDisks.Contains(src.Index))
                {
                    MessageBox.Show(
                        this,
                        $"Safety block: '{full}' is located on PhysicalDrive{src.Index}, which is the currently selected source disk.\n\n" +
                        "Writing recovered images, mapfiles, or extracted files onto the source drive risks overwriting recoverable data and causes circular I/O.\n" +
                        "Please select a destination folder on a different drive.",
                        "SpectraDiskManager — Source Drive Protection",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SpectraDiskManager — Unsafe Destination", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private string? PickFolder(string description)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
    }

    private static bool TryParseLba(string text, out long lba)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out lba) && lba >= 0;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out lba) && lba >= 0;
    }

    private static int GetComboTagInt(ComboBox combo, int fallback)
    {
        if (combo.SelectedItem is ComboBoxItem { Tag: string s } && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        return fallback;
    }

    private static string SanitizeRelativePath(string fsPath)
    {
        char[] bad = Path.GetInvalidFileNameChars();
        var segments = fsPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg is "." or "..")
                continue;
            var sb = new StringBuilder(seg.Length);
            foreach (char c in seg)
                sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            string s = sb.ToString().Trim();
            if (s.Length > 0)
                clean.Add(s);
        }

        return clean.Count == 0 ? "recovered.bin" : Path.Combine(clean.ToArray());
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path))
            return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 10_000; i++)
        {
            string candidate = Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"{name}_{i}{ext}"));
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }

    private void SetStatus(string text) => StatusText.Text = text;
}
