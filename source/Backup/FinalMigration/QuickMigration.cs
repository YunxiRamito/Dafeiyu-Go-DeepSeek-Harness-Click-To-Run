using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DshInstaller.Shared.Backup.Official;

namespace DeepSeekHarnessLauncher.Backup
{
    internal static class QuickMigration
    {
        internal static FinalMigrationResult Run(FinalMigrationPlan plan, bool sessions, bool skills,
            string officialRoot, string targetHome, string backupDirectory,
            Action<string, double> progress, CancellationToken token)
        {
            string archive = null;
            try
            {
                token.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(plan);
                string official = Migration.DataPath(officialRoot);
                string target = Migration.DataPath(targetHome);
                string output = Migration.DataPath(backupDirectory);
                string source = Migration.DataPath(plan.SourceHome);
                string desktopExe = Path.Combine(official, "DeepSeek Harness.exe");
                string shim = Path.Combine(official, "resources", "runtime", "cli", "bin", "dsh.cmd");
                Protocol.Plain(desktopExe);
                Protocol.Plain(shim);
                if (!File.Exists(desktopExe) || !File.Exists(shim))
                    throw new InvalidDataException("请选择官方 DeepSeek Harness 的安装目录，需同时包含桌面程序和 resources\\runtime\\cli\\bin\\dsh.cmd。");
                if (Migration.OfficialRunning(official))
                    throw new IOException("请先从托盘完全退出官方 DeepSeek Harness，再重新迁移。");
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException("找不到旧数据目录，请检查来源。");
                bool same = FinalMigrationService.SameHome(source, target);
                if (Migration.Overlap(official, target) || Migration.Overlap(official, source))
                    throw new InvalidDataException("官方安装目录不能与新旧数据目录重叠。");
                if (!same && (Migration.Overlap(source, target) ||
                    (!string.IsNullOrWhiteSpace(plan.DshRoot) && Migration.Overlap(plan.DshRoot, target))))
                    throw new InvalidDataException("目标数据目录不能与旧数据或旧安装目录重叠。");
                if (new[] { source, target, official, plan.DshRoot }.Any(root => Protocol.Contains(root, output)))
                    throw new InvalidDataException("请将备份保存在新旧安装目录和数据目录之外。");

                long bytes = (sessions ? plan.SessionBytes : 0) + (skills ? plan.SkillBytes : 0);
                int files = (sessions ? plan.SessionFiles : 0) + (skills ? plan.SkillFiles : 0);
                if (files == 0) throw new InvalidDataException("请至少选择一项有数据的内容。");
                if (bytes > Protocol.MaxBytes || files > Protocol.MaxFiles)
                    throw new InvalidDataException("所选数据超过迁移包限制（20 GiB 或 25 万个文件）。");
                CheckSpace(output, target, bytes, files, same);

                token.ThrowIfCancellationRequested();
                double split = same ? 100 : 50;
                var backup = FinalMigrationService.Export(plan, sessions, skills, output,
                    (text, value) => progress?.Invoke(text, value * split / 100), token);
                if (!backup.Ok) return backup;
                archive = backup.ArchivePath;
                if (same)
                    return new FinalMigrationResult
                    {
                        Ok = true, BackupOnly = true, ArchivePath = archive, Warnings = backup.Warnings,
                        Summary = "两边使用同一数据目录，已完成备份，无需重复还原。请保留原数据目录，并在官方版核对。"
                    };

                var restored = FinalMigrationService.Restore(plan, archive, target, official,
                    (text, value) => progress?.Invoke(text, 50 + value / 2), token);
                bool verified = restored.Verified && backup.Warnings.Length == 0 && plan.Warnings.Length == 0
                    && !token.IsCancellationRequested;
                if (verified)
                {
                    // A conversation can be created after the welcome dialog has counted the files.
                    var current = Migration.Inspect(plan.DshRoot, source, token, out var warnings);
                    bool Selected(Migration.SourceFile item) => item.Group == "sessions" ? sessions : skills;
                    var expected = plan.Files.Where(Selected).ToDictionary(f => f.Target, StringComparer.OrdinalIgnoreCase);
                    if (warnings.Length > 0 || current.Where(Selected).Any(f =>
                        !expected.Remove(f.Target, out var old) || old.Source != f.Source
                            || old.Length != f.Length || old.LastWriteUtc != f.LastWriteUtc) || expected.Count != 0)
                        throw new IOException("清点后旧数据又有变化。请关闭正在使用它的应用，重新打开迁移助手再试一次。");
                    token.ThrowIfCancellationRequested();
                }
                return new FinalMigrationResult
                {
                    Verified = verified, Ok = restored.Ok, Canceled = restored.Canceled, ArchivePath = archive,
                    Imported = restored.Imported, Skipped = restored.Skipped, Summary = restored.Summary,
                    Warnings = backup.Warnings.Concat(restored.Warnings).ToArray(),
                    Error = verified ? "" : WithBackup(string.IsNullOrEmpty(restored.Error)
                        ? "请保留旧版和备份，核对迁移结果。" : restored.Error, archive)
                };
            }
            catch (Exception ex)
            {
                return new FinalMigrationResult
                {
                    Canceled = ex is OperationCanceledException, ArchivePath = archive,
                    Error = WithBackup(ex is OperationCanceledException ? "迁移已取消。" : ex.Message, archive)
                };
            }
        }

        private static string WithBackup(string message, string archive) =>
            archive == null ? message : message + "\n已保留迁移包：" + archive;

        // Export holds the ZIP and SFX concurrently. Restore stages the extracted files
        // beside the SFX before copying them onto the target volume without replacement.
        private static void CheckSpace(string output, string target, long bytes, int files, bool same)
        {
            var needed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            string backupDrive = Path.GetPathRoot(output);
            string targetDrive = Path.GetPathRoot(target);
            long unpacked = bytes + files * 8192L;
            long packed = bytes + bytes / 50 + files * 4096L + 16L * 1024 * 1024;
            needed[backupDrive] = 2 * packed;
            if (!same)
            {
                long restoreOnBackup = packed + unpacked;
                if (StringComparer.OrdinalIgnoreCase.Equals(backupDrive, targetDrive))
                    restoreOnBackup += unpacked;
                else
                    needed[targetDrive] = unpacked;
                needed[backupDrive] = Math.Max(needed[backupDrive], restoreOnBackup);
            }
            foreach (var pair in needed)
            {
                long available = new DriveInfo(pair.Key).AvailableFreeSpace;
                if (available < pair.Value)
                    throw new IOException($"{pair.Key} 空间不足。迁移预计至少需要 {Math.Ceiling(pair.Value / 1048576d):N0} MB，当前可用 {available / 1048576L:N0} MB。");
            }
        }
    }
}
