using Microsoft.Win32;

namespace CodexCursor;

internal static class Program
{
    private static Mutex _single;

    [STAThread]
    private static int Main(string[] args)
    {
        // Helper modes that never touch the overlay.
        if (args.Length >= 2 && args[0] == "--watchdog" && int.TryParse(args[1], out int pid))
            return CursorGuard.RunWatchdog(pid);
        if (args.Length >= 1 && args[0] == "--restore")
        {
            CursorGuard.RestoreSystemCursors();
            try { File.Delete(CursorGuard.FlagPath); } catch { }
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--snapshot")
        {
            double scale = args.Length >= 3 && double.TryParse(args[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double sc) ? sc : 3;
            Overlay.SnapshotSheet(args[1], Settings.Load(), scale);
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--cursor-sheet")
        {
            double scale = args.Length >= 3 && double.TryParse(args[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double sc) ? sc : 2.5;
            Overlay.CursorSheet(args[1], Settings.Load(), scale);
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--export-assets")
        {
            double scale = args.Length >= 3 && double.TryParse(args[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double sc) ? sc : 2;
            Overlay.ExportAssets(args[1], scale);
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--export-icon")
        {
            Overlay.ExportIcon(args[1]);
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--settings-smoke")
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            var f = new SettingsForm(Settings.Load(), _ => { });
            f.Shown += async (_, _) =>
            {
                await Task.Delay(800);
                using var bmp = new Bitmap(f.Width, f.Height);
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(args[1]);
                f.Close();
            };
            Application.Run(f);
            return 0;
        }
        if (args.Length >= 1 && args[0] == "--bench")
        {
            foreach (double sc in new[] { 1.0, 1.5, 2.5, 4.0 }) Overlay.Bench(Settings.Load(), sc);
            return 0;
        }
        bool uninstall = args.Length >= 1 && args[0] == "--uninstall";

        _single = new Mutex(true, @"Local\CodexCursorOverlay.SingleInstance", out bool first);
        if (!first && !uninstall) return 0;

        // Safety nets: restore the real cursor however this process ends.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { CursorGuard.Restore(); Log.Write("Unhandled: " + e.ExceptionObject); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CursorGuard.Restore();
        Application.ThreadException += (_, e) => { CursorGuard.Restore(); Log.Write("UI thread exception: " + e.Exception); Application.Exit(); };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        SystemEvents.SessionEnding += (_, _) => CursorGuard.Restore();

        CursorGuard.RecoverStaleState();

        if (uninstall)
        {
            Autostart.Set(false);
            CursorGuard.RestoreSystemCursors();
            try { Directory.Delete(CursorGuard.DataDir, true); } catch { }
            MessageBox.Show("Codex Cursor: start-up entry removed, cursors restored and settings deleted.\nYou can now delete CodexCursor.exe.",
                "Codex Cursor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        CursorGuard.Init();
        CursorGuard.StartWatchdog();
        Log.Write("Started " + Environment.ProcessPath);
        ThreadPool.QueueUserWorkItem(_ => { try { Autostart.Refresh(); } catch (Exception e) { Log.Write("Autostart refresh: " + e.Message); } });
        try
        {
            using var app = new TrayApp();
            Application.Run(app);
        }
        finally
        {
            CursorGuard.Restore();
            Log.Write("Exited");
        }
        return 0;
    }
}
