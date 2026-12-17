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
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(Name, false);
    }
}
