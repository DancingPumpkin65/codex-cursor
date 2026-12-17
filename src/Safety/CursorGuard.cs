using System.Diagnostics;
using static CodexCursor.Native;

namespace CodexCursor;

/// <summary>
/// Owns every change made to the system cursors. The real cursor is hidden by
/// swapping the standard cursors listed in <see cref="Shapes"/> (arrow, optional hand,
/// busy, I-beam, resize, move, cross) for a fully transparent cursor via SetSystemCursor. It is restored with
/// SystemParametersInfo(SPI_SETCURSORS), which reloads the user's own cursor
/// scheme from the registry. A flag file records that cursors are hidden so a
/// watchdog process or the next start can restore them after a crash or kill.
/// </summary>
internal static class CursorGuard
{
    private static readonly object Gate = new();
    private static IntPtr _blank;
    private static readonly Dictionary<uint, IntPtr> Originals = new();
    private static uint[] _hiddenIds = Array.Empty<uint>();

    /// <summary>Handles of the shared system cursors we replace (stable across SetSystemCursor).</summary>
    public static IntPtr ArrowHandle, HandHandle, AppStartingHandle;

    /// <summary>Every system cursor id we may replace, and the Codex-style shape drawn for it.</summary>
    public static readonly (uint id, CursorKind kind)[] Shapes =
    {
        (32512, CursorKind.Arrow),      // OCR_NORMAL
        (32649, CursorKind.Hand),       // OCR_HAND (optional)
        (32650, CursorKind.Loading),    // OCR_APPSTARTING
        (32514, CursorKind.Loading),    // OCR_WAIT
        (32513, CursorKind.IBeam),      // OCR_IBEAM
        (32515, CursorKind.Cross),      // OCR_CROSS
        (32642, CursorKind.SizeNWSE),
        (32643, CursorKind.SizeNESW),
        (32644, CursorKind.SizeWE),
        (32645, CursorKind.SizeNS),
        (32646, CursorKind.SizeAll),
    };
    private static readonly Dictionary<IntPtr, (uint id, CursorKind kind)> ByHandle = new();

    // Real (hardware) cursors drawn with the Codex artwork, built by the overlay for the current monitor scale.
    // Used instead of the user's own cursors wherever the overlay cannot be seen (taskbar previews,
    // Start, snipping), because hardware cursors draw above every window layer.
    private static Dictionary<uint, IntPtr> _codex = new();

    public static IReadOnlyDictionary<uint, IntPtr> CodexCursors => _codex;

    public static void SetCodexCursors(Dictionary<uint, IntPtr> map)
    {
        lock (Gate)
        {
            var old = _codex;
            _codex = map;
            if (Hidden && TempShown)
                foreach (uint id in _hiddenIds) ShowTemp(id);
            foreach (var h in old.Values) DestroyCursor(h);
        }
    }

    private static void ShowTemp(uint id)
    {
        if (_codex.TryGetValue(id, out IntPtr c) && c != IntPtr.Zero) SetSystemCursor(CopyIcon(c), id);
        else if (Originals.TryGetValue(id, out IntPtr orig) && orig != IntPtr.Zero) SetSystemCursor(CopyIcon(orig), id);
    }

    public static bool Hidden { get; private set; }      // flag written, our cursors installed
    public static bool TempShown { get; private set; }   // hidden logically but real cursor temporarily visible

