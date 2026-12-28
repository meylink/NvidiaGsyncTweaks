using System.Diagnostics;
using System.Runtime.InteropServices;
using NvidiaGsyncTweaks.Model;
using NvidiaGsyncTweaks.Services;

namespace NvidiaGsyncTweaks.Native;

/// <summary>The primary display as seen by <see cref="CapRelease"/>: full-screen windows, the real refresh rate and mode changes.</summary>
internal sealed unsafe partial class PrimaryScreen : ICapScreen
{
    // ---- user32 / dwmapi ----
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        public fixed char szDevice[32];
    }

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    private const int WS_CAPTION = 0x00C00000, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x08000000;
    private const uint DWMWA_CLOAKED = 14, MONITOR_DEFAULTTOPRIMARY = 1;

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial int GetWindowRect(nint hwnd, RECT* rect);
    [LibraryImport("user32.dll")] private static partial int IsWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int IsIconic(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int IsZoomed(nint hwnd);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")] private static partial int GetWindowLong(nint hwnd, int index);
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")] private static partial int GetClassName(nint hwnd, char* name, int max);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromWindow(nint hwnd, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static partial int GetMonitorInfo(nint monitor, MONITORINFOEXW* info);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint hwnd, uint attribute, void* value, uint size);

    // ---- gdi32 (kernel display thunks): wait for the real vertical blank ----
    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_OPENADAPTERFROMGDIDISPLAYNAME
    {
        public fixed char DeviceName[32];
        public uint hAdapter, LuidLow;
        public int LuidHigh;
        public uint VidPnSourceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_WAITFORVERTICALBLANKEVENT { public uint hAdapter, hDevice, VidPnSourceId; }

    [LibraryImport("gdi32.dll")] private static partial int D3DKMTOpenAdapterFromGdiDisplayName(D3DKMT_OPENADAPTERFROMGDIDISPLAYNAME* p);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTWaitForVerticalBlankEvent(D3DKMT_WAITFORVERTICALBLANKEVENT* p);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTCloseAdapter(uint* hAdapter);

    private static readonly string[] ShellClasses =
    [
        "Progman", "WorkerW", "Shell_TrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "MultitaskingViewFrame", "ForegroundStaging",
    ];

    private static bool TryPrimary(out MONITORINFOEXW info)
    {
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        bool ok = GetMonitorInfo(MonitorFromWindow(0, MONITOR_DEFAULTTOPRIMARY), &mi) != 0;
        info = mi;
        return ok;
    }

    private static bool CoversPrimary(nint hwnd)
    {
        RECT r;
        if (GetWindowRect(hwnd, &r) == 0 || !TryPrimary(out var mi)) return false;
        var m = mi.rcMonitor;
        if (r.Left > m.Left || r.Top > m.Top || r.Right < m.Right || r.Bottom < m.Bottom) return false;
        // an ordinary maximized window also covers the screen when the taskbar hides itself
        return (GetWindowLong(hwnd, GWL_STYLE) & WS_CAPTION) != WS_CAPTION || IsZoomed(hwnd) == 0;
    }

    public VrrFlags Vrr() => NvApi.GetPrimaryVrrFlags();

    public nint ForegroundFullscreen() => ForegroundApp() is var h && h != 0 && CoversPrimary(h) ? h : 0;

    public nint ForegroundApp()
    {
        nint h = GetForegroundWindow();
        if (h == 0 || IsWindowVisible(h) == 0 || IsIconic(h) != 0) return 0;
        if ((GetWindowLong(h, GWL_EXSTYLE) & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return 0;   // overlays
        char* name = stackalloc char[256];
        int n = GetClassName(h, name, 256);
        return ShellClasses.Contains(new string(name, 0, Math.Max(n, 0))) ? 0 : h;
    }

    public bool IsOpen(nint hwnd)
    {
        if (IsWindow(hwnd) == 0 || IsWindowVisible(hwnd) == 0) return false;
        int cloaked = 0;
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    public bool StillOwnsScreen(nint hwnd) => IsOpen(hwnd) && (IsIconic(hwnd) != 0 || CoversPrimary(hwnd));

    /// <summary>The cap stored for a present NVIDIA adapter (readable as a standard user).</summary>
    public double CapHz() => DisplayAdapters.Enumerate()
        .Where(a => a.VendorId == 0x10DE && a.DriverKey.Length > 0)
        .Select(a => new RegistryStore(@"SYSTEM\CurrentControlSet\Control\Class\" + a.DriverKey).Read([Catalog.MaxRefreshCap])[Catalog.MaxRefreshCap] ?? 0)
        .DefaultIfEmpty(0u).Max() / 1000.0;

    public bool HdrOn() => DisplayModes.HdrOn();

    public int ModeHz() => DisplayModes.Current()?.Hz ?? 0;

    public string? Release()
    {
        int mode = ModeHz();
        if (mode <= 0) return "the refresh rate of Windows is unknown";

        // The app ("Release now") and the background watcher must not overlap: one would clear the rate while the other still needs it.
        using var turn = new Mutex(false, @"Local\NvidiaGsyncTweaks.Release");
        try { if (!turn.WaitOne(5000)) return "another release is running"; }
        catch (AbandonedMutexException) { /* the other process ended - it is our turn */ }
        string? error = null, clearError = null;
        try
        {
            error = NvApi.SetPrimaryVirtualRefresh((uint)mode * 1000);
            if (error is null) Thread.Sleep(1000);
        }
        finally
        {
            // must not stay set: the driver would keep the display at this rate and games could not use VRR
            for (int i = 0; i < 2; i++)
                if ((clearError = NvApi.SetPrimaryVirtualRefresh(0)) is null) break;
            turn.ReleaseMutex();
        }
        return error ?? (clearError is null ? null : "could not be cleared: " + clearError);
    }

    /// <summary>Clears a rate that <see cref="Release"/> left behind because its process was ended in that second. True when there was one.</summary>
    public bool ClearLeftover() =>
        ModeHz() is > 0 and var mode && NvApi.GetPrimaryVirtualRefresh() == (uint)mode * 1000 && NvApi.SetPrimaryVirtualRefresh(0) is null;

    public double MeasureHz()
    {
        double hz = 0;
        // own thread: the wait does not return while the monitor sleeps
        var t = new Thread(() => { try { hz = Measure(); } catch { /* unknown */ } }) { IsBackground = true, Priority = ThreadPriority.Highest };
        t.Start();
        return t.Join(4000) ? hz : 0;
    }

    private static double Measure()
    {
        if (!TryPrimary(out var mi)) return 0;
        D3DKMT_OPENADAPTERFROMGDIDISPLAYNAME open = default;
        for (int i = 0; i < 32; i++) open.DeviceName[i] = mi.szDevice[i];
        if (D3DKMTOpenAdapterFromGdiDisplayName(&open) != 0) return 0;
        try
        {
            var wait = new D3DKMT_WAITFORVERTICALBLANKEVENT { hAdapter = open.hAdapter, VidPnSourceId = open.VidPnSourceId };
            var ms = new double[48];
            if (D3DKMTWaitForVerticalBlankEvent(&wait) != 0) return 0;
            long last = Stopwatch.GetTimestamp();
            for (int i = 0; i < ms.Length; i++)
            {
                if (D3DKMTWaitForVerticalBlankEvent(&wait) != 0) return 0;
                long now = Stopwatch.GetTimestamp();
                ms[i] = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
                last = now;
            }
            return CapRelease.HzFromIntervals(ms);
        }
        finally { D3DKMTCloseAdapter(&open.hAdapter); }
    }
}
