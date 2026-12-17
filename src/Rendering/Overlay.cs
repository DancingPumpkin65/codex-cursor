using System.Diagnostics;
using System.Runtime.InteropServices;
using static CodexCursor.Native;

namespace CodexCursor;

/// <summary>Damped spring in the SwiftUI "response / dampingFraction" parameterisation Codex uses.</summary>
internal struct Spring
{
    public double X, V;
    public void Snap(double x) { X = x; V = 0; }
    public void Step(double target, double dt, double response, double damping)
    {
        response = Math.Max(0.005, response);
        double w = 2 * Math.PI / response, k = w * w, c = 2 * damping * w;
        int n = Math.Max(1, (int)Math.Ceiling(dt / (1.0 / 480)));
        double h = dt / n;
        for (int i = 0; i < n; i++)
        {
            double a = -k * (X - target) - c * V;
            V += a * h;
            X += V * h;
        }
    }
}

internal struct Affine
{
    public double A, B, C, D, Tx, Ty; // x' = A x + C y + Tx ; y' = B x + D y + Ty
    public static Affine Identity => new() { A = 1, D = 1 };
    public static Affine Translate(double x, double y) => new() { A = 1, D = 1, Tx = x, Ty = y };
    public static Affine Scale(double sx, double sy) => new() { A = sx, D = sy };
    public static Affine Rotate(double deg)
    {
        double r = deg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return new() { A = c, B = s, C = -s, D = c };
    }
    /// <summary>this ∘ m (apply m first, then this).</summary>
    public Affine Then(Affine m) => new()
    {
        A = A * m.A + C * m.B, B = B * m.A + D * m.B,
        C = A * m.C + C * m.D, D = B * m.C + D * m.D,
        Tx = A * m.Tx + C * m.Ty + Tx, Ty = B * m.Tx + D * m.Ty + Ty,
    };
    public Affine Inverse()
    {
        double det = A * D - B * C;
        if (Math.Abs(det) < 1e-12) return Identity;
        double ia = D / det, ib = -B / det, ic = -C / det, id = A / det;
        return new() { A = ia, B = ib, C = ic, D = id, Tx = -(ia * Tx + ic * Ty), Ty = -(ib * Tx + id * Ty) };
    }
    public (double x, double y) Apply(double x, double y) => (A * x + C * y + Tx, B * x + D * y + Ty);
}

/// <summary>
/// The cursor overlay: a small per-pixel-alpha, click-through, topmost layered
/// window that is moved to the pointer every compositor frame and redrawn only
/// while something animates. Runs on its own thread with its own message pump.
/// </summary>
internal sealed unsafe class Overlay
{
    // ------------------------------------------------------------------ shared with the UI thread
    private volatile Settings _settings;
    private volatile bool _enabled;
    private volatile bool _stop;
    private volatile bool _justEnabled;
    public int PressSerial;               // incremented by the low-level mouse hook
    public int HookButtons;               // bitmask maintained by the hook
    private double _hookOnlyFor;          // how long the hook has reported a press the button state doesn't show
    public long LastFrameTicks;           // heartbeat for the UI-thread stall detector
    public volatile string Fault;         // set if the render thread dies
    private Thread _thread;

    public Overlay(Settings s) { _settings = s.Clone(); }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "CodexCursor.Render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop() { _stop = true; _thread?.Join(1000); }
    public void SetSettings(Settings s) => _settings = s.Clone();
    public void SetEnabled(bool on) { if (on && !_enabled) _justEnabled = true; _enabled = on; }
    public bool IsAlive => _thread is { IsAlive: true };

    // ------------------------------------------------------------------ render-thread state
    private IntPtr _hwnd, _memDc, _dib, _bits;
    private int _dibSize;
    private static WndProc _wndProc; // keep the delegate alive
    private LayerSet _set;
    private double _layerScale = -1; private string _layerColor = "";
    private Spring _axis, _stretch, _lean, _press, _px, _py, _load;
    private CursorKind _kind = CursorKind.Arrow, _prevKind = CursorKind.Arrow;
    private double _kindT = 1;           // 0..1 crossfade from _prevKind to _kind
    private double _sway;                // Codex "loading" sway angle, degrees
    private double _clock;
    private double _vx, _vy;            // DIP/s, filtered
    private double _lastDipX, _lastDipY; private IntPtr _lastMon;
    private double _vis;                 // 0..1 fade
    private bool _wasPressed; private int _lastSerial; private double _pressTime;
    private double _fadeInDuration = 0.44;
    private long _lastCheck, _lastTopmost;
    private bool _desktopOk = true, _shellUnder;
    private readonly Dictionary<uint, string> _procNames = new();
    private string _lastKey = "";
    private int _waitMode; // 0 = compositor clock, 1 = DwmFlush, 2 = sleep
    private int _fastFrames;
    private bool _lastTarget;
    private string _lastShellName = "";
    private double _notShowingFor;       // seconds the app has kept the system cursor hidden (typing)
    private const double HiddenGraceSeconds = 0.6;
    private const int TypingHoldMs = 4000;  // keep the cursor up this long after the last key press
    private int _lastPx = int.MinValue, _lastPy;
    private uint _lastMouseTick;
    private bool _snapIn;                    // overlay takes over from the hardware cursor: no fade-in gap
    private string _codexKey = "";
    private long _codexPending;
    private bool _bandApi = true;
    private readonly System.Text.StringBuilder _cls = new(64);

