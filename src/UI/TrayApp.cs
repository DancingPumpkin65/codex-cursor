using System.Diagnostics;
using System.Runtime.InteropServices;
using static CodexCursor.Native;

namespace CodexCursor;

internal sealed class TrayApp : ApplicationContext
{
    private const int HotkeyId = 0xC0DE;
    private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;

    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _enabledItem, _autostartItem;
    private readonly HotkeyWindow _hotkeyWindow;
    private readonly System.Windows.Forms.Timer _heartbeat;
    private readonly Overlay _overlay;
    private Settings _settings;
    private SettingsForm _settingsForm;
    private IntPtr _hook;
    private HookProc _hookProc;
    private bool _stalled;

    public TrayApp()
    {
        _settings = Settings.Load();
        _overlay = new Overlay(_settings);

        var menu = new ContextMenuStrip();
        _enabledItem = new ToolStripMenuItem("Enabled", null, (_, _) => SetEnabled(!_settings.Enabled, true)) { Checked = _settings.Enabled };
        menu.Items.Add(_enabledItem);
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        _autostartItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutostart()) { Checked = SafeAutostart() };
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Emergency off: Ctrl+Alt+Shift+C") { Enabled = false });
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Text = "Codex Cursor" };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) SetEnabled(!_settings.Enabled, true); };
        UpdateIcon();

        _hotkeyWindow = new HotkeyWindow(EmergencyOff);
        if (!RegisterHotKey(_hotkeyWindow.Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, (uint)Keys.C))
        {
            Log.Write("RegisterHotKey failed: " + Marshal.GetLastWin32Error());
            _tray.ShowBalloonTip(5000, "Codex Cursor", "Ctrl+Alt+Shift+C is used by another app; use the tray icon to disable.", ToolTipIcon.Warning);
        }

        InstallHook();
        _overlay.Start();
        SetEnabled(_settings.Enabled, false);

        _heartbeat = new System.Windows.Forms.Timer { Interval = 250 };
        _heartbeat.Tick += (_, _) => Heartbeat();
        _heartbeat.Start();
    }

    private static bool SafeAutostart() { try { return Autostart.IsEnabled(); } catch { return false; } }

    private void SetEnabled(bool on, bool save)
    {
        _settings.Enabled = on;
        _enabledItem.Checked = on;
        if (on)
        {
            CursorGuard.Hide(_settings.ReplaceHand, includeAppStarting: true);
            _overlay.SetEnabled(true);
        }
        else
        {
            _overlay.SetEnabled(false);
            CursorGuard.Restore();
        }
        UpdateIcon();
        if (save) _settings.Save();
    }

    private void EmergencyOff()
    {
        // Restore first, then tell the overlay. Never depends on the render thread.
        CursorGuard.Restore();
        SetEnabled(false, true);
        _tray.ShowBalloonTip(2500, "Codex Cursor", "Disabled - normal cursor restored. Re-enable from the tray icon.", ToolTipIcon.Info);
    }

    private void Heartbeat()
    {
        if (!_settings.Enabled) return;
        if (_overlay.Fault != null || !_overlay.IsAlive)
        {
            Log.Write("Overlay thread is gone; restoring cursor");
            CursorGuard.Restore();
            SetEnabled(false, false);
            _tray.ShowBalloonTip(5000, "Codex Cursor", "The overlay stopped unexpectedly and was disabled. Your normal cursor is back.", ToolTipIcon.Error);
            return;
        }
        double age = (Stopwatch.GetTimestamp() - Volatile.Read(ref _overlay.LastFrameTicks)) / (double)Stopwatch.Frequency;
        if (age > 1.0 && !_stalled)
        {
            _stalled = true;
            Log.Write($"Render stalled ({age:F1}s); showing real cursor");
            CursorGuard.TempShow(); // the render thread re-hides when it recovers
        }
        else if (age < 0.5) _stalled = false;
    }

    private void InstallHook()
    {
        _hookProc = HookCallback;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(IntPtr.Zero), 0);
        if (_hook == IntPtr.Zero) Log.Write("SetWindowsHookEx failed: " + Marshal.GetLastWin32Error() + " (falling back to polling)");
    }

    private IntPtr HookCallback(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            int msg = (int)w;
            int bit = msg switch { 0x201 or 0x202 => 1, 0x204 or 0x205 => 2, 0x207 or 0x208 => 4, 0x20B or 0x20C => 8, _ => 0 };
            if (bit != 0)
            {
                bool down = msg is 0x201 or 0x204 or 0x207 or 0x20B;
                if (down)
                {
                    Interlocked.Or(ref _overlay.HookButtons, bit);
                    Interlocked.Increment(ref _overlay.PressSerial);
                }
                else Interlocked.And(ref _overlay.HookButtons, ~bit);
            }
        }
        return CallNextHookEx(_hook, code, w, l);
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false }) { _settingsForm.Activate(); return; }
        _settingsForm = new SettingsForm(_settings.Clone(), ApplySettings);
        _settingsForm.Show();
    }

    private void ApplySettings(Settings s)
    {
        bool handChanged = s.ReplaceHand != _settings.ReplaceHand;
        s.Enabled = _settings.Enabled;
        _settings = s;
        _overlay.SetSettings(s);
        if (handChanged && _settings.Enabled) CursorGuard.Hide(s.ReplaceHand, true);
        _settings.Save();
        UpdateIcon();
    }

    private void ToggleAutostart()
    {
        try
        {
            Autostart.Set(!_autostartItem.Checked);
            _autostartItem.Checked = Autostart.IsEnabled();
        }
        catch (Exception e) { MessageBox.Show("Could not change the start-up setting: " + e.Message, "Codex Cursor"); }
    }

    private void UpdateIcon()
    {
        try
        {
            using var full = Overlay.Preview(252, _settings);
            using var icon = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(icon))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                // crop around the arrow (canvas units 52..80)
                var srcRect = new RectangleF(52 * 2, 52 * 2, 28 * 2, 28 * 2);
                g.DrawImage(full, new RectangleF(0, 0, 32, 32), srcRect, GraphicsUnit.Pixel);
                if (!_settings.Enabled)
                {
                    using var pen = new Pen(Color.FromArgb(230, 220, 60, 60), 3);
                    g.DrawLine(pen, 4, 28, 28, 4);
                }
            }
            IntPtr h = icon.GetHicon();
            var old = _tray.Icon;
            _tray.Icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIconSafe(h);
            old?.Dispose();
            _tray.Text = _settings.Enabled ? "Codex Cursor - on" : "Codex Cursor - off";
        }
        catch (Exception e) { Log.Write("Icon: " + e.Message); _tray.Icon ??= SystemIcons.Application; }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    private static void DestroyIconSafe(IntPtr h) { try { DestroyIcon(h); } catch { } }

    private void ExitApp()
    {
        CursorGuard.Restore();
        _overlay.SetEnabled(false);
        _overlay.Stop();
        _tray.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CursorGuard.Restore();
            _heartbeat?.Stop();
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
            _hotkeyWindow.DestroyHandle();
            _tray.Dispose();
            _overlay.Stop();
        }
        base.Dispose(disposing);
    }

    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action _onHotkey;
        public HotkeyWindow(Action onHotkey) { _onHotkey = onHotkey; CreateHandle(new CreateParams { Caption = "CodexCursorHotkey" }); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)WM_HOTKEY && (int)m.WParam == HotkeyId) _onHotkey();
            base.WndProc(ref m);
        }
    }
}
