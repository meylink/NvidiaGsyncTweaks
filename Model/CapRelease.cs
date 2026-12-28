namespace NvidiaGsyncTweaks.Model;

/// <summary>The flag bits of NV_GET_VRR_INFO.</summary>
[Flags]
internal enum VrrFlags : uint
{
    None = 0,
    Active = 1,          // bIsVRREnabled: "VRR mode is currently active"
    Possible = 2,        // bIsVRRPossible
    Requested = 4,       // bIsVRRRequested: "VRR mode is requested"
    Indicator = 8,       // bIsVRRIndicatorEnabled
    DisplayInVrr = 16,   // bIsDisplayInVRRMode
    All = 31,
    InUse = Active | Requested | DisplayInVrr,
    Unknown = 1u << 31,
}

/// <summary>Everything the cap-release logic needs from Windows (separate, so the logic can be unit-tested).</summary>
internal interface ICapScreen
{
    /// <summary>Full-screen window in the foreground of the primary display, or 0.</summary>
    nint ForegroundFullscreen();

    /// <summary>App window in the foreground at any size (no shell windows or overlays), or 0.</summary>
    nint ForegroundApp();

    /// <summary>What NVIDIA's driver says about VRR on the primary display.</summary>
    VrrFlags Vrr();

    /// <summary>Does this window still own the screen: open and full screen, or minimized (Alt+Tab)?</summary>
    bool StillOwnsScreen(nint hwnd);

    /// <summary>Does this window still exist and show (at any size)?</summary>
    bool IsOpen(nint hwnd);

    /// <summary>The driver's VRR maximum refresh cap in Hz (vrrMaxRRx1k / 1000), 0 = no cap.</summary>
    double CapHz();

    /// <summary>The refresh rate Windows is set to.</summary>
    int ModeHz();

    /// <summary>Is HDR (advanced color) on for the primary display?</summary>
    bool HdrOn();

    /// <summary>The refresh rate the display really runs at, 0 = unknown.</summary>
    double MeasureHz();

    /// <summary>Switches to another refresh rate, waits <paramref name="pauseMs"/> and switches back.</summary>
    bool Reprogram(int pauseMs);
}

internal enum CapState { Idle, NoCap, FullscreenApp, Waiting, Ok, Held, Unknown, GaveUp }

/// <summary>
/// Releases the VRR maximum refresh cap from the desktop. The driver implements the cap (vrrMaxRRx1k) by padding vtotal, and can keep the
/// padded timing after the game that used VRR has closed: Windows says 200 Hz, the display runs at the 120 Hz cap. Only a real mode change brings
/// the normal timing back (setting the same mode again with CDS_RESET does not), so this goes through another refresh rate.
/// It looks only after a game window has CLOSED, because from the refresh rate alone a running game at the cap looks the same, and a modeset
/// would black it out. Game windows are: every full-screen window, and - with G-SYNC for windowed mode - the window that was in front when the
/// driver switched VRR on. While VRR is requested for a
/// window in front it waits: the driver clears that flag when a game loses focus or closes, even while the display is held at the cap.
/// </summary>
internal sealed class CapRelease(ICapScreen screen, Action<string> log)
{
    /// <summary>How long to stay in the other refresh rate, per try: short first (the screen is black meanwhile), longer if that was not enough.</summary>
    public static readonly IReadOnlyList<int> PausesMs = [250, 1000, 2000];
    public static int MaxTries => PausesMs.Count;
    /// <summary>Ticks (seconds) to ask the driver every time after another window came to the front, and how often after that.</summary>
    private const int VrrFastTicks = 10, VrrSlowTicks = 5;
    private const double SettleSeconds = 2, RecheckSeconds = 2, RetrySeconds = 10, HdrSeconds = 10;

    private readonly HashSet<nint> _fullscreen = [];
    private readonly HashSet<nint> _windowed = [];   // known game windows that do not cover the screen
    private VrrFlags _flags = VrrFlags.Unknown;
    private int _findVrrWindow;                      // ticks left to find out which window switched VRR on
    private nint _lastFront;
    private nint _app;                               // window in front at the last tick
    private int _sameApp;                            // ticks it has been there
    private DateTime _next = DateTime.MinValue;
    private DateTime _hdrUntil = DateTime.MinValue;  // until then something may still turn HDR off after the game
    private (int Mode, bool Hdr)? _display;          // last seen since the game closed
    private bool _armed;                             // a game window has closed and the display has not been checked since
    private int _firstPause;                         // index of the shortest pause that worked on this PC
    private int _lastPause;
    private int _tries, _failedReads;

    public CapState State { get; private set; } = CapState.Idle;

    /// <summary>The display runs at the cap although Windows asks for clearly more.</summary>
    public static bool IsHeld(double cap, int mode, double measured) =>
        cap >= 30 && mode > cap * 1.08 && measured > 0 && Math.Abs(measured - cap) <= cap * 0.04;