    // Explorer surfaces that can sit above the overlay (taskbar thumbnails, Win11 XAML flyouts).
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "TaskListThumbnailWnd", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow", "Xaml_WindowedPopupClass",
    };

    private static readonly HashSet<string> ShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost", "ShellExperienceHost", "ShellHost", "SearchHost", "SearchApp", "SearchUI",
        "LockApp", "LogonUI", "consent", "ScreenClippingHost", "Widgets", "WidgetBoard",
        "TextInputHost", // Win+V clipboard history, emoji panel, touch keyboard
    };

    private void Run()
    {
        try
        {
            timeBeginPeriod(1);
            CreateOverlayWindow();
            _press.Snap(1);
            Loop();
        }
        catch (Exception e)
        {
            Fault = e.ToString();
            Log.Write("Render thread fault: " + e);
        }
        finally
        {
            if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
            if (_dib != IntPtr.Zero) DeleteObject(_dib);
        }
    }

    private void CreateOverlayWindow()
    {
        _wndProc = (h, m, w, l) => m == WM_DPICHANGED ? IntPtr.Zero : DefWindowProc(h, m, w, l);
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(IntPtr.Zero),
            lpszClassName = "CodexCursorOverlay",
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
            "CodexCursorOverlay", "Codex Cursor", WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx failed: " + Marshal.GetLastWin32Error());
        IntPtr screen = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);
    }

    private void EnsureDib(int size)
    {
        if (_dib != IntPtr.Zero && _dibSize == size) return;
        if (_dib != IntPtr.Zero) DeleteObject(_dib);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32,
        };
        _dib = CreateDIBSection(_memDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection failed");
        SelectObject(_memDc, _dib);
        _dibSize = size;
        _lastKey = "";
    }

    private void WaitFrame()
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (_waitMode == 0) DCompositionWaitForCompositorClock(0, IntPtr.Zero, 50);
            else if (_waitMode == 1) { if (DwmFlush() != 0) Thread.Sleep(4); }
            else Thread.Sleep(4);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            _waitMode = 1;
            Log.Write("Compositor clock unavailable, using DwmFlush");
        }
        // If a wait primitive returns instantly (no compositor), fall back so we don't spin.
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        _fastFrames = ms < 1.0 ? _fastFrames + 1 : 0;
        if (_fastFrames > 120 && _waitMode < 2) { _waitMode++; _fastFrames = 0; Log.Write("Frame wait fell back to mode " + _waitMode); }
    }

    private void Pump()
    {
        while (PeekMessage(out MSG m, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
    }

    private void Loop()
    {
        long last = Stopwatch.GetTimestamp();
        bool shown = false;
        while (!_stop)
        {
            bool enabled = _enabled;
            if (!enabled && !shown) { Thread.Sleep(30); Pump(); last = Stopwatch.GetTimestamp(); Volatile.Write(ref LastFrameTicks, last); continue; }

            WaitFrame();
            Pump();
            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - last) / (double)Stopwatch.Frequency, 0.0005, 0.05);
            last = now;
            Volatile.Write(ref LastFrameTicks, now);
            Settings s = _settings;

            GetCursorPos(out POINT p);

            // ---- environment checks (every ~100 ms)
            if (now - _lastCheck > Stopwatch.Frequency / 10)
            {
                _lastCheck = now;
                _desktopOk = InputDesktopIsDefault();
                _shellUnder = IsShellUnder(p);
            }
            bool needReal = !_desktopOk || _shellUnder;
            if (enabled && CursorGuard.Hidden)
            {
                if (needReal) CursorGuard.TempShow();
                else if (CursorGuard.TempShown) { CursorGuard.ReHide(); _snapIn = true; }
            }

            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            GetCursorInfo(ref ci);
            CursorKind? kindNow = (ci.flags & CURSOR_SHOWING) != 0 ? CursorGuard.KindOf(ci.hCursor) : null;
            bool shapeOk = kindNow != null;
            if (kindNow is CursorKind kn && kn != _kind)
            {
                if (_vis < 0.05) { _kind = _prevKind = kn; _kindT = 1; }
                else if (kn == _prevKind && _kindT < 1) { _prevKind = _kind; _kind = kn; _kindT = 1 - _kindT; } // reverse mid-way, no jump
                else { _prevKind = _kindT < 0.5 ? _prevKind : _kind; _kind = kn; _kindT = 0; }
            }
            // Apps like Chromium hide the cursor on every keystroke and show it again a moment later.
            // Ride through those short gaps on the last shape instead of blinking with each letter;
            // a cursor that stays hidden (video players, a typing pause) still fades after the grace period.
            // Some (browsers, Electron apps) keep it hidden for as long as you type, so while keys are
            // being pressed with the mouse still, the cursor stays up as well.
            bool appHidden = (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero;
            _notShowingFor = appHidden ? _notShowingFor + dt : 0;
            uint tick = (uint)Environment.TickCount;
            if (p.X != _lastPx || p.Y != _lastPy || Volatile.Read(ref HookButtons) != 0) { _lastPx = p.X; _lastPy = p.Y; _lastMouseTick = tick; }
            var lii = new LASTINPUTINFO { cbSize = 8 };
            bool typing = GetLastInputInfo(ref lii) && (int)(lii.dwTime - _lastMouseTick) > 40 && (int)(tick - lii.dwTime) < TypingHoldMs;
            if (appHidden && _lastTarget && (typing || _notShowingFor < HiddenGraceSeconds)) shapeOk = true;
            bool target = enabled && shapeOk && !needReal && CursorGuard.Hidden && !CursorGuard.TempShown;
            if (target != _lastTarget)
            {
                _lastTarget = target;
                if (StatsOn || !target)
                    Log.Write($"overlay {(target ? "shown" : "hidden")}: enabled={enabled} showing={(ci.flags & CURSOR_SHOWING) != 0} " +
                              $"shape=0x{ci.hCursor.ToInt64():X} replaced={shapeOk} desktopOk={_desktopOk} shellUnder={_shellUnder}({_lastShellName}) " +
                              $"hidden={CursorGuard.Hidden} tempShown={CursorGuard.TempShown}");
            }

            if (_justEnabled) { _justEnabled = false; _fadeInDuration = 0.44; _vis = 0; }
            if (!enabled) _vis = 0;
            else if (target) { _vis = _snapIn ? 1 : Math.Min(1, _vis + dt / _fadeInDuration); if (_vis >= 1) _fadeInDuration = 0.07; }
            else if (needReal) _vis = 0;   // the hardware cursor is already showing: hand over at once
            else { _vis = Math.Max(0, _vis - dt / (appHidden ? 0.3 : 0.05)); _fadeInDuration = 0.07; }
            _snapIn = false;

            // ---- per-monitor DPI
            IntPtr mon = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST);
            double dipScale = GetDpiForMonitor(mon, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1.0;
            double scale = dipScale * s.Size;
            int size = (int)Math.Ceiling(Artwork.Canvas * scale);
            string color = s.Color ?? "";
            if (Math.Abs(scale - _layerScale) > 1e-6 || color != _layerColor) BuildLayers(scale, size, s);

            // Codex-artwork hardware cursors for this scale/look (debounced while a settings slider moves)
            string codexKey = $"{scale:F4}|{color}|{s.Glow:F2}";
            if (codexKey != _codexKey)
            {
                if (_codexPending == 0) _codexPending = now;
                if (_codexKey.Length == 0 || now - _codexPending > Stopwatch.Frequency * 2 / 5)
                {
                    BuildCodexCursors(s, scale, size);
                    _codexKey = codexKey; _codexPending = 0;
                }
            }

            // ---- motion
            double dipX = p.X / dipScale, dipY = p.Y / dipScale;
            if (mon != _lastMon) { _lastMon = mon; _lastDipX = dipX; _lastDipY = dipY; _vx = _vy = 0; _px.Snap(p.X); _py.Snap(p.Y); }
            double rvx = (dipX - _lastDipX) / dt, rvy = (dipY - _lastDipY) / dt;
            _lastDipX = dipX; _lastDipY = dipY;
            double f = 1 - Math.Exp(-dt / 0.035);
            _vx += (rvx - _vx) * f; _vy += (rvy - _vy) * f;
            double speed = Math.Sqrt(_vx * _vx + _vy * _vy);
            if (speed < 2) { _vx = _vy = 0; speed = 0; }

            double sp = Math.Clamp(s.Speed, 0.25, 3);
            double motion = Math.Clamp(s.Motion, 0, 1);

            // shape crossfade and the Codex "loading" state (sway 10 deg at 0.73 Hz, settle 0.41 s, fill 0.16 -> 0.24)
            _kindT = Math.Min(1, _kindT + dt * sp / ShapeMorphSeconds);
            _clock += dt * sp;
            _load.Step(_kind == CursorKind.Loading ? 1 : 0, dt, 0.41 / sp, 1.0);
            if (_load.X < 0.002 && _kind != CursorKind.Loading) _load.Snap(0);
            _sway = 10 * Math.Sin(2 * Math.PI * 0.73 * _clock) * _load.X;

            // scoot: stretch along the direction of travel, squash across it, lean the tip into the motion
            if (speed > 40)
            {
                double dir = Math.Atan2(_vy, _vx) * 180 / Math.PI;
                while (dir - _axis.X > 90) dir -= 180;   // the stretch axis is a line, not a vector
                while (dir - _axis.X < -90) dir += 180;
                _axis.Step(dir, dt, 0.07 / sp, 0.82);
            }
            double k = Math.Clamp(speed / 2400.0, 0, 1) * motion;
            _stretch.Step(k, dt, 0.095 / sp, 0.72);
            // rest direction of the tip is up-left (-135 deg); lean = sin(angle to travel) * speed factor * 76 deg max
            double leanTarget = 0;
            if (speed > 40)
            {
                double ux = _vx / speed, uy = _vy / speed;
                const double rx = -0.7071, ry = -0.7071;
                double cross = rx * uy - ry * ux;
                leanTarget = cross * Math.Min(1, speed / 1800.0) * 76 * 0.5 * motion;
            }
            _lean.Step(leanTarget, dt, 0.055 / sp * 2, 0.76);

            // press / release
            int buttons = Volatile.Read(ref HookButtons);
            bool asyncDown = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 || (GetAsyncKeyState(0x04) & 0x8000) != 0;
            // The hook can miss a button-up (Windows doesn't send it hook events for admin windows, and
            // drops hooks that time out), which would leave the arrow stuck at the pressed size. If the
            // hook says "down" but the real button state has said "up" for a moment, trust the button.
            if (buttons != 0 && !asyncDown)
            {
                _hookOnlyFor += dt;
                if (_hookOnlyFor > 0.15) { Interlocked.And(ref HookButtons, ~buttons); buttons = 0; _hookOnlyFor = 0; }
            }
            else _hookOnlyFor = 0;
            bool pressed = buttons != 0 || asyncDown;
            int serial = Volatile.Read(ref PressSerial);
            bool newPress = serial != _lastSerial || (pressed && !_wasPressed);
            _lastSerial = serial;
            if (newPress) { _pressTime = 0; _press.V = Math.Min(_press.V, 0); }
            _pressTime += dt;
            // Codex pressedScale 0.7: a quick, firm dip that holds for the whole press (and drag),
            // then a springy return over Codex's 0.41 s settle with a small overshoot.
            bool holding = pressed || _pressTime < 0.085; // make very short clicks visible
            if (holding) _press.Step(0.7, dt, 0.12 / sp, 0.92);
            else _press.Step(1.0, dt, 0.41 / sp, 0.58);
            _wasPressed = pressed;

            // optional glide smoothing of the displayed position
            double dispX = p.X, dispY = p.Y;
            if (s.Smoothing > 0.001)
            {
                double resp = 0.02 + 0.13 * s.Smoothing;
                _px.Step(p.X, dt, resp / sp, 1.0); _py.Step(p.Y, dt, resp / sp, 1.0);
                dispX = _px.X; dispY = _py.X;
            }
            else { _px.Snap(p.X); _py.Snap(p.Y); }

            double blurMix = s.Trail ? Math.Clamp((speed - 500) / 2500.0, 0, 0.75) : 0;

            if (_vis <= 0)
            {
                if (shown) { HideWindow(); shown = false; }
                continue;
            }

            // ---- draw if anything visual changed
            double hot = Artwork.HotspotCanvas * scale;
            string key = $"{size}|{_kind}|{_prevKind}|{_kindT:F2}|{_sway:F1}|{_load.X:F2}|{_axis.X:F1}|{_stretch.X:F3}|{_lean.X:F1}|{_press.X:F3}|{blurMix:F2}|{s.Glow:F2}|{(s.Trail ? 1 : 0)}|{(int)(_vx * 0.02)}|{(int)(_vy * 0.02)}";
            bool redraw = key != _lastKey;
            long r0 = Stopwatch.GetTimestamp();
            if (redraw)
            {
                EnsureDib(size);
                Render(size, scale, hot, k: _stretch.X, s);
                _lastKey = key;
            }
            Stats(dt, redraw, Stopwatch.GetTimestamp() - r0, size, dpi);

            var dst = new POINT((int)Math.Round(dispX - hot), (int)Math.Round(dispY - hot));
            var sz = new SIZE { cx = size, cy = size };
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = (byte)Math.Round(_vis * 255), AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, IntPtr.Zero, &dst, &sz, _memDc, &src, 0, &blend, ULW_ALPHA);
            if (!shown)
            {
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
                shown = true;
            }
            if (now - _lastTopmost > Stopwatch.Frequency / 3)
            {
                _lastTopmost = now;
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }
        }
        HideWindow();
    }

    // Optional diagnostics (set CODEXCURSOR_STATS=1): frame pacing and render cost, logged every 5 s.
    private static readonly bool StatsOn = Environment.GetEnvironmentVariable("CODEXCURSOR_STATS") == "1";
    private int _statFrames, _statRedraws; private double _statDt, _statMaxDt; private long _statRender, _statStart;
    private void Stats(double dt, bool redraw, long renderTicks, int size, uint dpi)
    {
        if (!StatsOn) return;
        _statFrames++; _statDt += dt; _statMaxDt = Math.Max(_statMaxDt, dt);
        if (redraw) { _statRedraws++; _statRender += renderTicks; }
        long now = Stopwatch.GetTimestamp();
        if (_statStart == 0) _statStart = now;
        if (now - _statStart > Stopwatch.Frequency * 5)
        {
            double f = Stopwatch.Frequency / 1000.0;
            Log.Write($"stats: {_statFrames / 5.0:F1} fps, avg frame {_statDt / _statFrames * 1000:F2} ms, max {_statMaxDt * 1000:F1} ms, " +
                      $"redraws {_statRedraws}, avg render {(_statRedraws > 0 ? _statRender / f / _statRedraws : 0):F2} ms, canvas {size}px, dpi {dpi}, wait mode {_waitMode}");
            _statFrames = _statRedraws = 0; _statDt = _statMaxDt = 0; _statRender = 0; _statStart = now;
        }
    }

    private void HideWindow()
    {
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, 0);
    }

    private bool IsShellUnder(POINT p)
    {
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return false;
        IntPtr root = GetAncestor(h, GA_ROOT);
        GetWindowThreadProcessId(root == IntPtr.Zero ? h : root, out uint pid);
        if (pid == 0) return false;
        if (!_procNames.TryGetValue(pid, out string name))
        {
            if (_procNames.Count > 256) _procNames.Clear();
            name = ProcessName(pid);
            _procNames[pid] = name;
        }
        _lastShellName = name;
        if (ShellHosts.Contains(name)) return true;

        IntPtr w = root == IntPtr.Zero ? h : root;
        // A window in a z-band above ours (taskbar previews live in band 16) would cover the overlay,
        // and a normal app cannot rise above it, so use the real cursor there.
        if (_bandApi)
        {
            try
            {
                if (GetWindowBand(w, out uint band) && band > 1) { _lastShellName = $"{name} band {band}"; return true; }
            }
            catch (EntryPointNotFoundException) { _bandApi = false; }
        }
        _cls.Clear();
        if (GetClassName(w, _cls, 64) > 0 && ShellClasses.Contains(_cls.ToString())) { _lastShellName = $"{name} {_cls}"; return true; }
        return false;
    }

    // Body opacity. Codex uses a near-black body at 0.16 (0.24 loading); here it is solid black by request.
    private const double BodyFill = 1.0, GlyphFill = 1.0;

    private sealed class LayerSet
    {
        public double Scale; public int Size, BlurRadius;
        public Layer Fog, FogBlur;
        public readonly Dictionary<int, (Layer art, Layer blur)> Shapes = new();
    }

    private readonly Dictionary<(long, string), LayerSet> _layerCache = new();

    private void BuildLayers(double scale, int size, Settings s)
    {
        var key = ((long)Math.Round(scale * 1000), s.Color ?? "");
        if (!_layerCache.TryGetValue(key, out var set))
        {
            var (r, g, b) = s.Rgb();
            var fog = Artwork.RenderFog(size, scale, r, g, b);
            int br = (int)Math.Round(Artwork.MotionBlurRadius * scale * 0.5);
            set = new LayerSet { Scale = scale, Size = size, BlurRadius = br, Fog = fog, FogBlur = Artwork.Blur(fog, br) };
            if (_layerCache.Count >= 6) _layerCache.Clear(); // a few monitors x colours is plenty
            _layerCache[key] = set;
            _set = set;
            Shape(0); Shape(1); // both arrows up front: they are the expensive ones
        }
        _set = set;
        _layerScale = scale;
        _layerColor = s.Color ?? "";
        _lastKey = "";
    }

    /// <summary>0 = idle arrow, 1 = loading arrow (denser fill), 100 + kind = glyph. Built on first use.</summary>
    private (Layer art, Layer blur) Shape(int id)
    {
        var set = _set;
        if (!set.Shapes.TryGetValue(id, out var v))
        {
            Layer art = id switch
            {
                0 => Artwork.RenderArrow(set.Size, set.Scale, BodyFill),
                1 => Artwork.RenderArrow(set.Size, set.Scale, BodyFill),
                _ => Artwork.RenderGlyph((CursorKind)(id - 100), set.Size, set.Scale, GlyphFill),
            };
            v = (art, Artwork.Blur(art, set.BlurRadius));
            set.Shapes[id] = v;
        }
        return v;
    }

    /// <summary>Renders every shape at rest and installs them as real cursors for the places the overlay can't reach.</summary>
    private void BuildCodexCursors(Settings s, double scale, int size)
    {
        var saved = (_kind, _prevKind, _kindT, _press, _stretch, _axis, _lean, _sway, _load, _vx, _vy, _bits);
        IntPtr buf = Marshal.AllocHGlobal(size * size * 4);
        var byKind = new Dictionary<CursorKind, IntPtr>();
        var map = new Dictionary<uint, IntPtr>();
        try
        {
            _bits = buf; _kindT = 1; _press.Snap(1); _stretch.Snap(0); _axis.Snap(0); _lean.Snap(0); _sway = 0; _vx = _vy = 0;
            double hot = Artwork.HotspotCanvas * scale;
            foreach (var (id, kind) in CursorGuard.Shapes)
            {
                if (!byKind.TryGetValue(kind, out IntPtr cur))
                {
                    _kind = _prevKind = kind;
                    _load.Snap(kind == CursorKind.Loading ? 1 : 0);
                    Render(size, scale, hot, 0, s);
                    cur = MakeCursor((byte*)buf, size, hot);
                    byKind[kind] = cur;
                }
                if (cur != IntPtr.Zero) map[id] = CopyIcon(cur);
            }
        }
        catch (Exception e) { Log.Write("Codex cursor build failed: " + e.Message); }
        finally
        {
            (_kind, _prevKind, _kindT, _press, _stretch, _axis, _lean, _sway, _load, _vx, _vy, _bits) = saved;
            Marshal.FreeHGlobal(buf);
            foreach (var h in byKind.Values) if (h != IntPtr.Zero) DestroyCursor(h);
            _lastKey = "";
        }
        CursorGuard.SetCodexCursors(map);
    }

    /// <summary>Crops a premultiplied canvas to its visible pixels and makes a 32-bit alpha cursor from it.</summary>
    private static IntPtr MakeCursor(byte* p, int size, double hot)
    {
        int x0 = size, y0 = size, x1 = -1, y1 = -1;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                if (p[(y * size + x) * 4 + 3] > 2) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
        if (x1 < 0) return IntPtr.Zero;
        int hx = (int)Math.Round(hot), hy = hx;
        x0 = Math.Min(x0, hx); y0 = Math.Min(y0, hy); x1 = Math.Max(x1, hx); y1 = Math.Max(y1, hy);
        int w = x1 - x0 + 1, h = y1 - y0 + 1;
        var bmi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr color = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero) return IntPtr.Zero;
        byte* d = (byte*)bits;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte* sp = p + ((y + y0) * size + x + x0) * 4;
                byte* dp = d + (y * w + x) * 4;
                int a = sp[3];
                if (a == 0) { *(uint*)dp = 0; continue; }
                dp[0] = (byte)Math.Min(255, sp[0] * 255 / a); // cursors take straight (non-premultiplied) alpha
                dp[1] = (byte)Math.Min(255, sp[1] * 255 / a);
                dp[2] = (byte)Math.Min(255, sp[2] * 255 / a);
                dp[3] = (byte)a;
            }
        IntPtr mask = CreateBitmap(w, h, 1, 1, new byte[((w + 15) / 16 * 2) * h]);
        var ii = new ICONINFO { fIcon = false, xHotspot = hx - x0, yHotspot = hy - y0, hbmMask = mask, hbmColor = color };
        IntPtr cur = CreateIconIndirect(ref ii);
        DeleteObject(color); DeleteObject(mask);
        return cur;
    }

    private static bool IsArrow(CursorKind k) => k is CursorKind.Arrow or CursorKind.Loading;

    private void Render(int size, double scale, double hot, double k, Settings s)
    {
        byte* d = (byte*)_bits;
        new Span<byte>(d, size * size * 4).Clear();

        var toHot = Affine.Translate(hot, hot);
        var fromHot = Affine.Translate(-hot, -hot);
        var stretch = Affine.Rotate(_axis.X).Then(Affine.Scale(1 + 0.38 * k, 1 - 0.18 * k)).Then(Affine.Rotate(-_axis.X));
        var press = Affine.Scale(_press.X, _press.X);
        var bodyM = toHot.Then(press).Then(stretch);
        var glyphM = bodyM.Then(fromHot);
        var artM = bodyM.Then(Affine.Rotate(_lean.X + _sway)).Then(fromHot);
        // Shape change: eased crossfade where the old shape shrinks away while the new one grows in.
        double e = _kindT * _kindT * (3 - 2 * _kindT);
        var growIn = Affine.Scale(1 - MorphShrink * (1 - e), 1 - MorphShrink * (1 - e));
        var shrinkOut = Affine.Scale(1 - MorphShrink * e, 1 - MorphShrink * e);

        double speed = Math.Sqrt(_vx * _vx + _vy * _vy);
        double blurMix = s.Trail ? Math.Clamp((speed - 500) / 2500.0, 0, 0.75) : 0;
        double glow = Math.Clamp(s.Glow, 0, 2);

        double wPrev = _prevKind == _kind ? 0 : 1 - e, wCur = 1 - wPrev;
        double arrowness = (IsArrow(_kind) ? wCur : 0) + (IsArrow(_prevKind) ? wPrev : 0);

        if (glow > 0)
        {
            // The fog sits on each shape's body: the arrow's as Codex places it, the hand's below its
            // fingertip hotspot, and centred on the hotspot for the symmetric glyphs.
            double handness = (_kind == CursorKind.Hand ? wCur : 0) + (_prevKind == CursorKind.Hand ? wPrev : 0);
            double ox = (1 - arrowness) * (Artwork.HotspotCanvas - Artwork.FogCenterX) * scale + handness * Artwork.HandBodyX * scale;
            double oy = (1 - arrowness) * (Artwork.HotspotCanvas - Artwork.FogCenterY) * scale + handness * Artwork.HandBodyY * scale;
            var fogM = glyphM.Then(Affine.Translate(ox, oy));
            Draw(d, size, _set.Fog, fogM, Math.Min(1, glow));
            if (glow > 1) Draw(d, size, _set.FogBlur, fogM, glow - 1);
        }

        if (s.Trail && speed > 700)
        {
            // short streak of blurred ghosts trailing the cursor (DIP velocity -> canvas pixels)
            double strength = Math.Clamp((speed - 700) / 2000.0, 0, 1);
            double gx = -_vx * scale / s.Size, gy = -_vy * scale / s.Size;
            double maxOff = 34 * scale;
            var ghost = IsArrow(_kind) ? Shape(0).blur : Shape(100 + (int)_kind).blur;
            var gm = IsArrow(_kind) ? artM : glyphM;
            ReadOnlySpan<double> alphas = stackalloc double[] { 0.30, 0.17, 0.08 };
            for (int i = 0; i < 3; i++)
            {
                double t = 0.009 * (i + 1);
                double ox = gx * t, oy = gy * t, len = Math.Sqrt(ox * ox + oy * oy);
                if (len > maxOff) { ox *= maxOff / len; oy *= maxOff / len; }
                Draw(d, size, ghost, Affine.Translate(ox, oy).Then(gm), alphas[i] * strength);
            }
        }

        if (wPrev > 0.004) DrawKind(d, size, _prevKind, wPrev, Morph(artM, shrinkOut, hot), Morph(glyphM, shrinkOut, hot), blurMix);
        if (wPrev > 0.004) DrawKind(d, size, _kind, wCur, Morph(artM, growIn, hot), Morph(glyphM, growIn, hot), blurMix);
        else DrawKind(d, size, _kind, wCur, artM, glyphM, blurMix);
    }

    private const double ShapeMorphSeconds = 0.2, MorphShrink = 0.22;

    /// <summary>Applies a scale about the hotspot before the shape's own transform.</summary>
    private static Affine Morph(Affine m, Affine scale, double hot) =>
        m.Then(Affine.Translate(hot, hot)).Then(scale).Then(Affine.Translate(-hot, -hot));

    private void DrawKind(byte* d, int size, CursorKind kind, double w, Affine artM, Affine glyphM, double blurMix)
    {
        if (IsArrow(kind))
        {
            double load = _load.X;
            DrawLayer(d, size, Shape(0), artM, w * (1 - load), blurMix);
            if (load > 0.004) DrawLayer(d, size, Shape(1), artM, w * load, blurMix);
        }
        else DrawLayer(d, size, Shape(100 + (int)kind), glyphM, w, blurMix);
    }

    private static void DrawLayer(byte* d, int size, (Layer art, Layer blur) l, Affine m, double w, double blurMix)
    {
        Draw(d, size, l.art, m, w * (1 - blurMix));
        if (blurMix > 0) Draw(d, size, l.blur, m, w * blurMix);
    }

    /// <summary>Composite a premultiplied layer through an affine transform (bilinear), "source over".</summary>
    private static void Draw(byte* dst, int size, Layer src, Affine m, double alpha)
    {
        if (alpha <= 0.002 || src.MaxX <= src.MinX) return;
        // destination bounds = transformed source bounds
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var (cx, cy) in new[] { (src.MinX, src.MinY), (src.MaxX, src.MinY), (src.MinX, src.MaxY), (src.MaxX, src.MaxY) })
        {
            var (tx, ty) = m.Apply(cx, cy);
            x0 = Math.Min(x0, tx); y0 = Math.Min(y0, ty); x1 = Math.Max(x1, tx); y1 = Math.Max(y1, ty);
        }
        int dx0 = Math.Max(0, (int)Math.Floor(x0) - 1), dy0 = Math.Max(0, (int)Math.Floor(y0) - 1);
        int dx1 = Math.Min(size, (int)Math.Ceiling(x1) + 1), dy1 = Math.Min(size, (int)Math.Ceiling(y1) + 1);
        if (dx1 <= dx0 || dy1 <= dy0) return;
        var inv = m.Inverse();
        uint ga = (uint)Math.Round(Math.Clamp(alpha, 0, 1) * 256);
        fixed (byte* sp = src.P)
        {
            IntPtr s = (IntPtr)sp, d = (IntPtr)dst;
            int rows = dy1 - dy0;
            if (rows * (dx1 - dx0) > 30000 && Environment.ProcessorCount > 1)
            {
                int parts = Math.Min(4, Environment.ProcessorCount);
                Parallel.For(0, parts, part =>
                {
                    int ya = dy0 + rows * part / parts, yb = dy0 + rows * (part + 1) / parts;
                    DrawRows((uint*)s, src.W, src.H, (uint*)d, size, dx0, dx1, ya, yb, inv, ga);
                });
            }
            else DrawRows((uint*)s, src.W, src.H, (uint*)d, size, dx0, dx1, dy0, dy1, inv, ga);
        }
    }

    // Packed-pixel helpers (premultiplied BGRA in a uint). f is a 0..256 weight.
    private static uint Mul(uint p, uint f) =>
        ((((p & 0x00FF00FFu) * f) >> 8) & 0x00FF00FFu) | ((((p >> 8) & 0x00FF00FFu) * f) & 0xFF00FF00u);
    private static uint Lerp(uint a, uint b, uint f) => Mul(a, 256 - f) + Mul(b, f);

    private static void DrawRows(uint* s32, int sw, int sh, uint* d32, int size, int dx0, int dx1, int y0, int y1, Affine inv, uint ga)
    {
        long stepX = (long)(inv.A * 65536), stepY = (long)(inv.B * 65536);
        for (int y = y0; y < y1; y++)
        {
            double cx0 = dx0 + 0.5, cy = y + 0.5;
            long sx = (long)Math.Floor((inv.A * cx0 + inv.C * cy + inv.Tx - 0.5) * 65536);
            long sy = (long)Math.Floor((inv.B * cx0 + inv.D * cy + inv.Ty - 0.5) * 65536);
            uint* row = d32 + y * size;
            for (int x = dx0; x < dx1; x++, sx += stepX, sy += stepY)
            {
                int ix = (int)(sx >> 16), iy = (int)(sy >> 16);
                uint a, b, c, e;
                if ((uint)ix < (uint)(sw - 1) && (uint)iy < (uint)(sh - 1))
                {
                    uint* q = s32 + iy * sw + ix;
                    a = q[0]; b = q[1]; c = q[sw]; e = q[sw + 1];
                }
                else if (ix >= -1 && iy >= -1 && ix < sw && iy < sh)
                {
                    a = Fetch(s32, sw, sh, ix, iy); b = Fetch(s32, sw, sh, ix + 1, iy);
                    c = Fetch(s32, sw, sh, ix, iy + 1); e = Fetch(s32, sw, sh, ix + 1, iy + 1);
                }
                else continue;
                if ((a | b | c | e) == 0) continue;
                uint fx = (uint)((sx >> 8) & 0xFF), fy = (uint)((sy >> 8) & 0xFF);
                uint p = Lerp(Lerp(a, b, fx), Lerp(c, e, fx), fy);
                if (ga != 256) p = Mul(p, ga);
                uint pa = p >> 24;
                if (pa == 0) continue;
                uint inva = 255 - pa;
                row[x] = p + Mul(row[x], inva + (inva >> 7));
            }
        }
    }

    private static uint Fetch(uint* s32, int sw, int sh, int x, int y) =>
        (uint)x < (uint)sw && (uint)y < (uint)sh ? s32[y * sw + x] : 0u;

    private static readonly (string slug, string label, double axis, double k, double lean, double press, double vx, double vy, CursorKind kind, double load, CursorKind? from)[] States =
    {
        ("rest", "Rest", 0, 0, 0, 1, 0, 0, CursorKind.Arrow, 0, null),
        ("pressed", "Pressed", 0, 0, 0, 0.7, 0, 0, CursorKind.Arrow, 0, null),
        ("moving", "Moving", 0, 0.35, 14, 1, 900, 0, CursorKind.Arrow, 0, null),
        ("moving-fast", "Fast + trail", 35, 0.9, 18, 1, 2600, 1800, CursorKind.Arrow, 0, null),
        ("loading", "Loading", 0, 0, 10, 1, 0, 0, CursorKind.Loading, 1, null),
        ("link-hand", "Link", 0, 0, 0, 1, 0, 0, CursorKind.Hand, 0, null),
        ("text", "Text", 0, 0, 0, 1, 0, 0, CursorKind.IBeam, 0, null),
        ("resize-diagonal", "Resize \\", 0, 0, 0, 1, 0, 0, CursorKind.SizeNWSE, 0, null),
        ("resize-diagonal-alt", "Resize /", 0, 0, 0, 1, 0, 0, CursorKind.SizeNESW, 0, null),
        ("resize-horizontal", "Resize \u2194", 0, 0, 0, 1, 0, 0, CursorKind.SizeWE, 0, null),
        ("resize-vertical", "Resize \u2195", 0, 0, 0, 1, 0, 0, CursorKind.SizeNS, 0, null),
        ("move", "Move", 0, 0, 0, 1, 0, 0, CursorKind.SizeAll, 0, null),
        ("crosshair", "Crosshair", 0, 0, 0, 1, 0, 0, CursorKind.Cross, 0, null),
        ("transition-arrow-to-hand-25", "Arrow\u2192hand 25%", 0, 0, 0, 1, 0, 0, CursorKind.Hand, 0.25, CursorKind.Arrow),
        ("transition-arrow-to-hand-50", "Arrow\u2192hand 50%", 0, 0, 0, 1, 0, 0, CursorKind.Hand, 0.5, CursorKind.Arrow),
        ("transition-arrow-to-hand-75", "Arrow\u2192hand 75%", 0, 0, 0, 1, 0, 0, CursorKind.Hand, 0.75, CursorKind.Arrow),
    };

    /// <summary>Renders every animation state as its own transparent bitmap (full canvas, hotspot at the same spot).</summary>
    private static List<(string slug, string label, Bitmap bmp)> RenderStates(Settings s, double scale, out int size, out double hot)
    {
        var o = new Overlay(s);
        size = (int)Math.Ceiling(Artwork.Canvas * scale);
        o.BuildLayers(scale, size, s);
        hot = Artwork.HotspotCanvas * scale;
        var list = new List<(string, string, Bitmap)>();
        IntPtr buf = Marshal.AllocHGlobal(size * size * 4);
        try
        {
            o._bits = buf;
            foreach (var st in States)
            {
                double k = st.k * s.Motion / 0.6;
                o._axis.Snap(st.axis); o._stretch.Snap(k); o._lean.Snap(st.lean); o._press.Snap(st.press);
                o._kind = o._prevKind = st.kind; o._kindT = 1; o._load.Snap(st.load); o._sway = 0;
                if (st.from is CursorKind from) { o._prevKind = from; o._kindT = st.load; o._load.Snap(0); }
                o._vx = st.vx; o._vy = st.vy;
                o.Render(size, scale, hot, k, s);
                using var view = new Bitmap(size, size, size * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, buf);
                var copy = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var cg = Graphics.FromImage(copy)) cg.DrawImageUnscaled(view, 0, 0);
                list.Add((st.slug, st.label, copy));
            }
        }
        finally { o._bits = IntPtr.Zero; Marshal.FreeHGlobal(buf); }
        return list;
    }

    /// <summary>Lays images out in one sheet: a light row and a dark row, optional labels and click-point marks.</summary>
    private static Bitmap Sheet(IReadOnlyList<(string label, Bitmap bmp, Point hotspot)> items, int cell, bool labels, bool marks)
    {
        int labelH = labels ? 34 : 0;
        var sheet = new Bitmap(cell * items.Count, labelH + 2 * cell, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(sheet);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.FillRectangle(new SolidBrush(Color.White), 0, 0, sheet.Width, labelH);
        g.FillRectangle(new SolidBrush(Color.FromArgb(236, 238, 242)), 0, labelH, sheet.Width, cell);
        g.FillRectangle(new SolidBrush(Color.FromArgb(30, 32, 38)), 0, labelH + cell, sheet.Width, cell);
        using var font = new Font("Segoe UI", 15f, GraphicsUnit.Pixel);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        for (int i = 0; i < items.Count; i++)
        {
            var (label, bmp, hs) = items[i];
            if (labels) g.DrawString(label, font, Brushes.DimGray, new RectangleF(i * cell, 0, cell, labelH), fmt);
            for (int row = 0; row < 2; row++)
            {
                int ox = i * cell + (cell - bmp.Width) / 2, oy = labelH + row * cell + (cell - bmp.Height) / 2;
                g.DrawImageUnscaled(bmp, ox, oy);
                if (marks) g.FillRectangle(Brushes.Red, ox + hs.X - 1, oy + hs.Y - 1, 3, 3);
            }
        }
        return sheet;
    }

    /// <summary>Renders a sheet of every animation state on light and dark backgrounds (developer view, hotspots marked).</summary>
    public static void SnapshotSheet(string path, Settings s, double scale)
    {
        var states = RenderStates(s, scale, out int size, out double hot);
        var h = new Point((int)Math.Round(hot), (int)Math.Round(hot));
        using var sheet = Sheet(states.Select(x => (x.label, x.bmp, h)).ToList(), size, labels: true, marks: true);
        sheet.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        foreach (var x in states) x.bmp.Dispose();
    }

    private static readonly Dictionary<uint, (string slug, string label)> CursorNames = new()
    {
        [32512] = ("arrow", "Arrow"), [32649] = ("link-hand", "Link"), [32650] = ("app-starting", "App starting"),
        [32514] = ("busy", "Busy"), [32513] = ("text", "Text"), [32515] = ("crosshair", "Crosshair"),
        [32642] = ("resize-diagonal", "Resize \\"), [32643] = ("resize-diagonal-alt", "Resize /"),
        [32644] = ("resize-horizontal", "Resize \u2194"), [32645] = ("resize-vertical", "Resize \u2195"), [32646] = ("move", "Move"),
    };

    /// <summary>Builds the Codex hardware cursors (without installing them) as bitmaps with their hotspots.</summary>
    private static List<(string slug, string label, Bitmap bmp, Point hotspot)> RenderHardwareCursors(Settings s, double scale)
    {
        var o = new Overlay(s);
        int size = (int)Math.Ceiling(Artwork.Canvas * scale);
        o.BuildLayers(scale, size, s);
        o.BuildCodexCursors(s, scale, size);
        var list = new List<(string, string, Bitmap, Point)>();
        foreach (var (id, h) in CursorGuard.CodexCursors)
        {
            GetIconInfo(h, out ICONINFO ii);
            var bmp = Icon.FromHandle(h).ToBitmap();
            var (slug, label) = CursorNames.TryGetValue(id, out var n) ? n : (id.ToString(), id.ToString());
            list.Add((slug, label, bmp, new Point(ii.xHotspot, ii.yHotspot)));
            DeleteObject(ii.hbmColor); DeleteObject(ii.hbmMask);
        }
        return list;
    }

    /// <summary>Draws the hardware cursors in one sheet with their click points in red.</summary>
    public static void CursorSheet(string path, Settings s, double scale)
    {
        var cursors = RenderHardwareCursors(s, scale);
        int cell = cursors.Max(c => Math.Max(c.bmp.Width, c.bmp.Height)) + 40;
        using var sheet = Sheet(cursors.Select(c => (c.label, c.bmp, c.hotspot)).ToList(), cell, labels: true, marks: true);
        sheet.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        foreach (var c in cursors) c.bmp.Dispose();
    }

    /// <summary>
    /// Writes the repository's preview assets with default settings: each overlay state and each hardware cursor
    /// as its own transparent PNG, plus combined sheets of both.
    /// </summary>
    public static void ExportAssets(string dir, double scale)
    {
        var s = new Settings();
        string statesDir = Path.Combine(dir, "states"), cursorsDir = Path.Combine(dir, "cursors");
        Directory.CreateDirectory(statesDir);
        Directory.CreateDirectory(cursorsDir);

        var states = RenderStates(s, scale, out int size, out _);
        foreach (var x in states) x.bmp.Save(Path.Combine(statesDir, x.slug + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        using (var sheet = Sheet(states.Select(x => (x.label, x.bmp, Point.Empty)).ToList(), size, labels: true, marks: false))
            sheet.Save(Path.Combine(dir, "preview.png"), System.Drawing.Imaging.ImageFormat.Png);
        foreach (var x in states) x.bmp.Dispose();

        var cursors = RenderHardwareCursors(s, scale);
        foreach (var c in cursors) c.bmp.Save(Path.Combine(cursorsDir, c.slug + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        int cell = cursors.Max(c => Math.Max(c.bmp.Width, c.bmp.Height)) + 40;
        using (var sheet = Sheet(cursors.Select(c => (c.label, c.bmp, c.hotspot)).ToList(), cell, labels: true, marks: true))
            sheet.Save(Path.Combine(dir, "hardware-cursors.png"), System.Drawing.Imaging.ImageFormat.Png);
        foreach (var c in cursors) c.bmp.Dispose();
    }

    /// <summary>Times the worst-case frame (fast diagonal + trail + stretch) and writes the result to the log.</summary>
    public static string Bench(Settings s, double scale)
    {
        var o = new Overlay(s);
        int size = (int)Math.Ceiling(Artwork.Canvas * scale);
        var sw = Stopwatch.StartNew();
        o.BuildLayers(scale, size, s);
        double build = sw.Elapsed.TotalMilliseconds;
        IntPtr buf = Marshal.AllocHGlobal(size * size * 4);
        try
        {
            o._bits = buf;
            o._axis.Snap(35); o._stretch.Snap(0.6); o._lean.Snap(18); o._press.Snap(0.9); o._vx = 2600; o._vy = 1800;
            double hot = Artwork.HotspotCanvas * scale;
            for (int i = 0; i < 30; i++) o.Render(size, scale, hot, 0.6, s); // warm-up / JIT
            sw.Restart();
            const int n = 300;
            for (int i = 0; i < n; i++) { o._lean.Snap(18 + i % 5); o.Render(size, scale, hot, 0.6, s); }
            string r = $"bench: scale {scale}, canvas {size}px, layer build {build:F1} ms, worst-case frame {sw.Elapsed.TotalMilliseconds / n:F2} ms";
            Log.Write(r);
            return r;
        }
        finally { o._bits = IntPtr.Zero; Marshal.FreeHGlobal(buf); }
    }

    /// <summary>The app icon: the resting arrow centred in a square of 32 canvas units, with its
    /// glow faded out in a circle so it never meets the square's edge. n x n pixels.</summary>
    public static Bitmap IconImage(int n, Settings s)
    {
        const double cx = 67.3, cy = 67.2, span = 32, fadeIn = 11.5, fadeOut = 15.5;
        int k = Math.Max(2, (int)Math.Ceiling(n * 2 / span));   // render at >= 2x, then downsample
        int size = 126 * k;
        var (r, gg, b) = s.Rgb();
        var fog = Artwork.RenderFog(size, k, r, gg, b);
        var arrow = Artwork.RenderArrow(size, k, BodyFill);
        var buf = new byte[size * size * 4];
        fixed (byte* d = buf)
        {
            Draw(d, size, fog, Affine.Identity, Math.Min(1, s.Glow));
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double dx = (x + 0.5) / k - cx, dy = (y + 0.5) / k - cy;
                    double t = Math.Clamp((fadeOut - Math.Sqrt(dx * dx + dy * dy)) / (fadeOut - fadeIn), 0, 1);
                    double m = t * t * (3 - 2 * t);
                    if (m >= 1) continue;
                    byte* p = d + (y * size + x) * 4;
                    for (int c = 0; c < 4; c++) p[c] = (byte)(p[c] * m);
                }
            Draw(d, size, arrow, Affine.Identity, 1);
        }
        using var full = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = full.LockBits(new Rectangle(0, 0, size, size), System.Drawing.Imaging.ImageLockMode.WriteOnly, full.PixelFormat);
        for (int y = 0; y < size; y++) Marshal.Copy(buf, y * size * 4, data.Scan0 + y * data.Stride, size * 4);
        full.UnlockBits(data);

        var bmp = new Bitmap(n, n, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        float h = (float)(span / 2 * k);
        g.DrawImage(full, new RectangleF(0, 0, n, n), new RectangleF((float)(cx * k) - h, (float)(cy * k) - h, 2 * h, 2 * h), GraphicsUnit.Pixel);
        return bmp;
    }

    /// <summary>Writes a multi-size .ico (PNG entries) of the app icon.</summary>
    public static void ExportIcon(string path)
    {
        var s = new Settings();
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = sizes.Select(n =>
        {
            using var b = IconImage(n, s);
            using var ms = new MemoryStream();
            b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }).ToArray();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write((ushort)32);
            w.Write(pngs[i].Length); w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }

    /// <summary>Static preview (no motion) for the tray icon / settings window.</summary>
    public static Bitmap Preview(int px, Settings s)
    {
        double scale = px / Artwork.Canvas;
        int size = px;
        var (r, g, b) = s.Rgb();
        var fog = Artwork.RenderFog(size, scale, r, g, b);
        var arrow = Artwork.RenderArrow(size, scale, BodyFill);
        var buf = new byte[size * size * 4];
        fixed (byte* d = buf)
        {
            Draw(d, size, fog, Affine.Identity, Math.Min(1, s.Glow));
            Draw(d, size, arrow, Affine.Identity, 1);
        }
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, size, size), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        for (int y = 0; y < size; y++) Marshal.Copy(buf, y * size * 4, data.Scan0 + y * data.Stride, size * 4);
        bmp.UnlockBits(data);
        return bmp;
    }
}
