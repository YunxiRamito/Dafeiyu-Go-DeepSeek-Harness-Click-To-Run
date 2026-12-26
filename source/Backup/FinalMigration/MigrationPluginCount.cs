using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using DshInstaller.Shared.Backup.Official;

namespace DeepSeekHarnessLauncher.Backup
{
    // A read-only count of third-party registrations, including disabled packages.
    // The profile and plugin files are never added to the migration payload.
    internal static class MigrationPluginCount
    {
        internal static int Read(string root, string home, CancellationToken token)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                string name = value.Trim();
                if (!name.StartsWith("@deepseek-ai/", StringComparison.OrdinalIgnoreCase))
                    names.Add(name);
            }

            void ReadPackage(string path, bool profile)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(path)) return;
                    Protocol.Plain(path);
                    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > 2 * 1024 * 1024) return;
                    using var manifest = JsonDocument.Parse(input);
                    var package = manifest.RootElement;
                    if (package.ValueKind != JsonValueKind.Object) return;
                    if (!profile)
                    {
                        if (package.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                            Add(name.GetString());
                        return;
                    }
                    if (package.TryGetProperty("dependencies", out var dependencies) && dependencies.ValueKind == JsonValueKind.Object)
                        foreach (var dependency in dependencies.EnumerateObject()) Add(dependency.Name);
                    if (package.TryGetProperty("dsh", out var dsh) && dsh.ValueKind == JsonValueKind.Object
                        && dsh.TryGetProperty("profile", out var data) && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("bundles", out var bundles) && bundles.ValueKind == JsonValueKind.Array)
                        foreach (var item in bundles.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String) Add(item.GetString());
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                {
                    // An unreadable optional plugin must not prevent the user from saving conversations.
                }
            }

            void ReadLocal(string directory, bool scoped = false)
            {
                try
                {
                    if (!Directory.Exists(directory)) return;
                    Protocol.Plain(directory);
                    foreach (string child in Directory.EnumerateDirectories(directory))
                    {
                        token.ThrowIfCancellationRequested();
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                        string name = Path.GetFileName(child);
                        if (name.StartsWith(".") || name == "node_modules") continue;
                        if (!scoped && name.StartsWith("@")) ReadLocal(child, true);
                        else ReadPackage(Path.Combine(child, "package.json"), false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }

            bool desktop = Migration.Desktop(root);
            string primary = Path.Combine(home, "profiles", desktop ? "desktop" : "web", "package.json");
            string fallback = Path.Combine(home, "profiles", desktop ? "web" : "desktop", "package.json");
            ReadPackage(File.Exists(primary) ? primary : fallback, true);
            ReadLocal(Path.Combine(home, "plugins"));
            if (!string.IsNullOrEmpty(root) && !desktop &&
                string.Equals(Path.Combine(root, ".dsh"), home, StringComparison.OrdinalIgnoreCase))
                ReadLocal(Path.Combine(root, "plugins"));
            return names.Count;
        }
    }
}
