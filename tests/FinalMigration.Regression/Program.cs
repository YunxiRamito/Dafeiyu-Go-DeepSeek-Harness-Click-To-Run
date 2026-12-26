using System.Diagnostics;
using DeepSeekHarnessLauncher.Backup;
using DshInstaller.Shared.Backup.Official;
using static DeepSeekHarnessLauncher.Backup.FinalMigrationService;

if (args.SequenceEqual(new[] { "--fixture-process" }))
{
    Console.WriteLine("ready");
    Console.ReadLine();
    return;
}

string fixture = Path.Combine(AppContext.BaseDirectory, "final-migration-" + Guid.NewGuid().ToString("N"));
string old = Path.Combine(fixture, "portable"), source = Path.Combine(old, ".dsh"), target = Path.Combine(fixture, "desktop-home");
string official = Path.Combine(fixture, "desktop-app"), output = Path.Combine(fixture, "backup");
int checks = 0;
var token = CancellationToken.None;
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine("PASS " + message);
    checks++;
}
void Put(string root, string path, string value)
{
    string file = Path.Combine(root, path);
    Directory.CreateDirectory(Path.GetDirectoryName(file));
    File.WriteAllText(file, value);
}
try
{
    Environment.SetEnvironmentVariable("DSH_HOME", target);
    Put(source, "sessions/a/s1/log.jsonl", "original");
    Put(source, "sessions/a/s2/events.zstd", "bytes");
    Put(source, "attachments/image.bin", "image");
    Put(source, "storages/db/id.json", "{}");
    Put(source, "profiles/web/package.json", """{"dependencies":{"@deepseek-ai/dsh-base":"1","example":"1","@user/addon":"1"},"dsh":{"profile":{"bundles":["EXAMPLE","third","@deepseek-ai/dsh-web-app"]}}}""");
    Put(source, "profiles/desktop/package.json", """{"dependencies":{"desktop-only":"1"}}""");
    Put(source, "plugins/custom/package.json", """{"name":"example"}""");
    Put(old, "plugins/@user/local/package.json", """{"name":"@user/local"}""");
    Put(source, "plugins/custom/index.js", "custom");
    Put(source, ".credentials.yaml", "fixture-credential");
    Put(source, "skills/personal/SKILL.md", "skill");
    Put(source, "skills/personal/.env", "exclude");
    Put(old, "skills/legacy/SKILL.md", "legacy");
    Put(official, "resources/runtime/cli/bin/dsh.cmd", "fixture");
    Put(official, "DeepSeek Harness.exe", "fixture");
    Put(target, "sessions/a/s1/log.jsonl", "newer");
    Put(target, "profiles/desktop/package.json", "existing desktop");
    Check(DefaultTargetHome() == target, "environment overrides default home");
    Check(SameHome(source, source.ToUpperInvariant() + "\\"), "same home normalized");
    var plan = Preview(old, source, token);
    Check(plan.PluginCount == 4, "web profile plus local plugin registrations, deduplicated without official bundles");
    var statsHome = Path.Combine(fixture, "stats");
    Put(statsHome, "sessions/ab/a/session.jsonl.zstd", "one");
    Put(statsHome, "sessions/ab/a/session.v2.jsonl", "newest");
    Put(statsHome, "sessions/ab/a/temp/metadata.json", "metadata");
    Put(statsHome, "sessions/ab/b/session.v1.jsonl.zstd", "two");
    Put(statsHome, "sessions/old.jsonl", "three");
    Put(statsHome, "skills/one/SKILL.md", "skill");
    Put(statsHome, "skills/one/readme.md", "extra");
    Put(statsHome, "skills/two/skill.md", "skill");
    var stats = Preview(null, statsHome, token);
    Check(stats.SessionCount == 3 && stats.SkillCount == 2, "versioned compressed and legacy sessions, folder metadata, skill manifests");
    Put(statsHome, "skills/older.md", "legacy");
    Put(statsHome, "skills/disabled.md.disabled", "disabled");
    Put(statsHome, "skills/three/SKILL.md.disabled", "disabled");
    Check(Preview(null, statsHome, token).SkillCount == 5, "flat skills and disabled skills");
    string quickTarget = Path.Combine(fixture, "quick-target");
    string quickBackup = Path.Combine(fixture, "quick-backup");
    FinalMigrationResult Quick(string home, string folder, string app, Action<string,double> progress = null,
        CancellationToken ct = default) => QuickMigration.Run(plan, true, false, app, home, folder, progress, ct);
    Check(!Quick(quickTarget, quickBackup, old).Ok && !Directory.Exists(quickBackup), "quick rejects non-official folder before export");
    foreach (string path in new[] { old, source, official, quickTarget })
        Check(!Quick(quickTarget, Path.Combine(path, "bad-backup"), official).Ok && !Directory.Exists(Path.Combine(path, "bad-backup")), "quick rejects backup inside " + Path.GetFileName(path));
    Check(!Quick(Path.Combine(source, "bad-target"), quickBackup, official).Ok && !Directory.Exists(quickBackup), "quick rejects target overlap before export");
    var shared = Quick(source, quickBackup, official);
    Check(shared.Ok && shared.BackupOnly && File.Exists(shared.ArchivePath) && shared.Imported == 0, "quick same home backup only");
    Check(!shared.Verified, "same home never qualifies for removal");
    var percentages = new List<double>();
    var quick = Quick(quickTarget, quickBackup, official, (_, value) => percentages.Add(value));
    Check(quick.Ok && !quick.BackupOnly && quick.Imported == 4 && File.Exists(quick.ArchivePath)
        && File.ReadAllText(Path.Combine(quickTarget, "attachments/image.bin")) == "image"
        && !Directory.Exists(Path.Combine(quickTarget, "skills")), "quick round trip of sessions and attachments");
    Check(percentages.SequenceEqual(percentages.Order()) && percentages.Last() == 100, "quick progress monotonic");
    Check(quick.Verified, "successful round trip verified");
    var identical = Quick(quickTarget, quickBackup, official);
    Check(identical.Verified && identical.Skipped == 4 && identical.Imported == 0, "identical existing targets verified");
    Put(source, "sessions/late.jsonl", "new");
    var changed = Quick(quickTarget, quickBackup, official);
    Check(!changed.Verified && File.Exists(changed.ArchivePath) && changed.Error.Contains("变化"),
        "new conversation since preview blocks removal and preserves backup");
    File.Delete(Path.Combine(source, "sessions/late.jsonl"));
    Put(quickTarget, "attachments/image.bin", "other");
    var conflict = Quick(quickTarget, quickBackup, official);
    Check(!conflict.Verified && conflict.Error.Contains("不同") && File.ReadAllText(Path.Combine(quickTarget, "attachments/image.bin")) == "other", "same-length content conflict preserved and ineligible");
    Check(File.ReadAllText(Path.Combine(source, "attachments/image.bin")) == "image", "source unchanged on conflict");
    using (var stop = new CancellationTokenSource())
    {
        var stopped = Quick(quickTarget + "-canceled", quickBackup, official, (_, p) => { if (p >= 50) stop.Cancel(); }, stop.Token);
        Check(!stopped.Verified && !stopped.Ok && stopped.Canceled && File.Exists(stopped.ArchivePath) && stopped.Error.Contains(stopped.ArchivePath)
            && !Directory.Exists(quickTarget + "-canceled"), "quick cancellation after export retains verified archive");
    }
    string failedHome = quickTarget + "-failed";
    Put(failedHome, "sessions", "blocked by a file");
    var failed = Quick(failedHome, quickBackup, official);
    Check(!failed.Ok && File.Exists(failed.ArchivePath) && failed.Error.Contains(failed.ArchivePath), "quick preserves backup on restore failure");
    Check(plan.SessionCount == 2 && plan.SessionFiles == 4 && plan.SessionBytes == 20, "sessions, storages and attachments");
    Check(plan.SkillCount == 2 && plan.SkillFiles == 2 && plan.SkillBytes == 11, "home and legacy skills");
    Check(!Export(plan, false, false, output, null, token).Ok, "empty selection refused");
    Check(!Export(plan, true, false, old, null, token).Ok, "backup inside source install refused");
    Check(Export(plan, true, false, output, null, new CancellationToken(true)).Canceled, "export cancellation");
    var report = new List<double>();
    var data = Export(plan, true, false, output, (_, p) => report.Add(p), token);
    Check(data.Ok && File.Exists(data.ArchivePath), "export completed " + data.Error);
    Check(!data.Verified, "export alone never qualifies for removal");
    string missing = target + "-missing";
    var missingResult = Migration.Restore(data.ArchivePath, missing, official, new[] { "sessions" }, true,
        (_, p) => { if (p >= 75 && p < 76) File.Delete(Path.Combine(missing, "attachments/image.bin")); }, token);
    Check(!missingResult.Verified && missingResult.Error.Contains("缺失"), "missing file after commit fails verification");
    using (var cancelVerify = new CancellationTokenSource())
    {
        var canceledResult = Migration.Restore(data.ArchivePath, target + "-cancelcheck", official, new[] { "sessions" }, true,
            (_, p) => { if (p >= 75) cancelVerify.Cancel(); }, cancelVerify.Token);
        Check(canceledResult.Canceled && !canceledResult.Verified, "cancellation during target verification prevents removal");
    }
    Check(report.All(double.IsFinite) && report.Last() == 100, "finite progress, complete at 100");
    Check(Protocol.Validate(data.ArchivePath, token).Files.All(f => f.Group == "sessions"), "sessions only");
    using (var child = Process.Start(new ProcessStartInfo(data.ArchivePath, "--verify") { UseShellExecute = false, CreateNoWindow = true }))
        Check(child.WaitForExit(30000) && child.ExitCode == 0, "real self-extracting reader verifies itself");
    FinalMigrationResult Apply(string path, string home, CancellationToken ct = default) => Restore(plan, path, home, official, null, ct);
    Check(!Apply(data.ArchivePath, source).Ok, "same home refused");
    Check(!Apply(data.ArchivePath, source + "\\nested").Ok && !Apply(data.ArchivePath, old).Ok, "overlap refused both ways");
    Check(!Apply(data.ArchivePath, official + "\\data").Ok, "official install overlap refused");
    Check(Apply(data.ArchivePath, target, new CancellationToken(true)).Canceled, "restore cancellation");
    foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "FinalMigration.Regression.*"))
        File.Copy(file, Path.Combine(official, Path.GetFileName(file)));
    using (var running = Process.Start(new ProcessStartInfo(Path.Combine(official, "FinalMigration.Regression.exe"), "--fixture-process")
           { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true }))
    {
        try
        {
            Check(running.StandardOutput.ReadLine() == "ready", "fixture desktop is running");
            var blocked = Apply(data.ArchivePath, target + "-blocked");
            Check(!blocked.Ok && blocked.Error.Contains("退出") && !Directory.Exists(target + "-blocked"), "running desktop prevents restore");
            var runningQuick = Quick(quickTarget, quickBackup + "-blocked", official);
            Check(!runningQuick.Ok && runningQuick.Error.Contains("退出") && !Directory.Exists(quickBackup + "-blocked"), "quick refuses running desktop before export");
        }
        finally
        {
            running.StandardInput.Close();
            if (!running.WaitForExit(5000)) throw new Exception("fixture process failed to exit");
        }
    }
    var result = Apply(data.ArchivePath, target);
    Check(result.Ok && result.Imported == 3 && result.Skipped == 1, "restore, skip existing " + result.Error);
    Check(!result.Verified && result.Warnings.Any(w => w.Contains("不同版本")), "a conflicting session is not verified");
    Check(File.ReadAllText(Path.Combine(target, "sessions/a/s1/log.jsonl")) == "newer", "existing session unchanged");
    Check(File.ReadAllText(Path.Combine(target, "attachments/image.bin")) == "image", "attachment copied");
    Check(!Directory.Exists(Path.Combine(target, "skills")), "skills opt-in");
    Check(!File.Exists(Path.Combine(target, ".credentials.yaml")) && !Directory.Exists(Path.Combine(target, "plugins"))
        && File.ReadAllText(Path.Combine(target, "profiles/desktop/package.json")) == "existing desktop", "no credentials or plugins");
    var retry = Apply(data.ArchivePath, target);
    Check(retry.Ok && retry.Imported == 0 && retry.Skipped == 4, "repeated restore preserves everything");
    var all = Export(plan, true, true, output, null, token);
    Check(all.Ok && Apply(all.ArchivePath, target).Imported == 2, "skills explicitly included");
    Check(!File.Exists(Path.Combine(target, "skills/personal/.env")), "nested .env excluded");
    using (var fs = File.OpenWrite(all.ArchivePath)) { fs.Seek(-65, SeekOrigin.End); fs.WriteByte(12); }
    Check(!Apply(all.ArchivePath, target + "-tampered").Ok && !Directory.Exists(target + "-tampered"), "damaged package cannot write");
    Put(source, "sessions/a/s2/events.zstd", "modified");
    Check(!Export(plan, true, false, output, null, token).Ok, "changed source rejected");
    Check(!Directory.EnumerateDirectories(output, ".official-dsh-*").Any(), "no staging left");
    Console.WriteLine("PASS " + checks + " final migration checks.");
}
finally
{
    if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
}
