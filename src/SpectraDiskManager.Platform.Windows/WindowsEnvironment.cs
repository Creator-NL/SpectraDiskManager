using System.Runtime.InteropServices;

namespace SpectraDiskManager.Platform.Windows;

/// <summary>Read-only runtime environment checks for the Windows host.</summary>
public static class WindowsEnvironment
{
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsUserAnAdmin();

    public static bool IsElevated()
    {
        try
        {
            return IsUserAnAdmin();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