    public void Tick(DateTime now)
    {
        var front = screen.ForegroundFullscreen();
        if (front != 0) { _fullscreen.Add(front); _windowed.Remove(front); }
        var app = front != 0 ? front : screen.ForegroundApp();
        _sameApp = app == _app ? _sameApp + 1 : 0;
        _app = app;
        if (NeedsVrrFlags()) WatchVrr(front, app);

        bool closed = false;
        foreach (var h in _fullscreen.Where(h => !screen.StillOwnsScreen(h)).ToArray())
        {
            _fullscreen.Remove(h);
            if (screen.IsOpen(h)) _windowed.Add(h);      // only left full screen (Alt+Enter, a browser video)
            else closed = true;
        }
        closed |= _windowed.RemoveWhere(h => !screen.IsOpen(h)) > 0;
        if (closed)
        {
            _armed = true;
            _tries = _failedReads = 0;
            _next = now.AddSeconds(SettleSeconds);
            _hdrUntil = now.AddSeconds(HdrSeconds);
            _display = null;
            State = CapState.Waiting;
        }

        if (_fullscreen.Count > 0) { State = CapState.FullscreenApp; return; }
        if (!_armed) { if (State == CapState.FullscreenApp) State = CapState.Idle; return; }
        if (OthersChangeTheDisplay(now) || now < _next) return;
        _next = now.AddSeconds(RetrySeconds);
        if (VrrGameInFront()) { _next = now; return; }

        double cap = screen.CapHz();
        if (cap <= 0) { Finish(CapState.NoCap); return; }

        // measured twice before acting: a busy PC can disturb a single reading
        for (int i = 0; i < 2; i++)
        {
            int mode = screen.ModeHz();
            double hz = screen.MeasureHz();
            if (mode <= 0 || hz <= 0)
            {
                if (++_failedReads >= MaxTries) Finish(CapState.Unknown); else State = CapState.Unknown;
                return;
            }
            if (IsHeld(cap, mode, hz)) continue;
            if (_tries > 0) _firstPause = _lastPause;
            log($"OK: {hz:0} Hz (Windows {mode} Hz, cap {cap:0} Hz)");
            Finish(CapState.Ok);
            return;
        }

        if (_tries >= MaxTries)
        {
            log($"Still at the cap after {MaxTries} tries - waiting for the next game to close");
            Finish(CapState.GaveUp);
            return;
        }
        if (screen.ForegroundFullscreen() != 0 || VrrGameInFront()) { _next = now; return; }   // something opened while measuring

        _tries++;
        State = CapState.Held;
        log($"Display is held at the {cap:0} Hz cap (Windows {screen.ModeHz()} Hz) - switching the refresh rate, try {_tries}");
        _lastPause = Math.Min(_firstPause + _tries - 1, PausesMs.Count - 1);
        if (!screen.Reprogram(PausesMs[_lastPause])) log("The mode change was refused");
        _next = now.AddSeconds(RecheckSeconds);
    }

    /// <summary>
    /// Launchers (Playnite, ...) turn HDR off a few seconds after a game. Two display changes at the same moment can leave either one undone, so
    /// theirs goes first: while HDR is on wait for it (not forever, HDR may simply stay on), and let the display settle after any change.
    /// </summary>
    private bool OthersChangeTheDisplay(DateTime now)
    {
        var display = (Mode: screen.ModeHz(), Hdr: screen.HdrOn());
        if (_display is { } before && before != display)
        {
            log($"Display changed after the game: {display.Mode} Hz, HDR {(display.Hdr ? "on" : "off")}");
            _hdrUntil = now;
            if (_next < now.AddSeconds(SettleSeconds)) _next = now.AddSeconds(SettleSeconds);
        }
        _display = display;
        return display.Hdr && now < _hdrUntil;
    }

    /// <summary>
    /// Asking the driver is the expensive part of a tick. Its flags only matter to find a windowed game, and for the decision to release:
    /// not needed while a full-screen app is open or nothing is in front, and rarely while the same window simply stays in front.
    /// </summary>
    private bool NeedsVrrFlags()
    {
        if (_armed || _findVrrWindow > 0) return true;
        if (_fullscreen.Count > 0 || _app == 0) return false;
        return _sameApp < VrrFastTicks || _sameApp % VrrSlowTicks == 0;
    }

    /// <summary>Notices VRR switching on and remembers the window in front as a game window.</summary>
    private void WatchVrr(nint fullscreen, nint h)
    {
        var flags = screen.Vrr();
        if (flags == VrrFlags.Unknown) { _flags = flags; return; }     // never wait for an outdated flag
        if (flags != _flags) log($"VRR flags: {flags}");
        bool known = _flags != VrrFlags.Unknown;
        bool was = known && (_flags & VrrFlags.Requested) != 0, requested = (flags & VrrFlags.Requested) != 0;
        if (known && (flags & ~_flags & VrrFlags.InUse) != 0) _findVrrWindow = 3;
        _flags = flags;

        // the window that stays in front while VRR is requested is a game as well, even without a change
        // (the game replaced its window, or was running before the watcher started)
        if (was && requested && h != 0 && h == _lastFront) _findVrrWindow = 1;
        _lastFront = h;

        if (_findVrrWindow <= 0) return;
        _findVrrWindow--;
        if (h == 0) return;
        _findVrrWindow = 0;
        if (fullscreen == 0) _windowed.Add(h);
    }

    private bool VrrGameInFront() =>
        _flags != VrrFlags.Unknown && (_flags & VrrFlags.Requested) != 0 && screen.ForegroundApp() != 0;

    private void Finish(CapState state)
    {
        State = state;
        _armed = false;
    }

    /// <summary>Refresh rate from vblank intervals. Late wake-ups on a busy PC lengthen some intervals; the 35th percentile ignores them.</summary>
    public static double HzFromIntervals(IEnumerable<double> milliseconds)
    {
        var s = milliseconds.Order().ToArray();
        if (s.Length == 0) return 0;
        double v = s[(int)(s.Length * 0.35)];
        return v < 0.5 ? 0 : 1000.0 / v;
    }

    /// <summary>A refresh rate to go through: 120 Hz when available, else the next lower one (0 = none).</summary>
    public static uint OtherRate(uint current, IReadOnlyCollection<uint> rates) =>
        current != 120 && rates.Contains(120u) ? 120 : rates.Where(r => r >= 50 && r < current).DefaultIfEmpty(0u).Max();
}
