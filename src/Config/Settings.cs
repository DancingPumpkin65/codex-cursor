using System.Text.Json;
using Microsoft.Win32;

namespace CodexCursor;

internal sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public double Size { get; set; } = 1.0;          // multiplier on the 18 DIP Codex arrow
    public string Color { get; set; } = "#339CFF";   // Codex default theme accent
    public double Glow { get; set; } = 1.0;          // 1.0 = Codex fog strength
    public double Speed { get; set; } = 1.0;         // animation speed multiplier
    public bool Trail { get; set; } = true;          // motion blur / streak while moving fast
    public double Motion { get; set; } = 0.6;        // scoot tilt/stretch intensity (0 = rigid)
    public bool ReplaceHand { get; set; } = true;    // also replace the link-select hand
    public double Smoothing { get; set; } = 0.0;     // 0 = follow the pointer exactly; >0 = glide

    public Settings Clone() => (Settings)MemberwiseClone();

    public (byte r, byte g, byte b) Rgb()
    {
        try
        {
            var c = ColorTranslator.FromHtml(Color);
            return (c.R, c.G, c.B);
        }
        catch { return (0x33, 0x9C, 0xFF); }
    }

    private static string FilePath => Path.Combine(CursorGuard.DataDir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                s.Size = Math.Clamp(s.Size, 0.5, 3);
                s.Glow = Math.Clamp(s.Glow, 0, 2);
                s.Speed = Math.Clamp(s.Speed, 0.25, 3);
                s.Motion = Math.Clamp(s.Motion, 0, 1);
                s.Smoothing = Math.Clamp(s.Smoothing, 0, 1);
                return s;
            }
        }
        catch (Exception e) { Log.Write("Settings load failed: " + e.Message); }
        return new Settings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) { Log.Write("Settings save failed: " + e.Message); }
    }
}

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "CodexCursor";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string v && v.Contains(Environment.ProcessPath!, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool on)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue(Name, false);
        }
        // Explorer sometimes reads the Run key at sign-in without launching the entry, so a
        // sign-in task in Task Scheduler is a second launcher. The single-instance mutex makes
        // a double launch harmless.
        try { if (on) CreateTask(); else Schtasks($"/Delete /TN \"{Name}\" /F"); }
        catch (Exception e) { Log.Write("Start-up task: " + e.Message); }
    }

    /// <summary>Re-registers both launchers for this exe's path when start-up is on.</summary>
    public static void Refresh()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        if (k?.GetValue(Name) is string) Set(true);
    }

    private static void CreateTask()
    {
        string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        string exe = System.Security.SecurityElement.Escape(Environment.ProcessPath!);
        string u = System.Security.SecurityElement.Escape(user);
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts Codex Cursor when you sign in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{u}</UserId><Delay>PT3S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{u}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{exe}</Command></Exec></Actions>
            </Task>
            """;
        string file = Path.Combine(Path.GetTempPath(), "CodexCursor.task.xml");
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        try { Schtasks($"/Create /TN \"{Name}\" /XML \"{file}\" /F"); }
        finally { try { File.Delete(file); } catch { } }
    }

    private static void Schtasks(string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        if (p.ExitCode != 0 && !args.StartsWith("/Delete")) throw new InvalidOperationException(err.Trim());
    }
}
