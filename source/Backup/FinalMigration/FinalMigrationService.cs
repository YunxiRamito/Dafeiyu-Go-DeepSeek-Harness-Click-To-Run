using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DshInstaller.Shared.Backup.Official;

namespace DeepSeekHarnessLauncher.Backup
{
    internal sealed class FinalMigrationPlan
    {
        internal string SourceHome { get; init; }
        internal string DshRoot { get; init; }
        internal int SessionCount { get; init; }
        internal int SessionFiles { get; init; }
        internal long SessionBytes { get; init; }
        internal int SkillCount { get; init; }
        internal int PluginCount { get; init; }
        internal int SkillFiles { get; init; }
        internal long SkillBytes { get; init; }
        internal string[] Warnings { get; init; } = Array.Empty<string>();
        internal IReadOnlyList<Migration.SourceFile> Files { get; init; }
    }

    internal sealed class FinalMigrationResult
    {
        internal bool BackupOnly { get; init; }
        internal bool Verified { get; init; }
        internal bool Ok { get; init; }
        internal bool Canceled { get; init; }
        internal string ArchivePath { get; init; }
        internal string Error { get; init; }
        internal string Summary { get; init; }
        internal int Imported { get; init; }
        internal int Skipped { get; init; }
        internal string[] Warnings { get; init; } = Array.Empty<string>();
    }

    // Reuses the setup 1.8.7 SFX format with a smaller payload whitelist. Neither the
    // launcher nor the independent reader imports credentials, settings or plugins.
    internal static class FinalMigrationService
    {
        internal static string[] DetectOfficialRoots() => Migration.DetectOfficialRoots().ToArray();
        internal static string DefaultTargetHome() => Migration.DefaultHome();

        internal static bool SameHome(string sourceHome, string targetHome) =>
            !string.IsNullOrWhiteSpace(sourceHome) && !string.IsNullOrWhiteSpace(targetHome)
            && StringComparer.OrdinalIgnoreCase.Equals(Migration.DataPath(sourceHome), Migration.DataPath(targetHome));

        internal static FinalMigrationPlan Preview(string dshRoot, string sourceHome, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string root = string.IsNullOrWhiteSpace(dshRoot) ? null : Migration.DataPath(dshRoot);
            string home = Migration.DataPath(sourceHome);
            if (!Directory.Exists(home)) throw new DirectoryNotFoundException("找不到原数据目录，请核对路径：" + home);
            var files = Migration.Inspect(root, home, token, out string[] warnings);
            var sessions = files.Where(f => f.Group == "sessions").ToList();
            var skills = files.Where(f => f.Group == "skills").ToList();
            // Both the old JSONL and the current compressed session layouts use
            // per-conversation directories. Single files at the root are also accepted.
            int sessionCount = sessions.Where(f => f.Target.StartsWith("home/sessions/", StringComparison.Ordinal)
                    && (f.Target.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                        || f.Target.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase)
                        || f.Target.EndsWith("/events.zstd", StringComparison.OrdinalIgnoreCase)))
                .Select(f => f.Target.LastIndexOf('/') == "home/sessions".Length
                    ? f.Target.Replace(".zstd", "", StringComparison.OrdinalIgnoreCase)
                    : f.Target.Substring(0, f.Target.LastIndexOf('/')))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            int pluginCount = MigrationPluginCount.Read(root, home, token);
            return new FinalMigrationPlan
            {
                SourceHome = home, DshRoot = root, Files = files.AsReadOnly(), Warnings = warnings,
                SessionFiles = sessions.Count, SessionCount = sessionCount, SessionBytes = sessions.Sum(f => f.Length),
                SkillFiles = skills.Count, SkillBytes = skills.Sum(f => f.Length),
                SkillCount = skills.Count(f => IsSkill(f.Target)),
                PluginCount = pluginCount
            };
        }

        internal static FinalMigrationResult Export(FinalMigrationPlan plan, bool sessions, bool skills,
            string outputDirectory, Action<string, double> progress, CancellationToken token)
        {
            try
            {
                ArgumentNullException.ThrowIfNull(plan);
                token.ThrowIfCancellationRequested();
                string directory = Migration.DataPath(outputDirectory);
                string path = Path.Combine(directory, "Dafeiyu-Go-Official-DSH-Migration-" +
                    DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                var selected = plan.Files.Where(f => (sessions && f.Group == "sessions") || (skills && f.Group == "skills")).ToList();
                if (selected.Count == 0) throw new InvalidDataException("请至少选择一项有数据的内容。");
                if (Migration.Desktop(plan.DshRoot) && Migration.OfficialRunning(plan.DshRoot))
                    throw new IOException("请从托盘退出官方桌面端后再备份。");
                var result = Migration.Export(plan.DshRoot, plan.SourceHome, selected, path, Throttle(progress), token);
                return Finish(result, result.OutputPath);
            }
            catch (Exception ex) { return Failure(ex); }
        }

        internal static FinalMigrationResult Restore(FinalMigrationPlan plan, string archivePath, string targetHome,
            string officialRoot, Action<string, double> progress, CancellationToken token)
        {
            try
            {
                ArgumentNullException.ThrowIfNull(plan);
                token.ThrowIfCancellationRequested();
                string target = Migration.DataPath(targetHome);
                if (Migration.Overlap(plan.SourceHome, target))
                    throw new InvalidDataException("新旧数据目录相同或互相包含，请勿原地还原。");
                if (!string.IsNullOrEmpty(plan.DshRoot) && Migration.Overlap(plan.DshRoot, target))
                    throw new InvalidDataException("目标数据目录必须与旧安装目录分开。");
                var result = Migration.Restore(archivePath, target, Migration.DataPath(officialRoot),
                    new[] { "sessions", "skills" }, true, Throttle(progress), token);
                if (result.Ok) { try { progress?.Invoke(result.Summary, 100); } catch { } }
                if (result.Verified && (plan.Warnings.Length != 0 || result.Warnings.Count != 0 || token.IsCancellationRequested))
                {
                    result.Verified = false;
                    result.Error = "部分来源文件被跳过、迁移有警告或操作已取消。请先保留旧版和备份。";
                    result.Summary += result.Error;
                }
                return Finish(result, archivePath);
            }
            catch (Exception ex) { return Failure(ex, archivePath); }
        }

        private static bool IsSkill(string target)
        {
            string path = target["home/skills/".Length..];
            if (path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) path = path[..^9];
            return path.Contains('/') ? path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)
                : path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && !path.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
        }

        private static FinalMigrationResult Finish(Outcome result, string path) => new FinalMigrationResult
        {
            Ok = result.Ok, Verified = result.Ok && result.Verified && !result.Canceled,
            Canceled = result.Canceled, ArchivePath = path, Summary = result.Summary ?? "",
            Imported = result.Imported, Skipped = result.Skipped, Warnings = result.Warnings.ToArray(), Error = result.Error ?? ""
        };

        private static FinalMigrationResult Failure(Exception ex, string path = null) => new FinalMigrationResult
        {
            Canceled = ex is OperationCanceledException, Error = ex is OperationCanceledException ? "已取消操作。" : ex.Message,
            ArchivePath = path, Summary = ""
        };

        private static Action<string, double> Throttle(Action<string, double> handler)
        {
            if (handler == null) return null;
            var watch = Stopwatch.StartNew();
            long last = -100;
            return (detail, percent) =>
            {
                long elapsed = watch.ElapsedMilliseconds;
                if (percent < 100 && elapsed - last < 100) return;
                last = elapsed;
                handler(detail, Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100));
            };
        }
    }
}
