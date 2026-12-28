using NvidiaGsyncTweaks.Model;
using Xunit;

namespace NvidiaGsyncTweaks.Tests;

/// <summary>When the VRR maximum refresh cap is released from the desktop - and when it must not be touched.</summary>
public class CapReleaseTests
{
    private sealed class FakeScreen : ICapScreen
    {
        public nint Front;
        public HashSet<nint> Open = [];
        public double Cap = 120, Hz = 200;
        public int Mode = 200, WorksOnTry = 1;
        public List<int> Calls = [];
        public Queue<double> Readings = new();

        public nint ForegroundFullscreen() => Front;
        public HashSet<nint> Windowed = [];
        public bool StillOwnsScreen(nint hwnd) => Open.Contains(hwnd);
        public bool IsOpen(nint hwnd) => Open.Contains(hwnd) || Windowed.Contains(hwnd);
        public nint App;                       // foreground app at any size
        public VrrFlags Flags = VrrFlags.Possible;
        public nint ForegroundApp() => Front != 0 ? Front : App;
        public int VrrCalls;
        public VrrFlags Vrr() { VrrCalls++; return Flags; }
        public double CapHz() => Cap;
        public bool Hdr;
        public bool HdrOn() => Hdr;
        public int ModeHz() => Mode;
        public double MeasureHz() => Readings.TryDequeue(out var r) ? r : Hz;
        public bool Reprogram(int pauseMs)
        {
            Calls.Add(pauseMs);
            if (Calls.Count >= WorksOnTry) Hz = Mode;
            return true;
        }
    }

    private readonly FakeScreen _screen = new();
    private readonly CapRelease _release;
    private DateTime _now = new(2026, 1, 1);

    public CapReleaseTests() => _release = new CapRelease(_screen, _ => { });

    private void Run(int seconds)
    {
        for (int i = 0; i < seconds; i++) _release.Tick(_now = _now.AddSeconds(1));
    }

    private void OpenGame() { _screen.Front = 7; _screen.Open.Add(7); _screen.Hz = 120; }
    private void CloseGame() { _screen.Front = 0; _screen.Open.Clear(); }

