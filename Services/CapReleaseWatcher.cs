using System.Diagnostics;
using Microsoft.Win32;
using NvidiaGsyncTweaks.Model;
using NvidiaGsyncTweaks.Native;

namespace NvidiaGsyncTweaks.Services;

/// <summary>
/// Runs <see cref="CapRelease"/> in the background: the same exe, headless, as a standard user, started with Windows (HKCU Run).
/// The driver reads its registry values only when it starts, so the cap cannot be lifted there when a game closes.
/// </summary>
internal static class CapReleaseWatcher
{
    public const string Switch = "--release-cap-watcher";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "NvidiaGsyncTweaks.CapRelease";
    private const string MutexName = @"Local\NvidiaGsyncTweaks.CapRelease";
    private const string StopName = @"Local\NvidiaGsyncTweaks.CapRelease.Stop";
    private static readonly Lock LogLock = new();

    public static string LogFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NvidiaGsyncTweaks", "cap-release.log");

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunName) is string;
        }
    }

    /// <summary>Turns the watcher on (now and at sign-in) or off.</summary>
    public static void SetEnabled(bool on)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" {Switch}");
            else k.DeleteValue(RunName, throwOnMissingValue: false);
        }
        if (on) EnsureRunning();
        else if (EventWaitHandle.TryOpenExisting(StopName, out var stop)) using (stop) stop.Set();
    }

    /// <summary>Called when the app starts: the exe may have been moved or updated since the watcher was turned on.</summary>
    public static void EnsureRunning()
    {
        if (!IsEnabled || Environment.ProcessPath is not { } exe) return;
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(RunName, $"\"{exe}\" {Switch}");
        if (Mutex.TryOpenExisting(MutexName, out var running)) { running.Dispose(); return; }
        Process.Start(new ProcessStartInfo(exe, Switch) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory })?.Dispose();
    }

    /// <summary>The headless process. Ends when the watcher is turned off.</summary>
    public static int Run()
    {
        using var single = new Mutex(true, MutexName, out bool first);
        if (!first) return 0;
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);
        var screen = new PrimaryScreen();
        var release = new CapRelease(screen, Log);
        Log("Watcher started");
        if (screen.ClearLeftover()) Log("Cleared a virtual refresh rate that was still set");
        do
        {
            try { release.Tick(DateTime.UtcNow); }
            catch (Exception ex) { Log("Error: " + ex.Message); }
        }
        while (!stop.WaitOne(1000));
        Log("Watcher stopped");
        return 0;
    }

    /// <summary>"Release now": does it at once and reports what the display does afterwards.</summary>
    public static (bool Ok, string Message) ReleaseNow()
    {
        var screen = new PrimaryScreen();
        double cap = screen.CapHz(), before = screen.MeasureHz();
        int mode = screen.ModeHz();
        if (before <= 0) return (false, "The real refresh rate of the primary display could not be measured.");

        if (!CapRelease.IsHeld(cap, mode, before))
            return (true, $"Nothing to release. Measured {before:0} Hz, Windows is set to {mode} Hz, cap {cap:0} Hz.");

        var error = screen.Release();
        Thread.Sleep(1000);
        double after = screen.MeasureHz();
        bool ok = after > 0 && !CapRelease.IsHeld(cap, mode, after);
        string text = $"Measured {before:0} Hz before and {(after > 0 ? $"{after:0} Hz" : "an unknown rate")} after. Windows is set to {mode} Hz." +
                      (error is null ? "" : $" The driver reported: {error}.");
        Log("Release now: " + text);
        return (ok, text);
    }

    private static void Log(string text)
    {
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 200_000) File.Delete(LogFile);
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logging is optional */ }
        }
    }
}
