using DeepSeekHarnessLauncher;

string fixture = Path.Combine(AppContext.BaseDirectory, "skill-toggle-" + Guid.NewGuid().ToString("N"));
string previous = Environment.GetEnvironmentVariable("DSH_AGENTS_HOME");
var settings = new LauncherSettings { DshRoot = fixture };
string skills = Path.Combine(fixture, "skills");
LauncherSettingsStore.DirectoryPath = Path.Combine(fixture, "settings");
int checks = 0;
void Check(bool value, string detail)
{
    if (!value) throw new Exception(detail);
    checks++;
}
SkillEntry Read(string name) => SkillStore.Scan(settings).Single(e => e.Name == name);
string Put(string path, string contents)
{
    string file = Path.GetFullPath(Path.Combine(skills, path));
    Directory.CreateDirectory(Path.GetDirectoryName(file));
    File.WriteAllText(file, contents);
    return file;
}

try
{
    Environment.SetEnvironmentVariable("DSH_AGENTS_HOME", Path.Combine(fixture, "agents"));
    var flat = Put("笔记.v2.md", "text");
    var package = Put("pack/SKILL.md", "bundle");
    Put("SKILL.md.disabled", "reserved");
    Put(".hidden.md.disabled", "hidden");
    Put("extra.md.bak", "backup");
    Put("extra.md.disabled.disabled", "invalid");
    Check(SkillStore.Scan(settings).Count == 2, "Exclude metadata, backups and repeated suffixes.");
    foreach (var (name, file) in new[] { ("笔记.v2", flat), ("pack", package) })
    {
        var active = Read(name);
        byte[] original = File.ReadAllBytes(file);
        Check(SkillStore.Disable(active, out var error), error);
        Check(!File.Exists(file) && File.Exists(file + ".disabled"), "Disable must rename only the skill.");
        var off = Read(name);
        Check(off.Disabled && off.FilePath == file + ".disabled", $"Unexpected disabled entry for {name}: {off.FilePath}");
        Check(!SkillStore.Disable(off, out _), "Do not double-disable.");
        Check(SkillStore.Enable(off, out error), error);
        Check(!Read(name).Disabled && File.ReadAllBytes(file).SequenceEqual(original), "Round trip changed contents.");
        Check(!SkillStore.Enable(off, out _), "Do not repeat a stale operation.");
    }
    var disabled = Put("custom.MD.DISABLED", "---\nname: Personal\n---\nprivate");
    Check(Read("Personal").Disabled, "Recognize uppercase extension and preserve frontmatter name.");
    var conflicting = Put("custom.MD", "---\nname: Primary\n---\nkeep");
    Check(!SkillStore.Disable(Read("Primary"), out _) && File.ReadAllText(disabled).EndsWith("private"),
        "Refuse existing destination without overwriting.");
    Check(SkillStore.Scan(settings).Count == 3, "Prefer active file when both forms exist.");
    Check(SkillStore.Delete(Read("Primary"), out var deletionError), deletionError);
    Check(!File.Exists(conflicting) && File.Exists(disabled), "Delete must leave an independent sibling untouched.");
    Check(SkillStore.Delete(Read("Personal"), out deletionError), deletionError);
    Check(Directory.GetFiles(SkillStore.TrashDirectory, "*", SearchOption.AllDirectories).Length == 2,
        "Both flat files must remain recoverable in trash.");
    Console.WriteLine($"PASS {checks} skill file checks.");
}
finally
{
    Environment.SetEnvironmentVariable("DSH_AGENTS_HOME", previous);
    if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
}

// Use the production file store and models without loading a WinUI desktop session.
namespace DeepSeekHarnessLauncher
{
    internal sealed class LauncherSettings
    {
        internal string DshRoot { get; set; }
        internal List<string> SkillRoots { get; } = new();
    }
    internal static class LauncherSettingsStore { internal static string DirectoryPath { get; set; } }
    internal static class DshPluginCliService { internal static string ResolveDshHome(string root) => root; }
}
namespace Windows.UI { public struct Color { public static Color FromArgb(byte a, byte r, byte g, byte b) => default; } }
namespace Microsoft.UI.Xaml { public enum Visibility { Visible, Collapsed } }
namespace Microsoft.UI.Xaml.Media
{
    public class ImageSource { }
    public class Brush { }
    public class SolidColorBrush : Brush { public SolidColorBrush(global::Windows.UI.Color color) { } }
}
namespace Microsoft.UI.Xaml.Media.Imaging
{
    public class BitmapImage : ImageSource { public BitmapImage(Uri uri) { } }
}
