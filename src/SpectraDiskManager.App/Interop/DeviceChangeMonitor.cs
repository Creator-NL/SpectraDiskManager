using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SpectraDiskManager.Core.Diagnostics;

namespace SpectraDiskManager.App.Interop;

public enum HotPlugEventKind
{
    UsbArrived,
    UsbRemoved,
    DiskArrived,
    DiskRemoved,
    BusChanged,
}

public sealed record HotPlugEvent(
    DateTime Timestamp,
    HotPlugEventKind Kind,
    string VidPid,
    string VendorName,
    string DevicePath,
    string Summary);

/// <summary>
/// Read-only Windows WM_DEVICECHANGE listener for USB and Disk device arrival/removal events.
/// Logs exact millisecond timestamps and extracts VID/PID from device interface paths on the bench.
/// </summary>
internal sealed class DeviceChangeMonitor : IDisposable
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007;
    private const int DbtDevTypDeviceInterface = 5;
    private const uint DeviceNotifyWindowHandle = 0x00000000;

    private static readonly Guid GuidDevInterfaceDisk = new("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");
    private static readonly Guid GuidDevInterfaceUsbDevice = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private HwndSource? _source;
    private IntPtr _usbNotify;
    private IntPtr _diskNotify;
    private DateTime _lastBusChange = DateTime.MinValue;

    public event Action<HotPlugEvent>? DeviceEvent;

    public void Attach(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        _usbNotify = RegisterInterface(hwnd, GuidDevInterfaceUsbDevice);
        _diskNotify = RegisterInterface(hwnd, GuidDevInterfaceDisk);
    }

    public void Dispose()
    {
        _source?.RemoveHook(WndProc);
        _source = null;

        if (_usbNotify != IntPtr.Zero)
        {
            _ = UnregisterDeviceNotification(_usbNotify);
            _usbNotify = IntPtr.Zero;
        }

        if (_diskNotify != IntPtr.Zero)
        {
            _ = UnregisterDeviceNotification(_diskNotify);
            _diskNotify = IntPtr.Zero;
        }
    }

    private static IntPtr RegisterInterface(IntPtr hwnd, Guid classGuid)
    {
        var filter = new DevBroadcastDeviceInterface
        {
            Size = Marshal.SizeOf<DevBroadcastDeviceInterface>(),
            DeviceType = DbtDevTypDeviceInterface,
            ClassGuid = classGuid,
        };

        IntPtr mem = Marshal.AllocHGlobal(filter.Size);
        try
        {
            Marshal.StructureToPtr(filter, mem, fDeleteOld: false);
            return RegisterDeviceNotificationW(hwnd, mem, DeviceNotifyWindowHandle);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmDeviceChange)
            return IntPtr.Zero;

        int evt = wParam.ToInt32();
        if (evt is DbtDeviceArrival or DbtDeviceRemoveComplete && lParam != IntPtr.Zero)
        {
            int devType = Marshal.ReadInt32(lParam, 4);
            if (devType == DbtDevTypDeviceInterface)
            {
                var hdr = Marshal.PtrToStructure<DevBroadcastDeviceInterface>(lParam);
                string devPath = Marshal.PtrToStringUni(IntPtr.Add(lParam, 28)) ?? string.Empty;
                bool isDisk = hdr.ClassGuid == GuidDevInterfaceDisk;
                bool arrived = evt == DbtDeviceArrival;

                UsbVendorCatalog.TryParseVidPid(devPath, out string vid, out string pid);
                string vidPid = !string.IsNullOrEmpty(vid) ? $"{vid}:{pid}" : "-";
                string vendor = !string.IsNullOrEmpty(vid) ? UsbVendorCatalog.LookupVendor(vid) : (isDisk ? "Storage Disk" : "USB Device");

                var kind = (isDisk, arrived) switch
                {
                    (true, true) => HotPlugEventKind.DiskArrived,
                    (true, false) => HotPlugEventKind.DiskRemoved,
                    (false, true) => HotPlugEventKind.UsbArrived,
                    (false, false) => HotPlugEventKind.UsbRemoved,
                };

                string summary = kind switch
                {
                    HotPlugEventKind.UsbArrived => $"USB device connected ({vendor}) — probing controller...",
                    HotPlugEventKind.UsbRemoved => $"USB device disconnected ({vendor}) — if unexpected, check 5V/3.3V rail or USB data traces",
                    HotPlugEventKind.DiskArrived => $"Physical disk LUN mounted ({vendor})",
                    HotPlugEventKind.DiskRemoved => $"Physical disk LUN removed ({vendor})",
                    _ => "Bus topology changed",
                };

                DeviceEvent?.Invoke(new HotPlugEvent(DateTime.Now, kind, vidPid, vendor, devPath, summary));
            }
        }
        else if (evt == DbtDevNodesChanged)
        {
            // Debounce bursty PnP node refreshes.
            var now = DateTime.Now;
            if ((now - _lastBusChange).TotalMilliseconds >= 1200)
            {
                _lastBusChange = now;
                DeviceEvent?.Invoke(new HotPlugEvent(now, HotPlugEventKind.BusChanged, "-", "PnP Manager", string.Empty, "Windows PnP device tree changed (re-enumeration / driver state update)"));
            }
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastDeviceInterface
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
        public short Name;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, IntPtr notificationFilter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);
}
