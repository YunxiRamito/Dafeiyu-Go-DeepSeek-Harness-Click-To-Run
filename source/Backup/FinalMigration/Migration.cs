using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace DshInstaller.Shared.Backup.Official
{
    public static class Migration
    {
        private static readonly HashSet<string> Excluded = new HashSet<string>(new[] { "node_modules", ".git", ".cache", ".pnpm", "cache", "lock", "pnpm-lock.yaml",
            "aries", "aries-identity", "aries-groups", "connection-identity", "connection-cache", "push-tokens", "identity.json", "device-identity.json",
            "pairing.json", "node-pin.json", "private-key.json", "private_key.pem", ".credentials.yaml", ".env", ".npmrc", "credentials.json", "id_ed25519", "id_rsa", "aries-identity.dpapi" }, StringComparer.OrdinalIgnoreCase);
        internal sealed class SourceFile
        {
            public string Source, Target, Group;
            public DateTime LastWriteUtc;
            public long Length;
        }
        private sealed class Scan
        {
            public string Home, Root;
            public long Bytes;
            public int Visited;
            public List<SourceFile> Files = new List<SourceFile>();
            public HashSet<string> Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Warnings = new List<string>();
            public CancellationToken Token;
            public void Add(string source, string target, string group)
            {
                Token.ThrowIfCancellationRequested(); Protocol.Relative(target); ValidateTarget(target, group);
                if (!Targets.Add(target)) { Warnings.Add("已跳过同名数据：" + target); return; }
                Protocol.Plain(source);
                FileInfo info = new FileInfo(source);
                long size = info.Length;
                Bytes = checked(Bytes + size);
                if (Files.Count >= 2 * Protocol.MaxFiles) throw new InvalidDataException("数据文件过多，请分别备份。");
                Files.Add(new SourceFile { Source = source, Target = target, Group = group, LastWriteUtc = info.LastWriteTimeUtc, Length = size });
            }
        }
        public static bool Desktop(string root)
        { return !String.IsNullOrWhiteSpace(root) && File.Exists(System.IO.Path.Combine(root, "resources", "runtime", "cli", "bin", "dsh.cmd")); }
        public static string DataPath(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) throw new ArgumentException("请选择有效的本地目录。");
            string path = value.Trim().Replace('/', '\\');
            if (path.StartsWith("~\\", StringComparison.Ordinal))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(2));
            if (path.Length < 3 || !Char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0)
                throw new ArgumentException("目录需要使用本地磁盘的绝对路径。");
            string full = Protocol.Full(path);
            if (full.Length == 3 || File.Exists(full)) throw new ArgumentException("请选择文件夹，不能使用磁盘根目录或文件。");
            Protocol.Plain(full);
            return full;
        }

        public static string DefaultHome()
        {
            string home = Environment.GetEnvironmentVariable("DSH_HOME");
            return DataPath(String.IsNullOrWhiteSpace(home)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh") : home);
        }

        public static bool Overlap(string left, string right)
        {
            return Protocol.Contains(left, right) || Protocol.Contains(right, left);
        }

        internal static List<SourceFile> Inspect(string root, string home, CancellationToken token, out string[] warnings)
        {
            var scan = new Scan { Home = home, Root = root, Token = token };
            foreach (string name in new[] { "sessions", "storages", "attachments" })
                Tree(scan, Path.Combine(home, name), "home/" + name, "sessions", 0);
            Tree(scan, Path.Combine(home, "skills"), "home/skills", "skills", 0);
            if (!String.IsNullOrEmpty(root) && !Desktop(root) &&
                String.Equals(Path.Combine(root, ".dsh"), home, StringComparison.OrdinalIgnoreCase))
                Tree(scan, Path.Combine(root, "skills"), "home/skills", "skills", 0);
            warnings = scan.Warnings.Distinct().ToArray();
            return scan.Files;
        }

        internal static Outcome Export(string root, string home, IList<SourceFile> files, string outputExe,
            Action<string, double> progress, CancellationToken token)
        {
            var result = new Outcome(); string staging = null;
            try
            {
                token.ThrowIfCancellationRequested();
                string output = Protocol.Full(outputExe);
                Protocol.Plain(home); Protocol.Plain(output);
                if (!Directory.Exists(home)) throw new DirectoryNotFoundException("The selected DSH_HOME does not exist: " + home);
                if (System.IO.Path.GetExtension(output).ToLowerInvariant() != ".exe") throw new ArgumentException("Export output must be an EXE.");
                if (Protocol.Contains(root, output) || Protocol.Contains(home, output)) throw new InvalidDataException("请在安装目录和数据目录之外保存迁移包。");
                if (File.Exists(output) || Directory.Exists(output)) throw new IOException("Output already exists and will not be replaced.");
                if (files == null || files.Count == 0) throw new ArgumentException("请选择至少一项有数据的内容。");
                long bytes = files.Sum(item => item.Length);
                if (bytes > Protocol.MaxBytes || files.Count > Protocol.MaxFiles)
                    throw new InvalidDataException("所选数据超过迁移包限制（20 GiB 或 25 万个文件）。");
                string directory = System.IO.Path.GetDirectoryName(output);
                Directory.CreateDirectory(directory); Protocol.Plain(directory);
                staging = System.IO.Path.Combine(directory, ".official-dsh-export-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
                string zipPath = System.IO.Path.Combine(staging, "payload.zip"), partial = System.IO.Path.Combine(staging, "output.partial");
                PayloadManifest manifest = new PayloadManifest { SourceHome = home }; long done = 0;
                using (FileStream file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (ZipArchive zip = new ZipArchive(file, ZipArchiveMode.Create, false, Encoding.UTF8))
                {
                    foreach (SourceFile item in files)
                    {
                        token.ThrowIfCancellationRequested(); Protocol.Plain(item.Source);
                        ZipArchiveEntry entry = zip.CreateEntry("data/" + item.Target, CompressionLevel.Fastest); byte[] hash;
                        using (Stream source = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (Stream destination = entry.Open())
                        {
                            if (source.Length != item.Length || File.GetLastWriteTimeUtc(item.Source) != item.LastWriteUtc) throw new IOException("来源数据已变化，请停止服务后重新检查：" + item.Source);
                            hash = Protocol.CopyHash(source, destination, item.Length, token, delegate(long n) { done += n; if (progress != null) progress("正在打包 " + item.Target, 10 + done * 65d / Math.Max(1, bytes)); });
                            if (source.Position != item.Length) throw new IOException("Source changed during export.");
                        }
                        manifest.Files.Add(new PayloadFile { Path = entry.FullName, Target = item.Target, Group = item.Group, Hash = Protocol.Hex(hash), Length = item.Length });
                    }
                    using (Stream destination = zip.CreateEntry("manifest.json", CompressionLevel.Optimal).Open()) Protocol.ManifestWrite(destination, manifest);
                }
                using (Stream template = Template())
                using (FileStream destination = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { Protocol.CopyHash(template, destination, 16 * 1024 * 1024, token, null); using (FileStream zip = File.OpenRead(zipPath)) { byte[] hash = Protocol.CopyHash(zip, destination, Protocol.MaxBytes, token, null); Protocol.Footer(destination, zip.Length, hash); } destination.Flush(true); }
                if (progress != null) progress("正在校验迁移包", 80);
                Protocol.Validate(partial, token); token.ThrowIfCancellationRequested(); Protocol.Plain(output);
                File.Move(partial, output); result.Ok = true; result.OutputPath = output;
                result.Summary = "已生成并验证迁移包，共 " + files.Count + " 个文件。";
            }
            catch (OperationCanceledException) { result.Canceled = true; result.Error = "已取消导出，已有文件保持不变。"; }
            catch (Exception ex) { result.Error = ex.Message; }
            finally { if (staging != null) Cleanup(staging, result); }
            // UI callbacks cannot turn an already committed output into a reported failure.
            try { if (progress != null && result.Ok) progress(result.Summary, 100); } catch { }
            return result;
        }
        private static Stream Template()
        {
            Stream resource = typeof(Migration).Assembly.GetManifestResourceStream("DshInstaller.OfficialDshRestore.exe");
            if (resource == null) throw new FileNotFoundException("当前版本缺少迁移工具模板。");
            return resource;
        }
        private static void Tree(Scan scan, string path, string target, string group, int depth)
        {
            if (String.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            scan.Token.ThrowIfCancellationRequested(); if (depth > 64 || ++scan.Visited > 1000000) throw new InvalidDataException("Source traversal depth/count limit exceeded.");
            Protocol.Plain(path);
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
            {
                scan.Token.ThrowIfCancellationRequested(); if (++scan.Visited > 1000000) throw new InvalidDataException("Source entry count exceeded.");
                FileAttributes attributes = File.GetAttributes(child); string name = System.IO.Path.GetFileName(child);
                if (Excluded.Contains(name)) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0) { scan.Warnings.Add("已跳过链接：" + child); continue; }
                string mapped = target + "/" + name;
                if ((attributes & FileAttributes.Directory) != 0) Tree(scan, child, mapped, group, depth + 1);
                else
                {
                    scan.Add(child, mapped, group);
                }
            }
        }

        public static void ValidateTarget(string target, string group)
        {
            Protocol.Relative(target);
            bool allowed = group == "sessions" && new[] { "home/sessions/", "home/storages/", "home/attachments/" }
                .Any(prefix => target.StartsWith(prefix, StringComparison.Ordinal))
                || group == "skills" && target.StartsWith("home/skills/", StringComparison.Ordinal);
            if (!allowed || target.Split('/').Any(Excluded.Contains))
                throw new InvalidDataException("迁移包包含不允许的目标：" + target);
        }
        public static bool OfficialRunning(string officialRoot)
        {
            foreach (Process process in Process.GetProcesses())
                using (process)
                {
                    try
                    {
                        if (process.Id == Process.GetCurrentProcess().Id) continue;
                        if (!String.IsNullOrWhiteSpace(officialRoot) && Protocol.Contains(officialRoot, process.MainModule.FileName)) return true;
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        string image = ProcessImage(process.Id);
                        if (image != null && Protocol.Contains(officialRoot, image)) return true;
                    }
                    catch (InvalidOperationException) { }
                }
            return false;
        }
        public static List<string> DetectOfficialRoots()
        {
            var roots = new List<string>();
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (RegistryView view in new[] { RegistryView.Default, RegistryView.Registry64, RegistryView.Registry32 }.Distinct())
                {
                    try
                    {
                        using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                        using (RegistryKey uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                        {
                            if (uninstall == null) continue;
                            foreach (string name in uninstall.GetSubKeyNames())
                            using (RegistryKey item = uninstall.OpenSubKey(name))
                            {
                                string display = item == null ? null : item.GetValue("DisplayName") as string;
                                if (display == null || display.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                string root = item.GetValue("InstallLocation") as string;
                                if (String.IsNullOrWhiteSpace(root))
                                {
                                    string icon = item.GetValue("DisplayIcon") as string;
                                    if (!String.IsNullOrWhiteSpace(icon))
                                    {
                                        string value = icon.Trim();
                                        int quote = value.StartsWith("\"") ? value.IndexOf('"', 1) : -1;
                                        root = quote > 0 ? value.Substring(1, quote - 1) : value.EndsWith(",0") ? value.Substring(0, value.Length - 2) : value;
                                    }
                                    if (!String.IsNullOrWhiteSpace(root) && File.Exists(root)) root = Path.GetDirectoryName(root);
                                }
                                if (IsOfficialRoot(root) && !roots.Any(existing => String.Equals(existing, Protocol.Full(root), StringComparison.OrdinalIgnoreCase))) roots.Add(Protocol.Full(root));
                            }
                        }
                    }
                    catch (IOException) { } catch (UnauthorizedAccessException) { } catch (System.Security.SecurityException) { }
                }
            return roots;
        }
        public static string DetectOfficialRoot()
        {
            List<string> roots = DetectOfficialRoots(); return roots.Count == 1 ? roots[0] : null;
        }
        private static bool IsOfficialRoot(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) return false;
            try { Protocol.Plain(root); return File.Exists(Path.Combine(root, "DeepSeek Harness.exe")) && Desktop(root); }
            catch (IOException) { return false; } catch (InvalidDataException) { return false; } catch (ArgumentException) { return false; }
        }
        private static string ProcessImage(int pid)
        {
            IntPtr handle = OpenProcess(0x1000, false, pid); if (handle == IntPtr.Zero) return null;
            try { var text = new StringBuilder(32768); int length = text.Capacity; return QueryFullProcessImageName(handle, 0, text, ref length) ? text.ToString() : null; }
            finally { CloseHandle(handle); }
        }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder text, ref int length);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        public static Outcome Restore(string exe, string home, string officialRoot, IList<string> groups,
            bool confirmedClosed, Action<string, double> progress, CancellationToken token)
        {
            var result = new Outcome(); string staging = null; bool held = false;
            string mutexId;
            using (var sha = System.Security.Cryptography.SHA256.Create()) mutexId = Protocol.Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(Protocol.Full(home).ToUpperInvariant())));
            using (Mutex mutex = new Mutex(false, "Dafeiyu-OfficialRestore-" + mutexId))
            try
            {
                if (!confirmedClosed) throw new InvalidOperationException("Confirm that official DSH is closed before restoring.");
                officialRoot = DataPath(officialRoot);
                home = DataPath(home);
                if (!IsOfficialRoot(officialRoot)) throw new InvalidDataException("请选择包含官方 DeepSeek Harness.exe 和 dsh.cmd 的桌面端安装目录。");
                if (OfficialRunning(officialRoot)) throw new IOException("请从托盘完全退出官方 DeepSeek Harness 后再还原。");
                Protocol.Plain(exe);
                if (Overlap(officialRoot, home)) throw new InvalidDataException("数据目录与官方安装目录不能重叠。");
                if (Protocol.Contains(home, exe)) throw new InvalidDataException("请将迁移包放到目标数据目录之外。");
                try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("Another restore is running for this data home.");
                using (FileStream file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (Stream segment = Protocol.Segment(file, token))
                using (ZipArchive zip = new ZipArchive(segment, ZipArchiveMode.Read, false, Encoding.UTF8))
                {
                    if (progress != null) progress("正在校验迁移包中的文件", 0);
                    PayloadManifest manifest = Protocol.ValidateZip(zip, token);
                    if (String.IsNullOrWhiteSpace(manifest.SourceHome) || Overlap(manifest.SourceHome, home))
                        throw new InvalidDataException("新旧数据目录相同或互相包含，无需原地还原。");
                    var selected = new HashSet<string>(groups ?? new string[0], StringComparer.Ordinal);
                    var files = manifest.Files.Where(f => selected.Contains(f.Group)).ToList();
                    if (files.Count == 0) throw new ArgumentException("Select at least one nonempty data group.");
                    // Preflight every destination before creating staging or writing user data.
                    foreach (PayloadFile entry in files) Protocol.Within(home, entry.Target.Substring(5));
                    staging = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Protocol.Full(exe)), ".official-dsh-restore-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Protocol.Plain(staging); Directory.CreateDirectory(staging);
                    int index = 0;
                    foreach (PayloadFile entry in files)
                    {
                        token.ThrowIfCancellationRequested(); string staged = Protocol.Within(staging, entry.Target);
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(staged));
                        using (Stream source = zip.GetEntry(entry.Path).Open())
                        using (FileStream target = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            if (Protocol.Hex(Protocol.CopyHash(source, target, entry.Length, token, null)) != entry.Hash) throw new InvalidDataException("Entry changed after verification.");
                        if (progress != null) progress("正在准备 " + entry.Target, 30 + ++index * 40d / files.Count);
                    }
                    if (OfficialRunning(officialRoot)) throw new IOException("官方程序已启动，尚未写入任何数据。");
                    foreach (PayloadFile entry in files)
                    {
                        token.ThrowIfCancellationRequested();
                        string target = Protocol.Within(home, entry.Target.Substring(5)), staged = Protocol.Within(staging, entry.Target);
                        if (File.Exists(target) || Directory.Exists(target)) { result.Skipped++; continue; }
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)); Protocol.Plain(target);
                        AtomicNew(staged, target, token); result.Imported++;
                    }
                    // Keep the validated archive and the restore mutex open until we have
                    // checked the final on-disk data, including every pre-existing file.
                    int conflicts = 0;
                    for (int i = 0; i < files.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = files[i];
                        if (progress != null) progress("正在核对目标文件 " + (i + 1) + "/" + files.Count, 75 + i * 24d / files.Count);
                        string target = Protocol.Within(home, entry.Target.Substring(5));
                        bool identical = false;
                        if (File.Exists(target))
                        {
                            using (var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                                identical = stream.Length == entry.Length &&
                                    String.Equals(Protocol.Hex(Protocol.CopyHash(stream, null, entry.Length, token, null)),
                                        entry.Hash, StringComparison.OrdinalIgnoreCase);
                        }
                        if (!identical && ++conflicts <= 50)
                            result.Warnings.Add((File.Exists(target) ? "已保留目标中的不同版本：" : "目标文件缺失或被目录占用：") + entry.Target.Substring(5));
                    }
                    token.ThrowIfCancellationRequested();
                    if (OfficialRunning(officialRoot)) throw new IOException("官方桌面端在校验期间启动，请退出后重新核对。原数据已保留。");
                    token.ThrowIfCancellationRequested();
                    result.Ok = true;
                    result.Verified = conflicts == 0;
                    if (!result.Verified) result.Error = "有 " + conflicts + " 个目标文件缺失或内容不同，未覆盖已有数据。请保留旧版和迁移包，核对差异后再处理。";
                }
            }
            catch (OperationCanceledException) { result.Canceled = true; result.Error = "已取消，还原完成的文件会保留。"; }
            catch (Exception ex) { result.Error = ex.Message; }
            finally { if (staging != null) Cleanup(staging, result); if (held) mutex.ReleaseMutex(); }
            result.Summary = "已导入 " + result.Imported + " 个文件，已保留 " + result.Skipped + " 个同名文件。"
                + (result.Verified ? "所选文件已逐一校验，内容一致。" : result.Error);
            return result;
        }
        private static void AtomicNew(string staged, string target, CancellationToken token)
        {
            string partial = target + ".partial-" + Guid.NewGuid().ToString("N");
            try
            {
                Protocol.Plain(target);
                using (FileStream input = File.OpenRead(staged))
                using (FileStream output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { Protocol.CopyHash(input, output, Protocol.MaxBytes, token, null); output.Flush(true); }
                token.ThrowIfCancellationRequested(); Protocol.Plain(target); File.Move(partial, target);
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
        private static void Cleanup(string staging, Outcome result)
        { try { Protocol.Plain(staging); if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception ex) { result.Warnings.Add("Staging cleanup failed: " + ex.Message); } }
    }
}