    [Fact]
    public void ReleasesOnce_AfterTheGameClosed()
    {
        Run(5);
        OpenGame(); Run(100);
        Assert.Empty(_screen.Calls);
        CloseGame(); Run(300);
        Assert.Equal(new[] { 250 }, _screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void AltTab_IsNotAClosedGame()
    {
        OpenGame(); Run(5);
        _screen.Front = 0; Run(300);
        Assert.Empty(_screen.Calls);
    }

    [Fact]
    public void WindowedGameAtTheCap_IsLeftAlone()
    {
        _screen.Hz = 120; Run(1000);
        Assert.Empty(_screen.Calls);

        _screen.Hz = 200; OpenGame(); Run(5); CloseGame(); Run(60);      // a full-screen game before it
        Assert.Single(_screen.Calls);
        _screen.Hz = 120; Run(1000);
        Assert.Single(_screen.Calls);
    }

    private const VrrFlags On = VrrFlags.Possible | VrrFlags.Active | VrrFlags.Requested;

    private void OpenWindowedGame() { _screen.Windowed.Add(9); _screen.App = 9; _screen.Flags = On; _screen.Hz = 120; }

    [Fact]
    public void WindowedVrrGame_IsReleasedOnlyAfterItClosed()
    {
        Run(5);
        OpenWindowedGame(); Run(300);
        Assert.Empty(_screen.Calls);

        _screen.App = 11; _screen.Windowed.Add(11);                      // Alt+Tab to the browser: VRR off, game still open
        _screen.Flags = VrrFlags.Possible;
        Run(300);
        Assert.Empty(_screen.Calls);

        _screen.Windowed.Remove(9); Run(60);
        Assert.Single(_screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void AnotherVrrGameInFront_IsNotBlackedOut()
    {
        Run(5);
        OpenWindowedGame(); Run(5);
        _screen.Flags = VrrFlags.Possible; Run(2);
        _screen.Windowed.Add(12); _screen.App = 12; _screen.Flags = On; Run(5);     // second windowed game
        _screen.Windowed.Remove(9); Run(300);                                      // first one closes
        Assert.Empty(_screen.Calls);
        _screen.Windowed.Remove(12); _screen.App = 0; _screen.Flags = VrrFlags.Possible; Run(60);
        Assert.Single(_screen.Calls);
    }

    [Fact]
    public void WindowedGameThatRecreatesItsWindow_IsNotBlackedOut()
    {
        Run(5);
        OpenWindowedGame(); Run(5);
        _screen.Windowed.Remove(9); _screen.Windowed.Add(10); _screen.App = 10;     // new window between two ticks, VRR never went off
        Run(300);
        Assert.Empty(_screen.Calls);

        _screen.Windowed.Remove(10); _screen.App = 0; _screen.Flags = VrrFlags.Possible; Run(60);
        Assert.Single(_screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void WindowedGameOpenedBeforeTheWatcher_IsFound()
    {
        OpenWindowedGame(); Run(5);
        Assert.Empty(_screen.Calls);
        _screen.Windowed.Remove(9); _screen.App = 0; _screen.Flags = VrrFlags.Possible; Run(60);
        Assert.Single(_screen.Calls);
    }

    [Fact]
    public void NvapiFailingWhileAGameRuns_DoesNotBlockTheRelease()
    {
        Run(5);
        OpenWindowedGame(); Run(5);
        _screen.Flags = VrrFlags.Unknown; Run(5);
        _screen.Windowed.Remove(9); _screen.App = 11; Run(60);
        Assert.Single(_screen.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void LauncherTurnsHdrOffAfterTheGame_ReleaseWaitsForIt(int hdrOffAfter)
    {
        _screen.Hdr = true;
        OpenGame(); Run(5); CloseGame();
        Run(hdrOffAfter);
        Assert.Empty(_screen.Calls);
        _screen.Hdr = false; Run(2);
        Assert.Empty(_screen.Calls);                                      // the display settles first
        Run(5);
        Assert.Single(_screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void HdrChangeAlreadyReleasedTheCap_NoSecondModeChange()
    {
        _screen.Hdr = true;
        OpenGame(); Run(5); CloseGame(); Run(2);
        _screen.Hdr = false; _screen.Hz = 200; Run(60);
        Assert.Empty(_screen.Calls);
    }

    [Fact]
    public void HdrThatStaysOn_OnlyDelaysTheRelease()
    {
        _screen.Hdr = true;
        OpenGame(); Run(5); CloseGame(); Run(9);
        Assert.Empty(_screen.Calls);
        Run(10);
        Assert.Single(_screen.Calls);
    }

    [Fact]
    public void TheDriverIsAskedOnlyWhenItMatters()
    {
        int Calls(int seconds) { int before = _screen.VrrCalls; Run(seconds); return _screen.VrrCalls - before; }

        Run(20);
        Assert.Equal(0, Calls(100));                                               // bare desktop
        _screen.App = 11; _screen.Windowed.Add(11); Run(20);
        Assert.Equal(20, Calls(100));                                              // the same app stays in front
        _screen.App = 12; _screen.Windowed.Add(12);
        Assert.Equal(5, Calls(5));                                                 // another window: every second again
        OpenGame(); Run(2);
        Assert.Equal(0, Calls(100));                                               // full-screen game
    }

    [Fact]
    public void WindowedGameThatStartsVrrLate_IsStillFound()
    {
        _screen.App = 9; _screen.Windowed.Add(9); Run(60);                          // long loading without VRR
        _screen.Flags = On; _screen.Hz = 120; Run(10);
        Assert.Empty(_screen.Calls);
        _screen.Windowed.Remove(9); _screen.App = 0; _screen.Flags = VrrFlags.Possible; Run(60);
        Assert.Single(_screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void WithoutNvapi_FullScreenGamesStillWork()
    {
        _screen.Flags = VrrFlags.Unknown;
        OpenGame(); Run(5); CloseGame(); Run(60);
        Assert.Single(_screen.Calls);
    }

    [Fact]
    public void RemembersWhichPauseWorked()
    {
        _screen.WorksOnTry = 2;
        OpenGame(); Run(5); CloseGame(); Run(60);
        OpenGame(); Run(5); CloseGame(); Run(60);
        Assert.Equal(new[] { 250, 1000, 1000 }, _screen.Calls);
    }

    [Fact]
    public void LeavingFullScreen_IsNotAClosedGame()
    {
        OpenGame(); Run(5);
        CloseGame(); _screen.Windowed.Add(7); Run(300);                  // Alt+Enter: same window, now windowed
        Assert.Empty(_screen.Calls);
    }

    [Fact]
    public void UnreadableDisplay_IsNotTouched()
    {
        OpenGame(); Run(5); CloseGame(); _screen.Hz = 0; Run(300);
        Assert.Empty(_screen.Calls);
    }

    [Fact]
    public void WaitsLonger_WhenTheShortSwitchIsNotEnough()
    {
        _screen.WorksOnTry = 2;
        OpenGame(); Run(5); CloseGame(); Run(60);
        Assert.Equal(new[] { 250, 1000 }, _screen.Calls);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void GivesUp_AndTriesAgainAfterTheNextGame()
    {
        _screen.WorksOnTry = CapRelease.MaxTries + 1;
        OpenGame(); Run(5); CloseGame(); Run(2000);
        Assert.Equal(CapRelease.MaxTries, _screen.Calls.Count);
        Assert.Equal(CapState.GaveUp, _release.State);
        OpenGame(); Run(5); CloseGame(); Run(60);
        Assert.Equal(CapState.Ok, _release.State);
    }

    [Fact]
    public void OneDisturbedReading_IsIgnored()
    {
        OpenGame(); Run(5); CloseGame();
        _screen.Hz = 200;
        _screen.Readings.Enqueue(120);
        Run(60);
        Assert.Empty(_screen.Calls);
    }

    [Theory]
    [InlineData(120, 200, 120.0, true)]
    [InlineData(120, 200, 199.6, false)]
    [InlineData(120, 200, 60.0, false)]     // slower for another reason: not ours to fix
    [InlineData(120, 120, 120.0, false)]    // Windows itself is set to 120 Hz
    [InlineData(0, 200, 120.0, false)]      // no cap
    [InlineData(120, 200, 0.0, false)]      // could not measure
    public void IsHeld_OnlyAtTheCap(double cap, int mode, double measured, bool expected) =>
        Assert.Equal(expected, CapRelease.IsHeld(cap, mode, measured));

    [Fact]
    public void Intervals_WithLateWakeUps_StillGiveTheRealRate()
    {
        var ms = Enumerable.Range(0, 80).Select(i => i % 5 == 0 ? 9.0 : i % 5 == 1 ? 1.0 : 5.0);
        Assert.InRange(CapRelease.HzFromIntervals(ms), 195, 205);
        Assert.Equal(0, CapRelease.HzFromIntervals([]));
    }

    [Fact]
    public void OtherRate_Prefers120_ThenTheNextLower()
    {
        Assert.Equal(120u, CapRelease.OtherRate(200, [60, 120, 144, 200]));
        Assert.Equal(144u, CapRelease.OtherRate(200, [60, 144, 200]));
        Assert.Equal(60u, CapRelease.OtherRate(120, [60, 120, 200]));
        Assert.Equal(0u, CapRelease.OtherRate(60, [60, 144]));
    }
}