    public static string DataDir
    {
        get
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexCursor");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string FlagPath => Path.Combine(DataDir, "cursor-hidden.flag");

    /// <summary>Called at start-up before anything else: undo a previous run that died with cursors hidden.</summary>
    public static bool RecoverStaleState()
    {
        try
        {
            if (!File.Exists(FlagPath)) return false;
            RestoreSystemCursors();
            File.Delete(FlagPath);
            Log.Write("Recovered stale hidden-cursor state from a previous run");
            return true;
        }
        catch (Exception e) { Log.Write("RecoverStaleState: " + e.Message); RestoreSystemCursors(); return true; }
    }

    public static void Init()
    {
        lock (Gate)
        {
            ArrowHandle = LoadCursor(IntPtr.Zero, IDC_ARROW);
            HandHandle = LoadCursor(IntPtr.Zero, IDC_HAND);
            AppStartingHandle = LoadCursor(IntPtr.Zero, IDC_APPSTARTING);
            foreach (var (id, kind) in Shapes)
            {
                IntPtr shared = LoadCursor(IntPtr.Zero, (IntPtr)(int)id);
                if (shared == IntPtr.Zero) continue;
                Originals[id] = CopyIcon(shared);
                ByHandle[shared] = (id, kind);
            }
            // 32x32 cursor: AND mask all 1s (keep screen), XOR mask all 0s => fully transparent.
            byte[] and = Enumerable.Repeat((byte)0xFF, 32 * 4).ToArray();
            byte[] xor = new byte[32 * 4];
            _blank = CreateCursor(GetModuleHandle(IntPtr.Zero), 0, 0, 32, 32, and, xor);
            if (_blank == IntPtr.Zero) Log.Write("CreateCursor(blank) failed");
        }
    }

    public static bool IsReplacedShape(IntPtr hCursor) => KindOf(hCursor) != null;

    /// <summary>The shape to draw for the current cursor, or null if that cursor is not one we replaced.</summary>
    public static CursorKind? KindOf(IntPtr hCursor)
    {
        if (hCursor == IntPtr.Zero || !ByHandle.TryGetValue(hCursor, out var e)) return null;
        return _hiddenIds.Contains(e.id) ? e.kind : null;
    }

    public static void Hide(bool includeHand, bool includeAppStarting)
    {
        lock (Gate)
        {
            if (_blank == IntPtr.Zero) return;
            var ids = new List<uint>();
            foreach (var (id, _) in Shapes)
            {
                if (id == OCR_HAND && !includeHand) continue;
                if (id == OCR_APPSTARTING && !includeAppStarting) continue;
                if (Originals.ContainsKey(id)) ids.Add(id);
            }
            // Write the flag BEFORE touching cursors so a crash at any point is recoverable.
            File.WriteAllText(FlagPath, Environment.ProcessId.ToString());
            if (Hidden && !TempShown && ids.SequenceEqual(_hiddenIds)) return;
            if (Hidden) RestoreSystemCursors();   // id set changed: start from the user's scheme again
            _hiddenIds = ids.ToArray();
            foreach (uint id in _hiddenIds)
                SetSystemCursor(CopyIcon(_blank), id); // SetSystemCursor takes ownership of the copy
            Hidden = true;
            TempShown = false;
        }
    }

    /// <summary>Make a real cursor (Codex artwork when built, else the user's own) visible without leaving the hidden state (UAC desktop, Start menu, render stall).</summary>
    public static void TempShow()
    {
        lock (Gate)
        {
            if (!Hidden || TempShown) return;
            foreach (uint id in _hiddenIds) ShowTemp(id);
            TempShown = true;
        }
    }

    public static void ReHide()
    {
        lock (Gate)
        {
            if (!Hidden || !TempShown) return;
            foreach (uint id in _hiddenIds)
                SetSystemCursor(CopyIcon(_blank), id);
            TempShown = false;
        }
    }

    /// <summary>Full restore. Safe to call any number of times, from any thread.</summary>
    public static void Restore()
    {
        lock (Gate)
        {
            if (Hidden || File.Exists(FlagPath)) RestoreSystemCursors();
            Hidden = false;
            TempShown = false;
            try { File.Delete(FlagPath); } catch { /* best effort */ }
        }
    }

    public static void RestoreSystemCursors()
    {
        // Reloads every system cursor from the user's current scheme (HKCU\Control Panel\Cursors).
        SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
    }

    // ---------------------------------------------------------------- watchdog

    public static void StartWatchdog()
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, $"--watchdog {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(psi);
        }
        catch (Exception e) { Log.Write("Watchdog start failed: " + e.Message); }
    }

    /// <summary>
    /// Runs in the separate watchdog process. Waits for the parent to exit and restores the
    /// cursors if it left them hidden (crash, Task Manager kill). While waiting it also watches
    /// Ctrl+Alt+Shift+C itself, so the emergency hotkey works even if the main process hangs.
    /// </summary>
    public static int RunWatchdog(int parentPid)
    {
        IntPtr h = OpenProcess(SYNCHRONIZE | PROCESS_TERMINATE, false, (uint)parentPid);
        if (h == IntPtr.Zero) h = OpenProcess(SYNCHRONIZE, false, (uint)parentPid);
        if (h == IntPtr.Zero) return 1;

        static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        bool prev = false;
        while (WaitForSingleObject(h, 50) == 0x102 /* WAIT_TIMEOUT */)
        {
            bool combo = Down(0x11) && Down(0x12) && Down(0x10) && Down('C');
            if (combo && !prev && File.Exists(FlagPath))
            {
                RestoreSystemCursors();
                Log.Write("Watchdog: emergency hotkey -> cursors restored");
                for (int i = 0; i < 30 && File.Exists(FlagPath); i++) Thread.Sleep(50);
                if (File.Exists(FlagPath) && SafeRead(FlagPath) == parentPid.ToString())
                {
                    Log.Write("Watchdog: main process did not respond to the hotkey; terminating it");
                    TerminateProcess(h, 1);
                }
            }
            prev = combo;
        }
        CloseHandle(h);

        try
        {
            if (File.Exists(FlagPath) && SafeRead(FlagPath) == parentPid.ToString())
            {
                RestoreSystemCursors();
                File.Delete(FlagPath);
                Log.Write($"Watchdog restored cursors after process {parentPid} ended unexpectedly");
            }
        }
        catch (Exception e) { RestoreSystemCursors(); Log.Write("Watchdog: " + e.Message); }
        return 0;
    }

    private static string SafeRead(string p) { try { return File.ReadAllText(p).Trim(); } catch { return ""; } }
}

internal enum CursorKind { Arrow, Loading, IBeam, Cross, SizeNWSE, SizeNESW, SizeWE, SizeNS, SizeAll, Hand }

internal static class Log
{
    private static readonly object Gate = new();
    public static void Write(string s)
    {
        try
        {
            lock (Gate)
            {
                string p = Path.Combine(CursorGuard.DataDir, "log.txt");
                if (File.Exists(p) && new FileInfo(p).Length > 256 * 1024) File.Delete(p);
                File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {s}{Environment.NewLine}");
            }
        }
        catch { /* logging must never throw */ }
    }
}
