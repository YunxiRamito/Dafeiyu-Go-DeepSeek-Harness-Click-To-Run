using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.Storage.Streams;
using WinFormsApplication = System.Windows.Forms.Application;
using WinFormsDialogResult = System.Windows.Forms.DialogResult;
using WinFormsMessageBox = System.Windows.Forms.MessageBox;
using WinFormsMessageBoxButtons = System.Windows.Forms.MessageBoxButtons;
using WinFormsMessageBoxIcon = System.Windows.Forms.MessageBoxIcon;
using WinUIApplication = Microsoft.UI.Xaml.Application;
using WinUIWindow = Microsoft.UI.Xaml.Window;

namespace DeepSeekHarnessLauncher
{
    internal static class Constants
    {
        public const string Title = "Dafeiyu-Go";
        public const string EnglishTitle = "Dafeiyu-Go";
        public const string Version = "1.8.9";
        public const string Repository = "YunxiRamito/Dafeiyu-Go-DeepSeek-Harness-Click-To-Run";
        public const string LegacyRepository = "YunxiRamito/DSH-Launcher";
        public const string UserAgent = "Dafeiyu-Go/" + Version;
        public const int TrayIconId = 1;
    }

    internal static class Program
    {
        private const string MutexName = @"Local\DeepSeekHarness.Launcher";
        private const string OpenPageEventName = @"Local\DeepSeekHarness.OpenPage";
        private const string MigrationEventName = @"Local\DeepSeekHarness.OpenMigration";
        private static bool _migrationOnly;
        private static bool _migrationStarting;
        private static SettingsWindow _standaloneMigration;
        private static EventWaitHandle _migrationEvent;
        private static RegisteredWaitHandle _migrationWait;
        private const string ElevatedArgument = "--elevated";

        // 自启参数：带上这些参数启动时只驻留托盘，不自动弹浏览器
        private static readonly string[] NoBrowserArguments = new string[]
        {
            "--no-browser",
            "-no-browser",
            "--silent",
            "-silent",
            "--tray",
            "-tray",
            "--startup",
            "-startup"
        };

        private static readonly string[] ExplicitNoBrowserArguments =
            new string[]
        {
            "--no-browser",
            "-no-browser",
            "--silent",
            "-silent",
            "--tray",
            "-tray"
        };

        private static LauncherContext _currentContext;
        private static App _application;
        private static EventWaitHandle _pendingOpenPageEvent;
        private static bool _noBrowser;
        private static bool _settingsPreview;
        private static string _settingsPreviewPage = "General";
        private static SettingsWindow _settingsPreviewWindow;
        private static DshWindow _applicationPreviewWindow;
        private static WinUICompositionTrayMenu _trayPreviewMenu;
        private static bool _credentialRecovery;
        private static Backup.PcOfficialBootstrapSingleInstance _officialStartupLock;
        private static Backup.PcOfficialHostBootstrap _officialBootstrap;
        private static PcOfficialRecoveryWindow _officialRecoveryWindow;
        private static string _officialBootstrapFailure;

        /// <summary>预览模式下的信息窗口（--settings-preview=UpdateWindow，用更新进度的样子预览）。</summary>
        private static InfoWindowClient _infoPreviewWindow;
        private static LauncherSettings _launcherSettings;
        private static bool _startupLaunch;

        /// <summary>环境自检的结果,给 LauncherContext 复用。</summary>
        private static string _resolvedRoot;
        private static string _resolvedNode;

        internal static string ResolvedRoot
        {
            get { return _resolvedRoot; }
        }

        internal static string ResolvedNode
        {
            get { return _resolvedNode; }
        }

        /// <summary>当前进程 ID。自更新的替换脚本要靠它等我们退出。</summary>
        internal static int PreviousProcessId
        {
            get
            {
                try
                {
                    using (Process current = Process.GetCurrentProcess())
                    {
                        return current.Id;
                    }
                }
                catch
                {
                    return 0;
                }
            }
        }

        internal static bool NoBrowser
        {
            get { return _noBrowser || _startupWindowDismissed; }
        }

        private static bool _restoreApplicationWindow;
        private static bool _startupWindowDismissed;
        private static bool _startupBootFailed;
        private static DshWindow _startupApplicationWindow;

        internal static bool RestoreApplicationWindow => _restoreApplicationWindow;

        internal static void RestartAfterPluginUpdate()
        {
            LauncherContext context = _currentContext;
            if (context != null)
            {
                context.RestartAfterPluginUpdate();
            }
        }

        internal static LauncherSettings Settings
        {
            get { return _launcherSettings; }
        }

        internal static string SettingsPreviewPage
        {
            get { return _settingsPreviewPage; }
        }

        [STAThread]
        private static void Main()
        {
            _settingsPreview = HasAnyCommandLineArgument(
                new string[] { "--settings-preview" });
            for (int index = 1;
                index < Environment.GetCommandLineArgs().Length;
                index++)
            {
                string value = Environment.GetCommandLineArgs()[index];
                if (value.StartsWith(
                    "--settings-preview=",
                    StringComparison.OrdinalIgnoreCase))
                {
                    _settingsPreview = true;
                    _settingsPreviewPage = value.Substring(
                        "--settings-preview=".Length);
                }
            }
            _startupLaunch = HasAnyCommandLineArgument(
                new string[] { "--startup" });
            _migrationOnly = !_settingsPreview && HasCommandLineArgument("--migration");
            _restoreApplicationWindow = HasAnyCommandLineArgument(new[] { "--restore-application-window" });
            _credentialRecovery = HasAnyCommandLineArgument(
                new string[] { "--credential-recovery" });

            WinFormsApplication.EnableVisualStyles();
            WinFormsApplication.SetCompatibleTextRenderingDefault(false);

            if (!_settingsPreview && !_credentialRecovery && !IsAdministrator())
            {
                RelaunchElevated();
                return;
            }

            string launcherDirectory =
                AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string mutexName = _settingsPreview
                ? MutexName + ".Preview." + Environment.ProcessId
                : MutexName;
            string openPageEventName = _settingsPreview
                ? OpenPageEventName + ".Preview." + Environment.ProcessId
                : OpenPageEventName;

            bool createdNew;
            using (Mutex mutex = new Mutex(true, mutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!_settingsPreview)
                    {
                        if (_migrationOnly) SignalMigration();
                        else SignalExistingInstance();
                    }

                    return;
                }

                // Check before LoadOrCreate can migrate or save legacy settings.
                if (!_settingsPreview && Backup.PcOfficialStartupAdmission.ShouldRequireRecovery(
                    LauncherSettingsStore.FilePath, launcherDirectory))
                    _credentialRecovery = true;
                if (_credentialRecovery)
                {
                    // The named mutex is already held by this UI thread. The
                    // bootstrap borrows that ownership rather than acquiring a
                    // second first-instance mutex.
                    _officialStartupLock = new Backup.PcOfficialBootstrapSingleInstance(() => createdNew);
                    RecheckOfficialRecovery();
                }
                else
                {
                    _launcherSettings = LauncherSettingsStore.LoadOrCreate(launcherDirectory, null);
                    _noBrowser = HasAnyCommandLineArgument(ExplicitNoBrowserArguments)
                        || (!_restoreApplicationWindow && (_launcherSettings.SilentStart == "All"
                        || (_launcherSettings.SilentStart == "StartupOnly"
                            && (_startupLaunch || !String.IsNullOrEmpty(ReadUpdatedArgument())))));
                }

                using (EventWaitHandle openPageEvent = new EventWaitHandle(
                    false,
                    EventResetMode.AutoReset,
                    openPageEventName))
                {
                    _pendingOpenPageEvent = openPageEvent;
                    WinRT.ComWrappersSupport.InitializeComWrappers();
                    WinUIApplication.Start(delegate(ApplicationInitializationCallbackParams parameters)
                    {
                        DispatcherQueue dispatcherQueue = DispatcherQueue.GetForCurrentThread();
                        SynchronizationContext.SetSynchronizationContext(
                            new DispatcherQueueSynchronizationContext(dispatcherQueue));
                        _application = new App();
                    });
                    _pendingOpenPageEvent = null;
                    _migrationWait?.Unregister(null);
                    _migrationEvent?.Dispose();
                }

                _officialBootstrap?.Dispose();
                _officialStartupLock?.Dispose();
                GC.KeepAlive(mutex);
            }
        }

        private static void RecheckOfficialRecovery()
        {
            try
            {
                if (_officialStartupLock?.IsHeld != true)
                    throw new Backup.DymOfficialRecoveryException(Backup.DymOfficialRecoveryCode.HostUnavailable);
                string launcherDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                _officialBootstrap ??= Backup.PcOfficialHostBootstrap.InstallActualLocal(
                    LauncherSettingsStore.FilePath, launcherDirectory, _officialStartupLock);
                _officialBootstrap.Configuration.AssertCurrentScope();
                _officialBootstrap.Binding.Gate.ProbeStartup();
                _launcherSettings = _officialBootstrap.Binding.LoadForRecovery(
                    LauncherSettingsStore.RecoveryJsonOptions, () => new LauncherSettings());
                _officialBootstrapFailure = null;
            }
            catch (Backup.DymOfficialRecoveryException error)
            {
                _launcherSettings = null;
                _officialBootstrapFailure = "恢复范围尚未确认：" + error.Code + "。原设置和日志保留。";
            }
            catch
            {
                _launcherSettings = null;
                _officialBootstrapFailure = "恢复配置无法读取。原文件保留，没有创建替代配置。";
            }
        }

        private static async void ShowApplicationPreviewUpdate(string target)
        {
            LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"),
                "Window update menu requested " + target + ".");
            var window = new InfoWindowClient(DispatcherQueue.GetForCurrentThread(), delegate { });
            window.Show();
            window.ShowInfo("检查更新", "正在检查" + target + "更新…");
            await Task.Delay(900);
            if (!window.IsClosed)
                window.CompleteInfo(InfoOutcome.Information, "更新检查预览", "预览模式未请求远端版本。", false);
        }

        private static void ShowApplicationPreviewSettings(string pageTag)
        {
            LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"),
                "Window menu requested " + pageTag + ".");
            if (_settingsPreviewWindow == null)
            {
                _settingsPreviewWindow = new SettingsWindow();
                _settingsPreviewWindow.Destroyed += delegate { _settingsPreviewWindow = null; };
            }
            _settingsPreviewWindow.ShowWindow(pageTag);
        }

        internal static void OnApplicationLaunched()
        {
            if (_pendingOpenPageEvent == null)
            {
                return;
            }

            if (_credentialRecovery)
            {
                EnsureXamlControlsResources();
                _officialRecoveryWindow = new PcOfficialRecoveryWindow(
                    () => _officialBootstrap, () => _launcherSettings,
                    () => _officialBootstrapFailure, RecheckOfficialRecovery,
                    LauncherSettingsStore.FilePath);
                _officialRecoveryWindow.Closed += delegate
                {
                    _officialRecoveryWindow = null;
                    _application.Exit();
                };
                _officialRecoveryWindow.Activate();
                return;
            }

            if (_settingsPreview)
            {
                DispatcherQueue previewDispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(previewDispatcher));
                EnsureXamlControlsResources();

                if (String.Equals(_settingsPreviewPage, "TrayMenu", StringComparison.OrdinalIgnoreCase))
                {
                    LauncherContext.ApplyWindowAppearance(Settings);
                    _trayPreviewMenu = new WinUICompositionTrayMenu();
                    _trayPreviewMenu.SetBalance("余额：¥52.47", "菜单外观预览");
                    _trayPreviewMenu.SetRunning(String.Equals(Environment.GetEnvironmentVariable("DAFEIYU_TRAY_PREVIEW_RUNNING"), "true", StringComparison.OrdinalIgnoreCase));
                    _trayPreviewMenu.ExitClicked += delegate { _application.Exit(); };
                    previewDispatcher.TryEnqueue(delegate { _trayPreviewMenu.ShowAtCursor(); });
                    return;
                }

                if (String.Equals(_settingsPreviewPage, "ApplicationWindow", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(_settingsPreviewPage, "ApplicationStartup", StringComparison.OrdinalIgnoreCase))
                {
                    LauncherContext.ApplyWindowAppearance(Settings);
                    string previewUrl = Environment.GetEnvironmentVariable("DAFEIYU_WINDOW_PREVIEW_URL");
                    if (!Uri.TryCreate(previewUrl, UriKind.Absolute, out Uri previewUri)
                        || !ServicePageUrl.IsUsable(previewUrl, previewUri.Port))
                    {
                        ExitProcess(2);
                        return;
                    }
                    bool previewStartup = String.Equals(_settingsPreviewPage, "ApplicationStartup", StringComparison.OrdinalIgnoreCase);
                    _applicationPreviewWindow = new DshWindow(previewStartup ? null : previewUrl, Settings,
                        message => LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"), message),
                        delegate { LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"), "Browser fallback requested."); },
                        () => ShowApplicationPreviewSettings("General"),
                        () => ShowApplicationPreviewUpdate("启动器/安装器"),
                        () => ShowApplicationPreviewUpdate("DSH"),
                        () => ShowApplicationPreviewUpdate("插件"),
                        () => RestartApplicationPreview(previewUrl),
                        () => ShowApplicationPreviewSettings("ServerMetrics"),
                        () => ShowApplicationPreviewSettings("About"));
                    _applicationPreviewWindow.SetOnlinePresence(new ClientNoticePresence { OnlineCount = 17 });
                    _applicationPreviewWindow.Closed += delegate { _applicationPreviewWindow = null; ExitProcess(0); };
                    _applicationPreviewWindow.SetStartupProgressVisible(Settings?.ProgressReminder == true);
                    _applicationPreviewWindow.Activate();
                    if (previewStartup) RunApplicationStartupPreview(_applicationPreviewWindow, previewUrl);
                    return;
                }

                // --settings-preview=UpdateWindow：单独把右下角那个信息窗口调出来，
                // 给它一个看得见的更新进度状态，方便截图核对（不用真去跑一次更新）。
                if (String.Equals(
                    _settingsPreviewPage,
                    "UpdateWindow",
                    StringComparison.OrdinalIgnoreCase))
                {
                    _infoPreviewWindow = new InfoWindowClient(previewDispatcher, delegate { });
                    _infoPreviewWindow.Show();
                    _infoPreviewWindow.Update(
                        "正在下载启动器更新",
                        "1.2 MB/s · 8.4 MB / 24.0 MB",
                        42);

                    // 同时展示设置界面与右下角信息窗口。
                    _settingsPreviewWindow = new SettingsWindow();
                    _settingsPreviewWindow.Destroyed += delegate
                    {
                        _settingsPreviewWindow = null;
                        ExitProcess(0);
                    };
                    _settingsPreviewWindow.ShowWindow("Updates");
                    return;
                }

                // --settings-preview=ServiceWindow：只演示信息窗口的四种服务状态
                // （进行中 / 成功 / 失败 / 异常退出），完全不碰真实 DSH 服务，方便截图核对。
                if (String.Equals(
                    _settingsPreviewPage,
                    "ServiceWindow",
                    StringComparison.OrdinalIgnoreCase))
                {
                    StartInfoWindowPreview(previewDispatcher);
                    return;
                }

                _settingsPreviewWindow = new SettingsWindow();
                _settingsPreviewWindow.Destroyed += delegate
                {
                    _settingsPreviewWindow = null;
                    ExitProcess(0);
                };
                bool previewMigration = String.Equals(_settingsPreviewPage, "Migration", StringComparison.OrdinalIgnoreCase);
                _settingsPreviewWindow.ShowWindow(previewMigration ? "Home" : _settingsPreviewPage);
                if (previewMigration)
                    _ = ShowMigrationWhenReadyAsync(_settingsPreviewWindow);
                return;
            }

            DispatcherQueue dispatcherQueue = DispatcherQueue.GetForCurrentThread();
            EnsureXamlControlsResources();
            LauncherContext.ApplyWindowAppearance(Settings);
            _migrationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, MigrationEventName);
            _migrationWait = ThreadPool.RegisterWaitForSingleObject(_migrationEvent,
                (_, _) => dispatcherQueue.TryEnqueue(OpenMigrationRequest), null, Timeout.Infinite, false);
            if (LauncherStartupPolicy.OfferMigration(_migrationOnly,
                _startupLaunch || NoBrowser || HasCommandLineArgument("-startup"), Settings.FinalMigrationWelcomeSeen))
            {
                dispatcherQueue.TryEnqueue(() => RunStandaloneMigration(dispatcherQueue, _migrationOnly));
                return;
            }
            StartLauncher(dispatcherQueue);
        }

        // Run before DSH/Node preflight. A missing runtime must not strand the user's data.
        private static async void RunStandaloneMigration(DispatcherQueue dispatcherQueue, bool migrationOnly)
        {
            if (_migrationStarting) return;
            _migrationStarting = true;
            bool resume = false;
            try
            {
                // The source picker remains available even if the runtime is gone.
                // Don't replace a configured data location with a newly detected install.
                if (String.IsNullOrWhiteSpace(Settings.DshRoot))
                {
                    try { Settings.DshRoot = await Task.Run(() => LauncherLocator.FindRoot()); }
                    catch (Exception ex) { WriteStartupDiagnostic("迁移来源自动检测失败：" + ex.GetType().Name); }
                }
                int held = 0;
                var host = new SettingsWindowHost
                {
                    Settings = Settings,
                    Log = WriteStartupDiagnostic,
                    GetServiceStatus = () => "迁移模式 · 未启动服务",
                    IsDshDataInUse = () => Volatile.Read(ref held) != 0 || ExternalDshActive(),
                    TryBeginDshDataTransfer = () => !ExternalDshActive() && Interlocked.CompareExchange(ref held, 1, 0) == 0,
                    EndDshDataTransfer = () => Interlocked.Exchange(ref held, 0),
                    StopService = () => WinFormsMessageBox.Show("请先从原来的终端或应用正常退出 DSH，再返回这里重试。",
                        Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Information)
                };
                _standaloneMigration = new SettingsWindow(IntPtr.Zero, host);
                _standaloneMigration.ShowWindow("Home");
                resume = LauncherStartupPolicy.ContinueAfterMigration(migrationOnly,
                    await ShowMigrationWhenReadyAsync(_standaloneMigration));
            }
            catch (Exception error)
            {
                ReportMigrationFailure(error);
                resume = !migrationOnly;
            }
            var owner = _standaloneMigration;
            _standaloneMigration = null;
            _migrationStarting = false;
            if (resume)
            {
                // Keep a hidden native window until the normal shell or tray exists.
                // Closing the last XAML window can shut down a browser-mode launch.
                owner?.Close();
                StartLauncher(dispatcherQueue, owner);
            }
            else
            {
                owner?.CloseStandaloneMigration();
                _application.Exit();
            }
        }

        private static bool ExternalDshActive()
        {
            // A separately started DSH can be writing data even before its port is listening.
            if (!NativeDshProcessQuery.TryGetNodeProcessIds(out int[] pids)) return true;
            foreach (int pid in pids)
                if (NativeDshProcessQuery.TryReadProcessCommandLine(pid, out string command, out long created)
                    && DshPortResolver.IsDshProcessCommandLine(command)
                    && NativeDshProcessQuery.IsSameLiveProcess(pid, created)) return true;
            return false;
        }

        internal static async Task<bool> ShowMigrationWhenReadyAsync(SettingsWindow window)
        {
            try
            {
                for (int i = 0; i < 120 && window.Content?.XamlRoot == null; i++)
                    await Task.Delay(25);
                if (window.Content?.XamlRoot == null)
                    throw new InvalidOperationException("迁移窗口尚未加载完成。");
                bool resume = await window.ShowFinalMigrationAsync();
                if (!_settingsPreview && !Settings.FinalMigrationWelcomeSeen)
                {
                    Settings.FinalMigrationWelcomeSeen = true;
                    LauncherSettingsStore.Save(Settings);
                }
                return resume;
            }
            catch (Exception error)
            {
                ReportMigrationFailure(error);
                return true;
            }
        }

        private static void ReportMigrationFailure(Exception error)
        {
            WriteStartupDiagnostic("打开迁移引导失败：" + error.GetType().Name);
            WinFormsMessageBox.Show("未能打开迁移引导。请在设置首页重试，或在「更新 → 日志与备份」导出 DSH ZIP。请保留原数据。",
                Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Warning);
        }

        private static void OpenMigrationRequest()
        {
            if (_standaloneMigration != null) _standaloneMigration.Activate();
            else if (_currentContext != null) _currentContext.OpenMigration();
            else if (_startupBootFailed) RunStandaloneMigration(DispatcherQueue.GetForCurrentThread(), true);
            else WinFormsMessageBox.Show("启动器正在初始化。请稍后在设置首页打开迁移引导。",
                Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Information);
        }

        private static void SignalMigration()
        {
            WindowForeground.AllowAnyProcess();
            try
            {
                using var request = EventWaitHandle.OpenExisting(MigrationEventName);
                request.Set();
            }
            catch (Exception)
            {
                // Never fall back to OpenPage: a pre-1.8.9 instance does not own this event.
                WinFormsMessageBox.Show("已有启动器实例。请从托盘退出旧版，再打开迁移引导。",
                    Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Information);
            }
        }

        private static void StartLauncher(DispatcherQueue dispatcherQueue, SettingsWindow migrationOwner = null)
        {
            bool applicationStartup = !NoBrowser && (RestoreApplicationWindow || Settings?.PageOpenMode == "Window");
            InfoWindowClient startupWindow = null;
            if (applicationStartup && _startupApplicationWindow != null)
            {
                _startupApplicationWindow.BeginStartup("重新检查运行环境", "正在检查 DSH 与 Node.js 安装路径…");
            }
            else if (applicationStartup)
            {
                _startupApplicationWindow = new DshWindow(null, Settings, WriteStartupDiagnostic, OpenBrowserPage,
                    () =>
                    {
                        if (_currentContext != null) _currentContext.OpenSettingsFromApplicationWindow();
                        else if (_startupBootFailed) OpenMigrationRequest();
                    },
                    () => _currentContext?.CheckUpdatesFromApplicationWindow("启动器/安装器"),
                    () => _currentContext?.CheckUpdatesFromApplicationWindow("DSH"),
                    () => _currentContext?.CheckUpdatesFromApplicationWindow("插件"),
                    () =>
                    {
                        if (_currentContext != null) _currentContext.RestartFromApplicationWindow();
                        else if (_startupBootFailed && !_migrationStarting)
                        {
                            _startupBootFailed = false;
                            StartLauncher(dispatcherQueue, migrationOwner);
                        }
                    },
                    () => _currentContext?.OpenServerSettingsFromApplicationWindow(),
                    () => _currentContext?.OpenAboutFromApplicationWindow());
                _startupApplicationWindow.Closed += delegate
                {
                    _startupApplicationWindow = null;
                    _startupWindowDismissed = true;
                    if (_startupBootFailed && _currentContext == null && !_migrationStarting) ExitProcess(1);
                };
                _startupApplicationWindow.SetStartupProgressVisible(Settings?.ProgressReminder == true);
                _startupApplicationWindow.ReportStartup("Checking runtime", "Native application window created. Resolving DSH and Node.js...");
                _startupApplicationWindow.Activate();
            }
            else
            {
                startupWindow = new InfoWindowClient(dispatcherQueue, WriteStartupDiagnostic, LauncherReminderKind.Service);
                startupWindow.Show();
                startupWindow.ShowInfo("正在启动 DSH 服务", "正在检查运行环境…");
            }
            // Let the native shell paint before disk discovery and environment checks.
            dispatcherQueue.TryEnqueue(async delegate
            {
                try
                {
                    while (true)
                    {
                        await Task.Run(delegate { _resolvedRoot = FindRoot(); _resolvedNode = FindNode(); });
                        string problem = LauncherBootRecovery.MissingRuntime(_resolvedRoot, _resolvedNode);
                        if (problem == null) break;
                        WriteStartupDiagnostic("自检失败：" + problem);
                        if (NoBrowser)
                        {
                            _startupBootFailed = true;
                            startupWindow?.CompleteInfo(InfoOutcome.Failure, "启动环境检查失败", problem);
                            _startupApplicationWindow?.ReportStartup("启动环境检查失败", problem, true);
                            ScheduleFailedStartupExit(dispatcherQueue);
                            return;
                        }
                        var choice = LauncherBootRecovery.Ask(problem, String.IsNullOrEmpty(_resolvedRoot), out string selectedRoot);
                        if (choice == LauncherBootRecovery.Choice.Retry)
                        {
                            if (selectedRoot != null)
                            {
                                Settings.DshRoot = selectedRoot;
                                if (!File.Exists(Settings.NodePath))
                                {
                                    string bundled = Path.Combine(selectedRoot, @"node_modules\node\bin\node.exe");
                                    if (File.Exists(bundled)) Settings.NodePath = bundled;
                                }
                            }
                            continue;
                        }
                        startupWindow?.Close();
                        if (choice == LauncherBootRecovery.Choice.Migrate)
                            RunStandaloneMigration(dispatcherQueue, true);
                        else _application.Exit();
                        return;
                    }
                    _startupApplicationWindow?.ReportStartup("DSH directory", "DSH directory: " + _resolvedRoot);
                    _startupApplicationWindow?.ReportStartup("Node.js executable", "Node.js executable: " + _resolvedNode);
                    _startupApplicationWindow?.ReportStartup("Runtime ready", "Runtime and installation checks passed. Preparing the local service...");
                    startupWindow?.ShowInfo("正在启动 DSH 服务", "正在准备本地服务…");
                    _currentContext = new LauncherContext(_pendingOpenPageEvent, dispatcherQueue);
                    migrationOwner?.CloseStandaloneMigration();
                    if (_startupApplicationWindow != null)
                        _currentContext.SetStartupApplicationWindow(_startupApplicationWindow);
                    else if (startupWindow != null) _currentContext.SetStartupInfoWindow(startupWindow);
                    _currentContext.Start();
                }
                catch (Exception error)
                {
                    _startupBootFailed = true;
                    WriteStartupDiagnostic("启动初始化失败: " + error.GetType().Name);
                    _startupApplicationWindow?.ReportStartup("Initialization failed", "Startup initialization failed: " + error.GetType().Name + ". See launcher.log and retry.", true);
                    startupWindow?.CompleteInfo(InfoOutcome.Failure, "启动初始化失败", "请查看启动器日志后重试。");
                    if (_startupApplicationWindow == null) ScheduleFailedStartupExit(dispatcherQueue);
                }
            });
        }

        private static async void RunApplicationStartupPreview(DshWindow window, string url)
        {
            string log = Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log");
            LauncherLog.Write(log, "Startup preview: native shell created before WebView navigation.");
            window.ReportStartup("Checking runtime", "Native application window created. Preparing the isolated preview...");
            await Task.Delay(1500);
            if (window.IsClosed) return;
            window.ReportStartup("Local service ready", "Isolated DSH service is ready on port " + new Uri(url).Port + ".");
            await Task.Delay(1500);
            if (window.IsClosed) return;
            window.Navigate(url);
            // Reproduce background progress arriving while the SPA is loading.
            for (int step = 0; step < 6 && !window.IsClosed; step++)
            {
                await Task.Delay(350);
                if (!window.IsClosed) window.ReportStartup("Loading conversation", "Waiting for DSH application controls. Readiness check " + (step + 1) + ".");
            }
        }

        private static async void RestartApplicationPreview(string url)
        {
            DshWindow window = _applicationPreviewWindow;
            if (window == null || window.IsClosed || window.IsStartupLoading) return;
            LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"),
                "Offline preview restart callback requested; no production service was restarted.");
            window.BeginStartup("Restarting preview", "Offline preview restart requested. Preparing the conversation window...");
            LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "window-preview.log"),
                "Offline preview restart preparation screen active=" + window.IsStartupLoading + ".");
            await Task.Delay(1200);
            if (window.IsClosed || !ReferenceEquals(window, _applicationPreviewWindow)) return;
            window.ReportStartup("Preview ready", "Preview preparation complete. Reconnecting to the isolated DSH page...");
            window.Navigate(url);
        }

        private static void ScheduleFailedStartupExit(DispatcherQueue dispatcher)
        {
            var timer = dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(10);
            timer.IsRepeating = false;
            timer.Tick += delegate
            {
                if (_currentContext == null && _startupApplicationWindow == null && !_migrationStarting) ExitProcess(1);
            };
            timer.Start();
        }

        /// <summary>
        /// 只给截图/自检用的信息窗口演示：每 3.4 秒换一种状态，
        /// 循环「启动中 → 成功 → 重启中 → 失败 → 异常退出中 → 黄色感叹号」。
        /// 不碰真实 DSH 服务；结果态会自动滑出关闭，所以每一步都新建一个窗口。
        /// </summary>
        private static void StartInfoWindowPreview(DispatcherQueue dispatcherQueue)
        {
            int step = -1;
            DispatcherQueueTimer timer = dispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(3.4);
            timer.IsRepeating = true;
            timer.Tick += delegate(DispatcherQueueTimer sender, object args)
            {
                step++;
                try
                {
                    InfoWindowClient window = _infoPreviewWindow;
                    if (window == null || window.IsClosed)
                    {
                        window = new InfoWindowClient(dispatcherQueue, delegate { });
                        _infoPreviewWindow = window;
                        window.Show();
                    }
                    switch (step % 6)
                    {
                        case 0:
                            window.ShowInfo(
                                "正在启动 DSH 服务",
                                "正在解析 DSH 目录与端口");
                            break;
                        case 1:
                            window.CompleteInfo(
                                InfoOutcome.Success,
                                "DSH 服务已启动",
                                "服务已就绪 · http://127.0.0.1:8787", false);
                            break;
                        case 2:
                            window.ShowInfo(
                                "正在重启 DSH 服务",
                                "已停止旧进程 正在重新拉起服务");
                            break;
                        case 3:
                            window.CompleteInfo(
                                InfoOutcome.Failure,
                                "DSH 服务重启失败",
                                "端口 8787 被占用 · 请先释放端口");
                            break;
                        case 4:
                            window.ShowInfo(
                                "DSH 服务异常退出",
                                "正在读取退出原因");
                            break;
                        default:
                            window.CompleteInfo(
                                InfoOutcome.Warning,
                                "DSH 服务异常退出",
                                "DSH 服务进程已退出 · 详细原因请查看启动器日志");
                            break;
                    }
                }
                catch
                {
                }
            };
            timer.Start();
        }

        /// <summary>
        /// 上一次更新后重启过来的标记(--updated=版本号),用来推一条"更新完成"通知。
        /// 读取一次就记住,避免重复弹。
        /// </summary>
        private static string _updatedFromVersion;

        internal static string ConsumeUpdatedVersion()
        {
            if (_updatedFromVersion == null)
            {
                _updatedFromVersion = ReadUpdatedArgument();
            }

            string value = _updatedFromVersion;
            _updatedFromVersion = string.Empty;
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private static string ReadUpdatedArgument()
        {
            try
            {
                string[] arguments = Environment.GetCommandLineArgs();
                for (int index = 1; index < arguments.Length; index++)
                {
                    string argument = arguments[index];
                    if (argument.StartsWith("--updated=", StringComparison.OrdinalIgnoreCase))
                    {
                        return argument.Substring("--updated=".Length).Trim();
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static void ExitProcess(int code)
        {
            try
            {
                InfoWindowClient.CloseAllAndWait();
                Environment.Exit(code);
            }
            catch
            {
            }
        }

        private static string FindRoot()
        {
            string configuredRoot = _launcherSettings == null
                ? null
                : _launcherSettings.DshRoot;
                if (!String.IsNullOrWhiteSpace(configuredRoot))
                {
                try
                {
                    string marker = Path.Combine(
                        configuredRoot,
                        @"node_modules\@deepseek-ai\dsh\lib\bin.js");
                    if (File.Exists(marker))
                    {
                        LauncherSettingsStore.EnsureLegacyApiKeyMigrated(
                            _launcherSettings,
                            configuredRoot);
                        return configuredRoot;
                    }
                }
                catch
                {
                }
            }

            string root = LauncherLocator.FindRoot();
            if (!string.IsNullOrEmpty(root))
            {
                if (_launcherSettings != null)
                {
                    _launcherSettings.DshRoot = root;
                    LauncherSettingsStore.Save(_launcherSettings);
                    LauncherSettingsStore.EnsureLegacyApiKeyMigrated(
                        _launcherSettings,
                        root);
                }

                return root;
            }

            WriteStartupDiagnostic("找不到 DSH 根目录。");
            return null;
        }

        private static string FindNode()
        {
            string configuredNode = _launcherSettings == null
                ? null
                : _launcherSettings.NodePath;
            if (!String.IsNullOrWhiteSpace(configuredNode)
                && File.Exists(configuredNode))
            {
                return configuredNode;
            }

            string node = LauncherLocator.FindNode();
            if (!string.IsNullOrEmpty(node))
            {
                if (_launcherSettings != null)
                {
                    _launcherSettings.NodePath = node;
                    LauncherSettingsStore.Save(_launcherSettings);
                }

                return node;
            }

            WriteStartupDiagnostic("找不到 node.exe,DSH 服务无法启动。");
            return null;
        }

        /// <summary>启动期的问题写进日志。这里刻意不依赖 LauncherContext 的实例日志。</summary>
        private static void WriteStartupDiagnostic(string message)
        {
            LauncherLog.Write(Path.Combine(LauncherSettingsStore.DirectoryPath, "launcher-boot.log"),
                "[caller=" + LauncherLog.CallerLocation() + "] " + message);
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static void RelaunchElevated()
        {
            bool alreadyElevatedAttempt = Array.IndexOf(
                Environment.GetCommandLineArgs(),
                ElevatedArgument) >= 0;
            if (alreadyElevatedAttempt)
            {
                WinFormsMessageBox.Show(
                    "无法获得管理员权限，Dafeiyu-Go 不能启动。",
                    Constants.Title,
                    WinFormsMessageBoxButtons.OK,
                    WinFormsMessageBoxIcon.Error);
                return;
            }

            try
            {
                string executablePath = Environment.ProcessPath;
                if (String.IsNullOrEmpty(executablePath))
                {
                    executablePath = WinFormsApplication.ExecutablePath;
                }

                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = BuildElevatedArguments(),
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };
                Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                WinFormsMessageBox.Show(
                    "请求管理员权限失败：" + exception.Message,
                    Constants.Title,
                    WinFormsMessageBoxButtons.OK,
                    WinFormsMessageBoxIcon.Error);
            }
        }

        private static void SignalExistingInstance()
        {
            // The named event does not expose the owner PID. Grant only at this
            // explicit second-launch gesture; no timer repeatedly takes focus.
            WindowForeground.AllowAnyProcess();
            try
            {
                using (EventWaitHandle openPageEvent = EventWaitHandle.OpenExisting(OpenPageEventName))
                {
                    openPageEvent.Set();
                    return;
                }
            }
            catch
            {
            }

            OpenPage();
        }

        internal static void OpenPage()
        {
            OpenPage(ReadLastUrl());
        }

        internal static void OpenPage(string url)
        {
            if (_currentContext != null && (RestoreApplicationWindow || String.Equals(Settings?.PageOpenMode, "Window", StringComparison.Ordinal)))
            {
                _currentContext.OpenApplicationWindow(url);
                return;
            }
            OpenBrowserPage(url);
        }

        internal static void OpenBrowserPage(string url)
        {
            try
            {
                if (String.IsNullOrEmpty(url))
                {
                    url = BuildServiceUrl(ServicePort);
                }

                string explorer = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe");
                if (File.Exists(explorer))
                {
                    ProcessStartInfo explorerStart = new ProcessStartInfo
                    {
                        FileName = explorer,
                        Arguments = QuoteArgument(url),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    Process.Start(explorerStart);
                    return;
                }

                ProcessStartInfo startInfo = new ProcessStartInfo(url)
                {
                    UseShellExecute = true
                };
                Process.Start(startInfo);
            }
            catch
            {
            }
        }

        /// <summary>
        /// DSH 服务端口。每台机器可能不一样(别人手动启动时可能带了 --port),
        /// 所以启动时探测一次,之后到处都用这个值,不再写死 8787。
        /// </summary>
        private static int _servicePort = DshPortResolver.DefaultPort;

        internal static int ServicePort
        {
            get { return _servicePort; }
            set
            {
                if (value > 0 && value <= 65535)
                {
                    _servicePort = value;
                }
            }
        }

        internal static string BuildServiceUrl(int port)
        {
            return "http://127.0.0.1:" + port + "/";
        }

        /// <summary>是不是本机 DSH 的地址(端口不固定,只看主机名和 token)。</summary>
        internal static bool IsLocalServiceUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return false;
            }

            return url.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase);
        }

        internal static string ReadLastUrl()
        {
            try
            {
                string root = LauncherLocator.FindRoot();
                if (string.IsNullOrEmpty(root))
                {
                    return BuildServiceUrl(ServicePort);
                }

                string path = Path.Combine(root, @"logs\last-url.txt");
                if (!File.Exists(path))
                {
                    return BuildServiceUrl(ServicePort);
                }

                string value = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (ServicePageUrl.IsUsable(value, ServicePort))
                {
                    return ServicePageUrl.StripToken(value);
                }
            }
            catch
            {
            }

            return BuildServiceUrl(ServicePort);
        }

        internal static string QuoteArgument(string value)
        {
            if (String.IsNullOrEmpty(value))
            {
                return "\"\"";
            }

            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private static bool HasCommandLineArgument(string expected)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            for (int index = 0; index < arguments.Length; index++)
            {
                if (String.Equals(arguments[index], expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasAnyCommandLineArgument(string[] expected)
        {
            for (int index = 0; index < expected.Length; index++)
            {
                if (HasCommandLineArgument(expected[index]))
                {
                    return true;
                }
            }

            return false;
        }

        // 开机自启统一使用 --no-browser,启动后只驻留托盘,不弹浏览器
        internal static string BuildStartupArguments()
        {
            return "--no-browser";
        }

        // 提权重启时把原来的自启参数带上,否则提权后的实例会又去弹浏览器
        private static string BuildElevatedArguments()
        {
            StringBuilder builder = new StringBuilder();
            string[] rawArguments = Environment.GetCommandLineArgs();
            for (int index = 1; index < rawArguments.Length; index++)
            {
                string value = rawArguments[index];
                if (String.Equals(value, ElevatedArgument, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(QuoteArgument(value));
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(ElevatedArgument);
            return builder.ToString();
        }

        private static void EnsureXamlControlsResources()
        {
            try
            {
                foreach (ResourceDictionary dictionary in
                    WinUIApplication.Current.Resources.MergedDictionaries)
                {
                    if (dictionary is Microsoft.UI.Xaml.Controls.XamlControlsResources)
                    {
                        return;
                    }
                }

                WinUIApplication.Current.Resources.MergedDictionaries.Add(
                    new Microsoft.UI.Xaml.Controls.XamlControlsResources());
            }
            catch
            {
            }
        }

    }

    /// <summary>
    /// 开机自启支持:同时维护注册表 Run 键和“启动”文件夹快捷方式。
    /// 启用时会把 --no-browser 一起写进去,开机只驻留托盘,不弹浏览器。
    /// </summary>
    internal static class StartupSupport
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "DeepSeek Harness";
        private const string ShortcutName = "DeepSeek Harness.lnk";

        /// <summary>开机自启用的计划任务名(1.3.14 起自启走计划任务,不再用 Run 键)。</summary>
        private const string TaskName = "DeepSeekHarnessAutostart";
        private const string ApproveKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

        /// <summary>
        /// 日志路径不能写死开发机目录。装在别人机器上时,写到 %LOCALAPPDATA%\DeepSeekHarness\launcher.log。
        /// </summary>
        private static string LogPath
        {
            get
            {
                return Path.Combine(
                    LauncherSettingsStore.DirectoryPath,
                    "launcher.log");
            }
        }

        private static void Log(string message)
        {
            LauncherLog.Write(LogPath, "[startup caller=" + LauncherLog.CallerLocation() + "] " + message);
        }

        private static string GetLauncherPath()
        {
            string processPath = Environment.ProcessPath;
            if (String.IsNullOrEmpty(processPath))
            {
                processPath = WinFormsApplication.ExecutablePath;
            }

            FileInfo info = new FileInfo(processPath);

            // 优先指向外层引导程序 “DeepSeek Harness.exe”,它带 requireAdministrator 清单,
            // 双击时直接弹一次 UAC;Core.exe 只是它的子进程。
            string bootstrapPath = Path.Combine(info.DirectoryName, "DeepSeek Harness.exe");
            if (File.Exists(bootstrapPath))
            {
                return bootstrapPath;
            }

            return processPath;
        }

        private static string ShortcutPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    ShortcutName);
            }
        }

        private static string BuildRunCommand()
        {
            return Program.QuoteArgument(GetLauncherPath())
                + " "
                + Program.BuildStartupArguments();
        }

        /// <summary>
        /// 自启是不是开着。
        ///
        /// 只看计划任务 —— 从 1.3.14 起自启改成走计划任务了。
        /// 老的 Run 键 / 启动文件夹在 <see cref="CleanupLegacyAutostart"/> 里清掉。
        /// </summary>
        public static bool IsEnabled()
        {
            return TaskExists();
        }

        /// <summary>
        /// 打开自启。
        ///
        /// 为什么不用 Run 键或启动文件夹:启动器的清单声明了 requireAdministrator,
        /// 而 Windows 在登录阶段不弹 UAC,那两个位置拉起来的进程会直接被拦掉,自启等于没写。
        /// 计划任务可以用"最高权限运行",由任务计划服务拿管理员令牌启动,不需要 UAC 提示。
        /// </summary>
        public static bool Enable()
        {
            string launcher = GetLauncherPath();
            string arguments = Program.BuildStartupArguments();
            bool created = false;

            try
            {
                string script = BuildRegisterTaskScript(launcher, arguments);
                string output = PowerShellRunner.Run(script, 30000);
                created = TaskExists();
                Log("注册计划任务 " + TaskName + " => " + created.ToString()
                    + " output=" + (output == null ? "(null)" : output.Trim()));
            }
            catch (Exception exception)
            {
                Log(LauncherLog.DescribeException("注册计划任务", exception));
            }

            if (created)
            {
                CleanupLegacyAutostart();
            }

            return created;
        }

        public static bool Disable()
        {
            try
            {
                string script =
                    "$ErrorActionPreference='SilentlyContinue';" +
                    "Unregister-ScheduledTask -TaskName '" + TaskName + "' -Confirm:$false";
                PowerShellRunner.Run(script, 20000);
            }
            catch (Exception exception)
            {
                Log(LauncherLog.DescribeException("删除计划任务", exception));
            }

            CleanupLegacyAutostart();
            Log("开机自启已关闭,任务还在: " + TaskExists().ToString());
            return !TaskExists();
        }

        /// <summary>1.3.13 及以前写下的 Run 键和启动文件夹快捷方式,留着会重复启动。</summary>
        private static void CleanupLegacyAutostart()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null && key.GetValue(RunValueName) != null)
                    {
                        key.DeleteValue(RunValueName, false);
                        Log("已清理旧的 Run 键自启项");
                    }
                }
            }
            catch (Exception exception)
            {
                Log(LauncherLog.DescribeException("清 Run 键", exception));
            }

            try
            {
                string shortcut = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    ShortcutName);
                if (File.Exists(shortcut))
                {
                    File.Delete(shortcut);
                    Log("已清理旧的启动文件夹快捷方式");
                }
            }
            catch (Exception exception)
            {
                Log(LauncherLog.DescribeException("清启动文件夹", exception));
            }
        }

        private static bool TaskExists()
        {
            try
            {
                string taskFile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "Tasks", TaskName);
                return File.Exists(taskFile);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 生成注册计划任务的 PowerShell 脚本。
        /// 用 ScheduledTasks 模块而不是 schtasks.exe —— 后者对中文用户名的编码处理很糟。
        /// </summary>
        private static string BuildRegisterTaskScript(string launcher, string arguments)
        {
            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            builder.Append("$ErrorActionPreference='Stop';");
            builder.Append("$user = \"$env:USERDOMAIN\\$env:USERNAME\";");
            builder.Append("$action = New-ScheduledTaskAction -Execute " + PsQuote(launcher));
            if (!string.IsNullOrEmpty(arguments))
            {
                builder.Append(" -Argument " + PsQuote(arguments));
            }

            builder.Append(";");
            builder.Append("$trigger = New-ScheduledTaskTrigger -AtLogon -User $user;");
            builder.Append("$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest;");
            builder.Append("$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 0);");
            builder.Append("Register-ScheduledTask -TaskName '" + TaskName + "' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null;");
            builder.Append("Write-Output 'registered'");
            return builder.ToString();
        }

        private static string PsQuote(string value)
        {
            if (value == null)
            {
                return "''";
            }

            return "'" + value.Replace("'", "''") + "'";
        }

        private static void CreateShortcut()
        {
            string shortcutPath = ShortcutPath;
            string targetPath = GetLauncherPath();
            string arguments = Program.BuildStartupArguments();
            string workingDirectory = Path.GetDirectoryName(targetPath);

            // 用 WScript.Shell 生成 .lnk,免去手写 ShellLink COM 结构
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                throw new InvalidOperationException("WScript.Shell 不可用");
            }

            object shell = Activator.CreateInstance(shellType);
            try
            {
                object shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { shortcutPath });
                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember(
                    "TargetPath",
                    System.Reflection.BindingFlags.SetProperty,
                    null,
                    shortcut,
                    new object[] { targetPath });
                shortcutType.InvokeMember(
                    "Arguments",
                    System.Reflection.BindingFlags.SetProperty,
                    null,
                    shortcut,
                    new object[] { arguments });
                shortcutType.InvokeMember(
                    "WorkingDirectory",
                    System.Reflection.BindingFlags.SetProperty,
                    null,
                    shortcut,
                    new object[] { workingDirectory });
                shortcutType.InvokeMember(
                    "IconLocation",
                    System.Reflection.BindingFlags.SetProperty,
                    null,
                    shortcut,
                    new object[] { targetPath + ",0" });
                shortcutType.InvokeMember(
                    "Description",
                    System.Reflection.BindingFlags.SetProperty,
                    null,
                    shortcut,
                    new object[] { "Dafeiyu-Go 开机自启(静默驻留托盘)" });
                shortcutType.InvokeMember(
                    "Save",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shortcut,
                    null);
            }
            finally
            {
                if (shell != null && Marshal.IsComObject(shell))
                {
                    Marshal.ReleaseComObject(shell);
                }
            }

            MarkShortcutApproved();
        }

        // Windows 的“启动应用”开关把状态记在这里,不写的话可能出现“已禁用”的灰点
        private static void MarkShortcutApproved()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(ApproveKeyPath))
                {
                    byte[] enabled = new byte[12];
                    enabled[0] = 2;
                    key.SetValue(ShortcutName, enabled, RegistryValueKind.Binary);
                }
            }
            catch (Exception exception)
            {
                Log(LauncherLog.DescribeException("写启动批准项", exception));
            }
        }
    }

    /// <summary>
    /// 托盘菜单图标用的字体。
    ///
    /// Windows 11 才有 "Segoe Fluent Icons",Windows 10 只有 "Segoe MDL2 Assets"。
    /// 之前代码写死了 Fluent,装到 Win10 上全变成豆腐框。这里探测一下,有就用新的,
    /// 没有就退到 MDL2 —— 菜单里用到的字形在设计上两套都有,所以退档不会缺图标。
    /// </summary>
    internal static class IconFont
    {
        private static Microsoft.UI.Xaml.Media.FontFamily _family;

        public static Microsoft.UI.Xaml.Media.FontFamily Family
        {
            get
            {
                if (_family == null)
                {
                    _family = Resolve();
                }

                return _family;
            }
        }

        /// <summary>给日志用:到底选中了哪套字体。</summary>
        public static string FamilyName
        {
            get
            {
                return IsInstalled("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            }
        }

        private static Microsoft.UI.Xaml.Media.FontFamily Resolve()
        {
            string name = FamilyName;
            try
            {
                return new Microsoft.UI.Xaml.Media.FontFamily(name);
            }
            catch
            {
                return new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Symbol");
            }
        }

        private static bool IsInstalled(string familyName)
        {
            try
            {
                // 字体装没装,看注册表里的字体表最省事,不依赖 UI 线程
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts"))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    foreach (string valueName in key.GetValueNames())
                    {
                        if (valueName.IndexOf(familyName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }

            return false;
        }
    }

    internal sealed partial class LauncherContext
    {
        private readonly DispatcherQueue _dispatcherQueue;
        private readonly EventWaitHandle _openPageEvent;
        private readonly RegisteredWaitHandle _openPageWait;
        private string _root;
        private string _nodePath;
        private string _dshBin;
        private readonly string _logPath;
        private string _lastUrlPath;
        private readonly string _apiPromptedPath;
        private readonly LauncherSettings _settings;
        private readonly Icon _appIcon;
        private readonly NativeTrayIcon _trayIcon;
        private readonly WinUICompositionTrayMenu _trayMenu;
        private readonly DispatcherQueueTimer _balanceTimer;
        private ClientNoticeStore _noticeStore;
        private ClientNoticeClient _noticeClient;
        private HttpClient _noticeHttp;
        private FeedbackClient _feedbackReplyClient;
        private CancellationTokenSource _feedbackReplyStop;
        private Task _feedbackReplyTask;
        private bool _developerIdentityActive;
        private string _developerFeedbackCredential;
        private CancellationTokenSource _developerFeedbackStop;
        private Task _developerFeedbackTask;
        private readonly ClientNoticeQueue _noticeQueue = new ClientNoticeQueue();
        private ClientNoticeMessage _activeNotice;
        private InfoWindowClient _noticeWindow;
        private ClientNoticePresence _noticePresence;
        private readonly Queue<bool> _backendStatusNotices = new Queue<bool>();
        // null means that no complete backend availability transition has been observed yet.
        // A first failed probe must still be shown as an offline notice; a first successful
        // probe must remain silent because there was no prior outage to recover from.
        private bool? _backendWasOffline;
        private DispatcherQueueTimer _noticeTimer;
        private DeepSeekBalanceAlertTracker _balanceAlertTracker;

        private Process _service;
        private readonly object _serviceStartupOutputLock = new object();
        private readonly Queue<string> _serviceStartupOutput = new Queue<string>();
        private Thread _serviceOutputThread;
        private Thread _serviceErrorThread;
        private bool _serviceOutputEof;
        private bool _serviceErrorEof;
        private TaskCompletionSource _serviceOutputCompleted;
        private TaskCompletionSource _serviceErrorCompleted;
        private DispatcherQueueTimer _apiPromptTimer;
        private string _apiKey;
        private string _lastBalanceText;
        private string _lastBalanceDisplay = String.Empty;
        private string _balanceToolTip = "点击修改 API 设置。";
        private DateTime _lastBalanceUpdatedUtc;
        private int _balanceRequestInProgress;
        private volatile bool _serviceRunning;
        private volatile bool _startupInProgress;
        private readonly object _dshDataOperationLock = new object();
        private bool _dshDataTransferInProgress;
        private bool _pendingOpenAfterStartup;
        private int _serviceGeneration;
        private int _openPageRequestId;
        private bool _openPageProbeInProgress;
        private bool _suppressExitNotification;
        private volatile bool _exiting;
        private bool _apiSettingsOpen;
        private bool _portSettingDeferred;
        private DateTime _lastMenuRefreshUtc;
        private volatile string _serviceUrl;
        private DispatcherQueueTimer _autoOpenPageTimer;

        private const string LauncherUpdateWindowTitle = "更新 Dafeiyu-GO";

        /// <summary>自更新状态。</summary>
        private volatile bool _updateInProgress;
        // 右键菜单触发的手动检查必须能接管正在显示的服务提示窗口。
        private volatile bool _manualUpdateWindowRequested;
        private volatile bool _dshUpdateInProgress;
        private int _pluginUpdateInProgress;
        private volatile bool _launcherUpdateRestartPending;
        private string _availableUpdateVersion;
        private UpdateManifest _pendingManifest;
        private DateTime _updateDownloadStartedUtc;
        private string _pendingUpdateNotification = String.Empty;
        private string _launcherDirectory;

        /// <summary>
        /// 右下角那个信息窗口。更新进度和服务启动/重启提示共用同一个实例：
        /// 服务提示优先，服务在跑时更新进度只写日志、不抢信息窗口（两个窗叠在同一个角落没法看）。
        /// </summary>
        private InfoWindowClient _infoWindow;
        private volatile bool _startupUpdateFlow = false;
        private DateTime _startupServiceReadyUtc = DateTime.MinValue;
        private volatile bool _serviceWindowActive;
        private bool _serviceWindowRestarting;
        private SettingsWindow _settingsWindow;
        private SettingsWindowHost _settingsHost;
        private volatile UpdateUiSnapshot _launcherUpdateUi =
            new UpdateUiSnapshot();
        private volatile UpdateUiSnapshot _dshUpdateUi =
            new UpdateUiSnapshot();
        private volatile UpdateUiSnapshot _installerUpdateUi = new UpdateUiSnapshot();
        private int _installerUpdateInProgress;
        private volatile UpdateUiSnapshot _pluginUpdateUi =
            new UpdateUiSnapshot();
        private readonly object _startupCheckLock = new object();
        private readonly Dictionary<string, string> _startupCheckDetails = new Dictionary<string, string>();
        private readonly HashSet<string> _startupCheckFailures = new HashSet<string>();
        private volatile bool _backgroundStartupCheckFlow;
        private readonly object _startupInstallerLock = new object();
        private bool _startupInstallerChecked;
        private InstallerUpdatePackage _startupInstallerPackage;
        private string _startupInstallerError;

        /// <summary>服务是不是本进程拉起来的。不是的话退出时不该去杀别人的进程。</summary>
        private volatile bool _serviceStartedByUs = true;

        /// <summary>本次使用的 DSH 服务端口(启动时探测,之后不再变)。</summary>
        private int _port = DshPortResolver.DefaultPort;
        private int _randomPort;

        public LauncherContext(EventWaitHandle openPageEvent, DispatcherQueue dispatcherQueue)
        {
            _openPageEvent = openPageEvent;
            _dispatcherQueue = dispatcherQueue;
            _root = Program.ResolvedRoot;
            _nodePath = Program.ResolvedNode;
            _dshBin = Path.Combine(_root, @"node_modules\@deepseek-ai\dsh\lib\bin.js");
            _launcherDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            _settings = Program.Settings ?? LauncherSettingsStore.LoadOrCreate(
                _launcherDirectory,
                _root);
            if (String.IsNullOrWhiteSpace(_settings.DshRoot))
            {
                _settings.DshRoot = _root;
            }

            if (String.IsNullOrWhiteSpace(_settings.NodePath))
            {
                _settings.NodePath = _nodePath;
            }

            LauncherSettingsStore.Save(_settings);
            ApplyAppearanceFromSettings();

            // 每次启动都重新判端口:先看运行中的 dsh 进程,再看 DSH 自己写的 last-url.txt,
            // 然后探常见端口,最后才自己挑一个。别人机器上端口可能不是 8787。
            bool serviceAlreadyRunning;
            _port = DshPortResolver.Resolve(
                _root,
                _settings,
                ref _randomPort,
                out serviceAlreadyRunning,
                out _portSettingDeferred);
            Program.ServicePort = _port;
            _serviceStartedByUs = !serviceAlreadyRunning;

            // 记下这次找到的路径,下次启动不用再满盘找
            LauncherLocator.Remember(_root, _nodePath);

            // 运行数据分两处放:
            //   · launcher.log 跟 launcher-boot.log 一起放 %LOCALAPPDATA%\DeepSeekHarness
            //     —— 跟 README 说明一致,也避免不同用户对 DSH 目录没写权限时日志丢失
            //   · last-url.txt / 提示标记 留在 DSH 根目录的 logs 下,跟 DSH 自己的日志作伴
            string dshLogDirectory = Path.Combine(_root, "logs");
            Directory.CreateDirectory(dshLogDirectory);

            string userLogDirectory = LauncherSettingsStore.DirectoryPath;
            Directory.CreateDirectory(userLogDirectory);

            _logPath = Path.Combine(userLogDirectory, "launcher.log");
            _lastUrlPath = Path.Combine(dshLogDirectory, "last-url.txt");
            _apiPromptedPath = Path.Combine(dshLogDirectory, "api-settings-prompted.flag");
            _serviceUrl = Program.ReadLastUrl();
            _apiKey = LauncherSettingsStore.ReadApiKey(_settings);
            _balanceAlertTracker = new DeepSeekBalanceAlertTracker(
                Path.Combine(_root, @".dsh\launcher-alerts.json"),
                Path.Combine(_root, @".dsh\.dshw-usage.json"),
                _settings);
            StartNoticeClient();
            WriteLog("Launcher started. Version " + Constants.Version + ", elevated=" + IsAdministrator());
            WriteLog("网络代理：" + ProxySupport.Describe(_settings));

            // 每次运行都测一遍各加速源的延迟：自动模式按实测最快的排，
            // 自选模式只把结果展示给用户。放后台，不挡启动。
            AcceleratorLatencyWatcher.Start(_settings, WriteLog);
            AcceleratorLatencyService.MeasureInBackground(
                _settings,
                WriteLog,
                null);

            _appIcon = LoadAppIcon();
            _trayIcon = new NativeTrayIcon(Constants.TrayIconId, Constants.Title + " 正在启动...", _appIcon);
            _trayMenu = new WinUICompositionTrayMenu();
            _trayMenu.BalanceClicked += BalanceItemClick;
            _trayMenu.OpenClicked += OpenItemClick;
            _trayMenu.RestartClicked += RestartItemClick;
            _trayMenu.UpdateClicked += UpdateItemClick;
            _trayMenu.SettingsClicked += SettingsItemClick;
            _trayMenu.ForceStopClicked += ForceStopItemClick;
            _trayMenu.ExitClicked += ExitItemClick;

            _trayIcon.ContextMenuRequested += TrayContextMenuRequested;
            _trayIcon.DoubleClick += TrayDoubleClick;

            NotificationService.Initialize(message => InvokeOnUi(() => ShowClientNotice(message)));
            WriteLog("通知通道：信息窗");

            _balanceTimer = _dispatcherQueue.CreateTimer();
            _balanceTimer.Interval = TimeSpan.FromMinutes(1);
            _balanceTimer.IsRepeating = true;
            _balanceTimer.Tick += delegate(DispatcherQueueTimer sender, object args)
            {
                RefreshBalanceAsync();
            };

            _openPageWait = ThreadPool.RegisterWaitForSingleObject(
                _openPageEvent,
                delegate(object state, bool timedOut)
                {
                    if (!timedOut)
                    {
                        InvokeOnUi(OpenRequestedPage);
                    }
                },
                null,
                Timeout.Infinite,
                false);

            if (String.IsNullOrEmpty(_apiKey))
            {
                SetBalanceUnconfigured();
            }
            else
            {
                SetBalanceLoading();
                RefreshBalanceAsync();
            }

            if (_portSettingDeferred)
            {
                DispatcherQueueTimer portNoticeTimer =
                    _dispatcherQueue.CreateTimer();
                portNoticeTimer.Interval = TimeSpan.FromSeconds(2);
                portNoticeTimer.IsRepeating = false;
                portNoticeTimer.Tick += delegate
                {
                    portNoticeTimer.Stop();
                    ShowNotification(
                        "检测到 DSH 已在端口 "
                        + _port.ToString()
                        + " 运行。当前端口设置将在下次重启服务时生效。",
                        false, LauncherReminderKind.Service);
                };
                portNoticeTimer.Start();
            }
        }

        public void Start()
        {
            // 双击启动后立即给用户反馈。更新检查和服务启动都在后台线程进行，
            // 不能等后台线程返回后才创建信息窗，否则启动期间只剩托盘图标。
            if (_infoWindow == null)
            {
                ShowServiceWindow(false, "正在启动 DSH 服务…");
            }

            // 刚更新完重启回来的,先记下结果,避免启动线程先跑完弹出普通启动通知。
            string updatedFrom = Program.ConsumeUpdatedVersion();
            if (!string.IsNullOrEmpty(updatedFrom))
            {
                WriteLog("本实例是更新后重启的: " + updatedFrom + " -> " + Constants.Version);
                _pendingUpdateNotification =
                    "启动器已更新到 v" + Constants.Version + "，DSH 服务已运行。";
            }

            // 1.6.1 补丁：上次应用补丁后没等到健康标记就退出了，说明那次启动很可能失败 ——
            // 先把这些补丁回滚掉再继续正常启动。异常只记日志，绝不拦住启动。
            try
            {
                List<string> rolledBack = PatchApplyService.RecoverFromFailedStartup(WriteLog);
                if (rolledBack != null && rolledBack.Count > 0)
                {
                    WriteLog("补丁：上次启动未确认成功，已回滚 "
                        + rolledBack.Count + " 个（"
                        + String.Join(", ", rolledBack.ToArray()) + "）");
                }
            }
            catch (Exception patchException)
            {
                WriteLog("补丁：启动回滚检查失败：" + patchException.Message);
            }

            _balanceTimer.Start();
            Thread serviceMonitorThread = new Thread(
                ServiceMonitorThreadProc);
            serviceMonitorThread.IsBackground = true;
            serviceMonitorThread.Name = "DeepSeekHarnessServiceMonitor";
            serviceMonitorThread.Start();

            // Network update checks must not delay the local service or browser.
            StartServiceStartupThread();
            StartUpdateThread(delegate()
            {
                try
                {
                    RunConfiguredUpdates();
                }
                catch (Exception updateException)
                {
                    WriteLog("后台更新检查安排失败: "
                        + DescribeException(updateException));
                }
            });

            // 1.6.1 补丁：稳定跑满 10 秒才算这次启动成功 —— 写健康标记并清空 pending。
            // 崩溃或被强杀时标记写不下去，下次启动就会自动回滚那批补丁。
            Thread patchHealthThread = new Thread(delegate()
            {
                try
                {
                    Thread.Sleep(TimeSpan.FromSeconds(10));
                    if (_exiting)
                    {
                        return;
                    }

                    PatchStore.MarkHealthy();
                    PatchApplyService.RecoverFromFailedStartup(WriteLog);
                }
                catch (Exception patchException)
                {
                    WriteLog("补丁：写健康标记失败：" + patchException.Message);
                }
            });
            patchHealthThread.IsBackground = true;
            patchHealthThread.Name = "DeepSeekHarnessPatchHealth";
            patchHealthThread.Start();
        }

        internal void SetStartupInfoWindow(InfoWindowClient window)
        {
            _infoWindow = window;
            // ShowServiceWindow takes ownership as the local service starts.
            _serviceWindowActive = false;
            _serviceWindowRestarting = false;
        }

        internal void OpenSettingsFromApplicationWindow() => ShowSettings("General");
        internal void CheckUpdatesFromApplicationWindow(string target) => CheckUpdatesFromWindow(target);
        internal void RestartFromApplicationWindow() => RestartItemClick();
        internal void OpenServerSettingsFromApplicationWindow() => ShowSettings("ServerMetrics");
        internal void OpenAboutFromApplicationWindow() => ShowSettings("About");

        internal void SetStartupApplicationWindow(DshWindow window)
        {
            _dshWindow = window;
            _dshWindowOrigin = null;
            window.SetOnlinePresence(_noticePresence);
            UpdatePresencePolling();
            window.Closed += delegate
            {
                if (!ReferenceEquals(_dshWindow, window)) return;
                _dshWindow = null;
                _dshWindowOrigin = null;
                UpdatePresencePolling();
                _pendingOpenAfterStartup = false;
                _autoOpenPageTimer?.Stop();
            };
        }

        private bool ReportStartupInApplicationWindow(string title, string detail, bool failed = false)
        {
            DshWindow window = _dshWindow;
            if (window == null || !window.IsStartupLoading || window.IsClosed) return false;
            InvokeOnUi(delegate
            {
                if (ReferenceEquals(_dshWindow, window) && !window.IsClosed && window.IsStartupLoading)
                {
                    window.SetStartupProgressVisible(_settings.ProgressReminder);
                    window.ReportStartup(StartupProgressText.Title(title, failed), StartupProgressText.Detail(detail, failed), failed);
                }
            });
            return true;
        }

        private void StartServiceStartupThread()
        {
            lock (_dshDataOperationLock)
            {
                if (_dshDataTransferInProgress || _startupInProgress || _dshUpdateInProgress || _exiting) return;
                _startupInProgress = true;
            }
            Thread startupThread = new Thread(StartupThreadProc);
            startupThread.IsBackground = true;
            startupThread.Name = "DeepSeekHarnessStartup";
            startupThread.Start();
        }

        private void StartUpdateThread(ThreadStart action)
        {
            Thread updateThread = new Thread(action);
            updateThread.IsBackground = true;
            updateThread.Name = "DeepSeekHarnessUpdate";
            updateThread.Start();
        }

        private void RunConfiguredUpdates()
        {
            if (!IsAutomaticUpdateCheckDue())
            {
                foreach (string label in new[] { "检查启动器更新", "检查安装器更新", "检查 DSH 更新", "检查插件更新", "检查补丁升级" })
                    ReportStartupCheck(label, "Skipped", "未到自动检查周期或已关闭", 0);
                return;
            }

            if (_launcherUpdateRestartPending || _exiting) return;
            var deferred = new List<Action>();
            void Defer(string label, string mode, Action check)
            {
                if (String.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                    ReportStartupCheck(label, "Off", "更新策略已关闭", 0);
                else
                {
                    ReportStartupCheck(label, "Pending", "DSH 服务就绪后运行", 0);
                    deferred.Add(check);
                }
            }
            Defer("检查 DSH 更新", _settings.DshUpdateMode, () => RunStartupCheck("检查 DSH 更新", () => RunDshUpdate(false),
                () => _dshUpdateUi.Activity == UpdateUiActivity.Failed ? _dshUpdateUi.Detail + " 检查失败" : null,
                !String.Equals(_settings.DshUpdateMode, "Off", StringComparison.OrdinalIgnoreCase),
                () => _dshUpdateUi.ProgressText + " " + _dshUpdateUi.Version));
            Action installer = () => RunStartupCheck("检查安装器更新",
                () => RunInstallerUpdate(false, String.Equals(_settings.InstallerUpdateMode, "Install", StringComparison.OrdinalIgnoreCase)),
                () => _installerUpdateUi.Activity == UpdateUiActivity.Failed ? _installerUpdateUi.Detail : null,
                !String.Equals(_settings.InstallerUpdateMode, "Off", StringComparison.OrdinalIgnoreCase),
                () => _installerUpdateUi.ProgressText + " " + _installerUpdateUi.Version);
            Defer("检查启动器更新", _settings.LauncherUpdateMode, () => RunStartupCheck("检查启动器更新", () => RunLauncherUpdate(false),
                () => _launcherUpdateUi.Activity == UpdateUiActivity.Failed ? _launcherUpdateUi.Detail + " 检查失败" : null,
                !String.Equals(_settings.LauncherUpdateMode, "Off", StringComparison.OrdinalIgnoreCase),
                () => _launcherUpdateUi.ProgressText + " " + _launcherUpdateUi.Version));
            Defer("检查安装器更新", _settings.InstallerUpdateMode, installer);
            bool pluginInstall = String.Equals(_settings.PluginUpdateMode, "Install", StringComparison.OrdinalIgnoreCase);
            Action plugins = () => RunStartupCheck("检查插件更新", () => RunPluginUpdates(false, pluginInstall, null),
                () => _pluginUpdateUi.Activity == UpdateUiActivity.Failed ? _pluginUpdateUi.Detail + " 检查失败" : null,
                !String.Equals(_settings.PluginUpdateMode, "Off", StringComparison.OrdinalIgnoreCase),
                () => String.IsNullOrWhiteSpace(_pluginUpdateUi.Detail) ? _pluginUpdateUi.ProgressText : _pluginUpdateUi.Detail);
            Defer("检查插件更新", _settings.PluginUpdateMode, plugins);
            Defer("检查补丁升级", _settings.PatchUpdateMode, RunPatchesWithStartupProgress);
            WriteLog("自动更新检查已安排，全部检查将在本地服务就绪后运行。");
            if (deferred.Count == 0)
            {
                MarkAutomaticUpdateCheckCompleted();
                return;
            }
            _ = StartupBackgroundUpdates.RunWhenReadyAsync(
                () => !_startupUpdateFlow && !_startupInProgress && _serviceRunning
                    && !_updateInProgress && !_dshUpdateInProgress && _pluginUpdateInProgress == 0 && _installerUpdateInProgress == 0
                    && (_startupServiceReadyUtc == DateTime.MinValue
                        || (DateTime.UtcNow - _startupServiceReadyUtc).TotalSeconds >= 3),
                () => _exiting || _launcherUpdateRestartPending,
                () =>
            {
                _backgroundStartupCheckFlow = true;
                try
                {
                    ShowUpdateWindow("检查更新", "DSH 已就绪，正在读取更新版本。");
                    StartupBackgroundUpdates.RunChecks(deferred,
                        () => _exiting || _launcherUpdateRestartPending, MarkAutomaticUpdateCheckCompleted,
                        AutomaticUpdateChecksSucceeded);
                }
                catch (Exception updateException)
                {
                    WriteLog("后台自动更新检查出错: " + DescribeException(updateException));
                }
                finally
                {
                    CompleteStartupBackgroundChecks();
                    _backgroundStartupCheckFlow = false;
                }
            });
        }

        private void MarkAutomaticUpdateCheckCompleted()
        {
            if (_exiting || _launcherUpdateRestartPending) return;
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            LauncherSettingsStore.Save(_settings);
        }

        private bool AutomaticUpdateChecksSucceeded()
        {
            lock (_startupCheckLock)
                return !new[] { "检查启动器更新", "检查安装器更新", "检查 DSH 更新", "检查插件更新", "检查补丁升级" }
                    .Any(label => _startupCheckFailures.Contains(label));
        }

        private void ReportStartupCheck(string label, string state, string detail, long milliseconds)
        {
            string displayState = state switch
            {
                "Checking" => "正在检查", "Completed" => "检查完成", "Pending" => "待检查",
                "Off" => "已关闭", "Skipped" => "已跳过", _ => "检查失败"
            };
            string result = (detail ?? String.Empty).Trim();
            string summary;
            if (state != "Checking" && result.Length > 0)
            {
                summary = label + " · " + result;
            }
            else
            {
                summary = label + " · " + displayState;
            }
            WriteLog("[启动检查] " + state + " · " + summary + " · " + milliseconds + " ms"
                + (String.IsNullOrWhiteSpace(detail) ? "" : " · " + detail));
            ReportStartupInApplicationWindow(StartupProgressText.Title(label),
                StartupProgressText.Title(label) + ": " + state + ". "
                + StartupProgressText.Detail(detail, state == "Failed") + " Elapsed: " + milliseconds + " ms.", false);
            lock (_startupCheckLock)
            {
                _startupCheckDetails[label] = summary;
                if (state == "Failed") _startupCheckFailures.Add(label);
                else _startupCheckFailures.Remove(label);
            }
            // The DSH service owns this window after handoff; background checks only
            // publish state/logs and never reclaim a service-start/result window.
            // Announcement/notification polling is auxiliary. During startup it
            // must never reclaim the shared window or cover DSH/update progress.
            bool auxiliaryNoticeCheck = label == "检查公告" || label == "检查通知";
            if (!auxiliaryNoticeCheck && state != "Pending"
                && (_startupUpdateFlow || _backgroundStartupCheckFlow)
                && !IsServiceWindowBusy())
                UpdateWindow(StartupCheckTitle(label), StartupCheckMessage(label, state), -1);
        }

        private static string StartupCheckTitle(string label) => label switch
        {
            "检查启动器更新" => "检查启动器", "检查安装器更新" => "检查安装器",
            "检查 DSH 更新" => "检查 DSH", "检查插件更新" => "检查插件",
            "检查补丁升级" => "检查补丁", _ => "检查更新"
        };

        private string StartupCheckMessage(string label, string state)
        {
            if (state == "Failed") return "检查失败，请查看日志。";
            if (state == "Off" || state == "Skipped") return "本次已跳过检查。";
            if (state == "Checking") return label switch
            {
                "检查启动器更新" => "正在读取启动器版本。", "检查安装器更新" => "正在读取安装器版本。",
                "检查 DSH 更新" => "正在读取 DSH 版本。", "检查插件更新" => "正在读取插件版本。",
                "检查补丁升级" => "正在读取补丁版本。", _ => "正在读取更新版本。"
            };
            return label switch
            {
                "检查启动器更新" => _launcherUpdateUi.Activity == UpdateUiActivity.Available ? "发现启动器新版本。" : "启动器已是最新版本。",
                "检查 DSH 更新" => _dshUpdateUi.Activity == UpdateUiActivity.Available ? "发现 DSH 新版本。" : "DSH 已是最新版本。",
                "检查插件更新" => _pluginUpdateUi.Activity == UpdateUiActivity.Available ? "发现 " + _startupPluginUpdateCount + " 个插件更新。" : "插件已是最新版本。",
                "检查补丁升级" => _startupPatchUpdateCount > 0 ? "发现 " + _startupPatchUpdateCount + " 个补丁更新。" : "暂无可用补丁。",
                _ => "版本检查完成。"
            };
        }

        private void CompleteStartupBackgroundChecks()
        {
            if (_exiting || _launcherUpdateRestartPending || IsServiceWindowBusy()) return;
            int failed;
            lock (_startupCheckLock)
            {
                failed = 0;
                foreach (string label in _startupCheckFailures)
                {
                    if (label == "检查启动器更新" || label == "检查安装器更新" || label == "检查插件更新" || label == "检查补丁升级") failed++;
                }
            }
            int available = (_pluginUpdateUi.Activity == UpdateUiActivity.Available ? _startupPluginUpdateCount : 0)
                + (_installerUpdateUi.Activity == UpdateUiActivity.Available ? 1 : 0)
                + (_launcherUpdateUi.Activity == UpdateUiActivity.Available ? 1 : 0)
                + (String.Equals(_settings.PatchUpdateMode, "Check", StringComparison.OrdinalIgnoreCase) ? _startupPatchUpdateCount : 0);
            string detail = failed > 0 ? failed + " 项检查失败，请查看日志。"
                : available > 0 ? "发现 " + available + " 项可用更新。"
                : "更新检查已完成。";
            _infoWindow?.CompleteInfo(failed > 0 ? InfoOutcome.Warning : InfoOutcome.Success,
                failed > 0 ? "检查失败" : "检查完成", detail, false);
        }

        private void RunStartupCheck(string label, Action action, Func<string> failure = null, bool enabled = true,
            Func<string> completedDetail = null)
        {
            if (!enabled) { ReportStartupCheck(label, "Off", "更新策略已关闭", 0); return; }
            var clock = Stopwatch.StartNew();
            ReportStartupCheck(label, "Checking", label switch
            {
                "检查启动器更新" => "正在拉取版本清单",
                "检查安装器更新" => "正在读取安装器发布版本",
                "检查 DSH 更新" => "正在读取 DSH 发布版本",
                "检查插件更新" => "正在读取已安装插件与发布版本",
                "检查补丁升级" => "正在读取适用于当前版本的补丁清单",
                "检查公告" => "正在读取仓库公告",
                _ => null
            }, 0);
            try
            {
                action();
                string error = failure?.Invoke();
                ReportStartupCheck(label, String.IsNullOrWhiteSpace(error) ? "Completed" : "Failed",
                    error ?? completedDetail?.Invoke(), clock.ElapsedMilliseconds);
            }
            catch (Exception exception)
            {
                WriteLog("启动检查异常（" + label + "）：" + DescribeException(exception));
                ReportStartupCheck(label, "Failed", exception.Message, clock.ElapsedMilliseconds);
            }
        }

        private InstallerUpdatePackage ReadStartupInstallerRelease(bool reuseResult = true)
        {
            lock (_startupInstallerLock)
            {
                if (_startupInstallerChecked && reuseResult) return _startupInstallerPackage;
                // A due startup check must consult the source; the process-local result still deduplicates companion checks.
                _startupInstallerPackage = InstallerUpdateService.FetchLatestRelease(
                    _settings, out _startupInstallerError, forceRefresh: true);
                _startupInstallerChecked = true;
                return _startupInstallerPackage;
            }
        }

        private void RunPatchesWithStartupProgress()
            => RunStartupCheck("检查补丁升级", RunPatches, () => _startupPatchCheckError,
                !String.Equals(_settings.PatchUpdateMode, "Off", StringComparison.OrdinalIgnoreCase),
                () => _startupPatchCheckDetail);
        private string _startupPatchCheckError;
        private string _startupPatchCheckDetail;
        private int _startupPatchUpdateCount;
        private int _startupPluginUpdateCount;

        /// <summary>
        /// 1.6.1 补丁：按 settings.PatchUpdateMode 处理。
        ///   Install = 自动下载并安装（低风险直接装；脚本 / 替换程序文件这类高风险
        ///             先弹「高风险补丁」确认框，点了「仍要安装」才装）
        ///   Check   = 只检查，把结果留给更新页
        ///   Off     = 完全不联网
        /// 任何异常都只记日志，绝不影响启动器本身的更新流程。
        /// </summary>
        private void RunPatches()
        {
            string mode = String.IsNullOrWhiteSpace(_settings.PatchUpdateMode)
                ? "Check"
                : _settings.PatchUpdateMode.Trim();
            if (String.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                _startupPatchCheckError = null;
                _startupPatchCheckDetail = "无可用补丁";
                _startupPatchUpdateCount = 0;
                PatchCheckResult check = PatchApplyService.Check(
                    _settings,
                    true,
                    WriteLog);
                _startupPatchCheckError = check.Error;
                List<PatchFeedEntry> available = check.Available;
                _startupPatchUpdateCount = available?.Count ?? 0;
                if (available == null || available.Count == 0)
                {
                    return;
                }

                WriteLog("补丁：发现 " + available.Count + " 个适用补丁。");
                _startupPatchCheckDetail = "发现 " + available.Count + " 个适用补丁";
                if (!String.Equals(mode, "Install", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                int installed = 0;
                for (int index = 0; index < available.Count; index++)
                {
                    PatchFeedEntry entry = available[index];

                    // 高风险（脚本 / 替换程序文件）即使选了自动安装也不能闷头装：
                    // 先弹确认框，用户点了「仍要安装」才带 alreadyConfirmed=true 继续。
                    bool alreadyConfirmed = false;
                    if (entry.IsHighRisk)
                    {
                        if (!ConfirmHighRiskPatch(entry))
                        {
                            WriteLog("补丁：" + entry.Id
                                + " 属于高风险，你点了取消，已跳过安装。");
                            continue;
                        }

                        alreadyConfirmed = true;
                        WriteLog("补丁：" + entry.Id + " 属于高风险，你已确认仍要安装。");
                    }

                    PatchApplyResult result = PatchApplyService.Apply(
                        _settings,
                        entry,
                        alreadyConfirmed,
                        delegate(string text, double fraction)
                        {
                            UpdatePatchWindow(
                                "补丁 " + (index + 1).ToString() + "/" + available.Count.ToString() + " · "
                                    + (String.IsNullOrWhiteSpace(entry.Title) ? entry.Id : entry.Title),
                                text,
                                fraction * 100.0);
                        },
                        WriteLog);
                    if (result == null)
                    {
                        continue;
                    }

                    if (result.Applied)
                    {
                        installed++;
                        CompletePatchWindow(true, entry.Title, result.RestartRequired);
                        WriteLog("补丁：已安装 " + entry.Id
                            + (result.RestartRequired ? "（需重启启动器生效）" : String.Empty));
                    }
                    else if (result.NeedsConfirmation)
                    {
                        WriteLog("补丁：" + entry.Id + " 需要确认后才能安装。");
                    }
                    else
                    {
                        _startupPatchCheckError = result.Error ?? "补丁安装失败";
                        CompletePatchWindow(false, entry.Title + "：" + (result.Error ?? "未知错误"), false);
                        WriteLog("补丁：" + entry.Id + " 安装失败："
                            + (result.Error ?? "未知错误"));
                    }
                }
                _startupPatchCheckDetail = "已安装 " + installed + " / " + available.Count + " 个补丁";
            }
            catch (Exception exception)
            {
                _startupPatchCheckError = exception.Message;
                WriteLog("补丁：检查失败：" + DescribeException(exception));
            }
        }

        /// <summary>
        /// 高风险补丁确认框。更新跑在后台线程上，WinUI 窗必须回 UI 线程建：
        /// 用 DispatcherQueue.TryEnqueue + ManualResetEventSlim 等结果，
        /// 跟设置页 ConfirmVersionExemption 是同一套写法（绝不在 UI 线程上阻塞等待）。
        ///
        /// 用户关窗、超时、创建失败、异常统统按「取消」处理，
        /// 绝不把异常抛出去影响自动更新流程。
        /// </summary>
        private bool ConfirmHighRiskPatch(PatchFeedEntry entry)
        {
            bool confirmed = false;
            try
            {
                if (_dispatcherQueue == null)
                {
                    WriteLog("补丁：没有 UI 调度器，高风险确认按取消处理。");
                    return false;
                }

                // 更新流程都在后台线程；万一真站在 UI 线程上，阻塞等待会死锁，只能按取消。
                if (_dispatcherQueue.HasThreadAccess)
                {
                    WriteLog("补丁：高风险确认框不能在 UI 线程上等待，按取消处理。");
                    return false;
                }

                string message = BuildHighRiskPatchMessage(entry);
                // 刻意不用 using 包 gate：超时后用户要是才点按钮，
                // 已释放的 gate.Set() 会在 async void 里抛出来直接崩掉进程。
                ManualResetEventSlim gate = new ManualResetEventSlim(false);
                WinUIHighRiskPatchDialog dialog = null;
                if (!_dispatcherQueue.TryEnqueue(async delegate
                {
                    try
                    {
                        dialog = new WinUIHighRiskPatchDialog(message);
                        confirmed = await dialog.ShowAsync();
                    }
                    catch (Exception exception)
                    {
                        WriteLog("补丁：高风险确认框失败，按取消处理："
                            + DescribeException(exception));
                    }
                    finally
                    {
                        gate.Set();
                    }
                }))
                {
                    WriteLog("补丁：高风险确认框排不进 UI 线程，按取消处理。");
                    return false;
                }

                // 用户可能一直不点：等 5 分钟就按取消走，别把更新线程挂死。
                if (!gate.Wait(TimeSpan.FromMinutes(5)))
                {
                    WriteLog("补丁：" + entry.Id + " 高风险确认超时，按取消处理。");
                    // 超时就别再让那个窗挂着：排到 UI 线程关掉它（结果按取消）。
                    InvokeOnUi(delegate()
                    {
                        if (dialog != null)
                        {
                            dialog.ForceClose();
                        }
                    });
                    return false;
                }
            }
            catch (Exception exception)
            {
                WriteLog("补丁：高风险确认调度失败，按取消处理："
                    + DescribeException(exception));
                return false;
            }

            return confirmed;
        }

        /// <summary>拼确认框正文：补丁标题、类型、风险提示，最后问一句要不要装。</summary>
        private static string BuildHighRiskPatchMessage(PatchFeedEntry entry)
        {
            string title = entry.Title;
            if (String.IsNullOrWhiteSpace(title))
            {
                title = entry.Id;
            }

            if (String.IsNullOrWhiteSpace(title))
            {
                title = "未命名补丁";
            }

            string version = String.IsNullOrWhiteSpace(entry.Version)
                ? "未知"
                : entry.Version.Trim();

            return "补丁：" + title + "\n"
                + "类型：" + DescribePatchKind(entry.Kind) + "\n"
                + "版本：" + version + "\n\n"
                + "这个补丁会执行脚本或替换启动器程序文件，可能让启动器崩溃或丢数据。\n"
                + "确定要现在安装吗？";
        }

        /// <summary>补丁 kind 说人话。</summary>
        private static string DescribePatchKind(string kind)
        {
            if (String.Equals(kind, "script", StringComparison.OrdinalIgnoreCase))
            {
                return "脚本";
            }

            if (String.Equals(kind, "binary", StringComparison.OrdinalIgnoreCase))
            {
                return "程序文件";
            }

            if (String.Equals(kind, "page", StringComparison.OrdinalIgnoreCase))
            {
                return "页面";
            }

            if (String.Equals(kind, "resource", StringComparison.OrdinalIgnoreCase))
            {
                return "资源";
            }

            return String.IsNullOrWhiteSpace(kind) ? "未知" : kind.Trim();
        }

        private bool IsAutomaticUpdateCheckDue()
        {
            if (String.Equals(
                    _settings.LauncherUpdateMode,
                    "Off",
                StringComparison.OrdinalIgnoreCase)
                && String.Equals(_settings.InstallerUpdateMode, "Off", StringComparison.OrdinalIgnoreCase)
                && String.Equals(
                    _settings.DshUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase)
                && String.Equals(
                    _settings.PluginUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase)
                && String.Equals(
                    _settings.PatchUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 周期选"关闭"就彻底不自动检查。
            // 手动点「立即检查」照样管用 —— 关的是"自己偷偷去查",不是这个按钮。
            if (String.Equals(
                _settings.UpdateInterval,
                "Off",
                StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!_settings.LastUpdateCheckUtc.HasValue)
            {
                return true;
            }

            TimeSpan interval = _settings.UpdateInterval switch
            {
                "ThreeDays" => TimeSpan.FromDays(3),
                "SevenDays" => TimeSpan.FromDays(7),
                "OneMonth" => TimeSpan.FromDays(30),
                _ => TimeSpan.Zero
            };
            return DateTime.UtcNow - _settings.LastUpdateCheckUtc.Value
                >= interval;
        }

        /// <summary>
        /// 启动期强制更新:查到新版就下载、替换、重启自己。
        ///
        /// 三条硬约束:
        ///   1. 只重启启动器,DSH 服务(node)不动 —— 替换的是启动器目录,不碰 DSH
        ///   2. 重启后不弹浏览器(带 --no-browser)
        ///   3. 更新完成由重启后的实例推一条系统通知(带 --updated)
        /// </summary>
        private void RunLauncherUpdate(bool manual)
        {
            if (!manual
                && String.Equals(
                    _settings.LauncherUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            lock (_dshDataOperationLock)
            {
                if (_updateInProgress || _dshDataTransferInProgress) return;
                _updateInProgress = true;
            }

            try
            {
                WriteLog("=== 启动期自更新:开始 ===");
                UpdateLauncherUi(
                    UpdateUiActivity.Checking,
                    null,
                    "检测更新中",
                    -1,
                    true,
                    String.Empty);

                // 进度窗是"好看"的部分,不能让它把更新本身拖死。
                // 建不出来就照常更新,只是没进度条。
                ShowUpdateWindow(LauncherUpdateWindowTitle, "正在读取 Dafeiyu-GO 版本清单");
                WriteLog("信息窗口状态: "
                    + (_infoWindow != null && !IsServiceWindowBusy()
                        ? "已显示"
                        : "不可用,继续无窗更新"));

                string error;
                UpdateManifest manifest = UpdateSupport.FetchManifest(
                    _settings,
                    out error);
                if (manifest == null)
                {
                    UpdateLauncherUi(
                        UpdateUiActivity.Failed,
                        null,
                        "检查失败",
                        0,
                        false,
                        error);
                    WriteLog("启动期检查更新失败,跳过: " + error);
                    FinishUpdateWindow();
                    return;
                }

                WriteLog("版本清单: 远端 " + manifest.Version + " / 本机 " + Constants.Version
                    + " / 首选源 " + (manifest.Urls.Count > 0 ? manifest.Urls[0] : "-")
                    + " / 地区 " + RegionInfo.Reason);

                if (!UpdateSupport.IsNewer(manifest.Version, Constants.Version))
                {
                    UpdateLauncherUi(
                        UpdateUiActivity.UpToDate,
                        Constants.Version,
                        "已是新版本",
                        0,
                        false,
                        String.Empty);
                    WriteLog("已经是最新版 " + Constants.Version + ",无需更新");
                    if (manual && _settings.UpdateReminder)
                    {
                        ShowNotification(
                            "启动器已经是最新版 v" + Constants.Version + "。",
                            false, LauncherReminderKind.Update);
                    }
                    FinishUpdateWindow();
                    return;
                }

                bool install = String.Equals(
                    _settings.LauncherUpdateMode,
                    "Install",
                    StringComparison.OrdinalIgnoreCase);
                if (!install)
                {
                    UpdateLauncherUi(
                        UpdateUiActivity.Available,
                        manifest.Version,
                        "发现新版本",
                        0,
                        false,
                        String.Empty);
                    WriteLog("发现新版本 " + manifest.Version + ",仅检查模式");
                    if (LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.Update)
                        && !String.Equals(
                            _settings.LastNotifiedLauncherVersion,
                            manifest.Version,
                            StringComparison.Ordinal))
                    {
                        _settings.LastNotifiedLauncherVersion =
                            manifest.Version;
                        LauncherSettingsStore.Save(_settings);
                        ShowNotification(
                            "发现启动器新版本 v" + manifest.Version + "。",
                            false, LauncherReminderKind.Update);
                    }
                    FinishUpdateWindow();
                    return;
                }

                WriteLog("发现新版本 " + manifest.Version + "(本机 " + Constants.Version + "),开始自动更新");
                _updateDownloadStartedUtc = DateTime.UtcNow;
                UpdateLauncherUi(
                    UpdateUiActivity.Installing,
                    manifest.Version,
                    "准备下载",
                    -1,
                    true,
                    String.Empty);
                UpdateWindow(
                    LauncherUpdateWindowTitle,
                    "步骤 1/2 · Dafeiyu-GO",
                    0);

                string staging;
                string stageError;
                staging = UpdateSupport.PrepareStaging(
                    manifest,
                    _launcherDirectory,
                    delegate(long received, long total)
                    {
                        if (total <= 0)
                        {
                            return;
                        }

                        double percent = received * 65.0 / total;
                        string detail = "步骤 1/2 · Dafeiyu-GO "
                            + FormatBytes(received)
                            + "/"
                            + FormatBytes(total);
                        UpdateLauncherUi(
                            UpdateUiActivity.Installing,
                            manifest.Version,
                            "启动器下载中",
                            percent,
                            false,
                            detail);
                        UpdateWindow(LauncherUpdateWindowTitle, detail, percent);
                    },
                    out stageError,
                    _settings);

                if (staging == null)
                {
                    WriteLog("更新下载失败: " + stageError);
                    UpdateWindow("更新失败", stageError, 0);
                    Thread.Sleep(4000);
                    FinishUpdateWindow();
                    return;
                }

                // 先准备 Dafeiyu-GO，再处理安装器。安装器下载较慢时，用户能立刻看到
                // 主更新已经开始；安装器失败也不应阻断启动器替换。
                string installerWarning = PrepareInstallerCompanion(
                    manifest.Version,
                    false,
                    true);
                if (!String.IsNullOrWhiteSpace(installerWarning))
                {
                    WriteLog("安装器伴随更新: " + installerWarning);
                    ShowNotification(installerWarning, false, LauncherReminderKind.Update);
                }

                UpdateWindow(
                    LauncherUpdateWindowTitle,
                    "安装 Dafeiyu-GO 中 / 请不要关闭计算机",
                    100);

                // 让进度窗至少停留两秒。本地源或缓存命中时下载极快,
                // 不留时间的话用户根本看不到这个窗就重启了。
                Thread.Sleep(2000);

                // 交棒给替换脚本,然后退出自己
                UpdateSupport.ApplyUpdateAndExit(staging, _launcherDirectory, _infoWindow?.Session,
                    _dshWindow != null && !_dshWindow.IsClosed);
                _launcherUpdateRestartPending = true;
                InvokeOnUi(ExitApplication);
            }
            catch (Exception exception)
            {
                WriteLog("启动期更新出错: " + DescribeException(exception));
                FinishUpdateWindow();
            }
            finally
            {
                lock (_dshDataOperationLock)
                {
                    if (!_launcherUpdateRestartPending) _updateInProgress = false;
                }
                FinishUpdateWindow();
            }
        }

        /// <summary>
        /// 把异常说清楚。有些异常(例如 WinRT 抛的)Message 是空的,
        /// 只记 Message 会得到一行空白日志,排障时等于没写。
        /// </summary>
        private static string DescribeException(Exception exception, [CallerMemberName] string member = "",
            [CallerFilePath] string source = "", [CallerLineNumber] int line = 0)
        {
            if (exception == null)
            {
                return "(null)";
            }

            return LauncherLog.DescribeException("HRESULT=0x" + exception.HResult.ToString("X8"),
                exception, member, source, line);
        }

        private static string DescribeTransfer(
            long received,
            long total,
            DateTime startedUtc)
        {
            try
            {
                double elapsed = Math.Max(
                    0.2,
                    (DateTime.UtcNow - startedUtc).TotalSeconds);
                double speed = received / elapsed;
                return FormatSpeed(speed)
                    + " · "
                    + FormatBytes(received)
                    + "/"
                    + FormatBytes(total);
            }
            catch
            {
                return "下载中…";
            }
        }

        private static string FormatPublishedAt(DateTimeOffset? value)
        {
            return value.HasValue
                ? value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")
                : "发布时间未知";
        }

        private static string FormatSpeed(double bytesPerSecond)
        {
            return bytesPerSecond >= 1048576.0
                ? (bytesPerSecond / 1048576.0).ToString("0.0") + "MB/s"
                : (bytesPerSecond / 1024.0).ToString("0.0") + "KB/s";
        }

        private static string FormatBytes(long bytes)
        {
            return bytes >= 1048576
                ? (bytes / 1048576.0).ToString("0.0") + "MB"
                : (bytes / 1024.0).ToString("0.0") + "KB";
        }

        /// <summary>
        /// 尝试显示信息窗口（更新进度）。失败只记日志,不打断更新。
        ///
        /// 关键:WinUI 窗口必须在 UI 线程上创建。更新跑在后台线程,
        /// 直接 new 会拿到 RPC_E_WRONG_THREAD(0x8001010E)。
        /// 所以排到 DispatcherQueue 上执行,并等它做完再继续。
        /// </summary>
        private void ShowUpdateWindow(string stageTitle = "检查启动器", string stageDetail = "正在读取启动器版本。")
        {
            if (!LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.Update, progress: true)) return;
            if (ReportStartupInApplicationWindow(stageTitle, stageDetail)) return;
            try
            {
                if (IsServiceWindowBusy() && !_manualUpdateWindowRequested)
                {
                    WriteLog("信息窗口：服务提示正在占用，这次更新进度只写日志不显示。");
                    return;
                }

                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action showWindow = delegate()
                    {
                        try
                        {
                            InfoWindowClient window = EnsureInfoWindowOnUi();
                            window.SetReminderKind(LauncherReminderKind.Update);
                            window.Update(stageTitle, stageDetail, -1);
                        }
                        catch (Exception exception)
                        {
                            WriteLog("信息窗口创建失败(继续无窗更新): " + DescribeException(exception));
                            _infoWindow = null;
                        }
                        finally
                        {
                            completion.TrySetResult(true);
                        }
                    };

                    // Start() is already on the dispatcher thread. Queueing back
                    // to that thread and then waiting would freeze startup for
                    // the entire eight-second timeout.
                    if (_dispatcherQueue.HasThreadAccess) showWindow();
                    else InvokeOnUi(showWindow);

                    // 最多等 8 秒,别把更新流程拖住
                    completion.Task.Wait(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                WriteLog("信息窗口调度失败(继续无窗更新): " + DescribeException(exception));
                _infoWindow = null;
            }
        }

        /// <summary>
        /// 保证信息窗口存在（已关闭或正停在服务结果上就重建）。只能在 UI 线程调用。
        /// </summary>
        private InfoWindowClient EnsureInfoWindowOnUi(LauncherReminderKind kind = LauncherReminderKind.General, bool progress = true)
        {
            DeferActiveNotice();
            InfoWindowClient window = _infoWindow;
            if (window != null && window.IsClosed)
            {
                window = null;
                _infoWindow = null;
            }

            if (window == null)
            {
                window = new InfoWindowClient(_dispatcherQueue, WriteLog, kind, progress);
                _infoWindow = window;
                window.Show();
            }

            window.SetReminderKind(kind, progress);
            return window;
        }

        /// <summary>
        /// 服务启动 / 重启提示是不是正占着信息窗口。窗口已经关掉（结果展示完滑出）就自动让位。
        /// </summary>
        private bool IsServiceWindowBusy()
        {
            if (!_serviceWindowActive)
            {
                return false;
            }

            InfoWindowClient window = _infoWindow;
            if (window == null || window.IsClosed)
            {
                _serviceWindowActive = false;
                return false;
            }

            return true;
        }

        /// <summary>
        /// 拉起右下角信息窗口显示「正在启动 / 正在重启 DSH 服务」。
        /// 后台线程调用：窗口必须在 UI 线程建，排过去并等它建好（最多 8 秒）。
        /// </summary>
        private void ShowServiceWindow(bool restarting, string detail)
        {
            _serviceWindowRestarting = restarting;
            _serviceWindowActive = true;
            if (ReportStartupInApplicationWindow(restarting ? "正在重启 DSH" : "正在启动 DSH", detail)) return;
            try
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action showWindow = delegate()
                    {
                        try
                        {
                            InfoWindowClient window = EnsureInfoWindowOnUi();
                            window.SetReminderKind(LauncherReminderKind.Service);
                            window.ShowServiceWorking(restarting, detail);
                        }
                        catch (Exception exception)
                        {
                            WriteLog("服务提示信息窗口创建失败(继续启动): " + DescribeException(exception));
                            _infoWindow = null;
                        }
                        finally
                        {
                            completion.TrySetResult(true);
                        }
                    };

                    if (_dispatcherQueue.HasThreadAccess) showWindow();
                    else InvokeOnUi(showWindow);

                    completion.Task.Wait(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                WriteLog("服务提示信息窗口调度失败(继续启动): " + DescribeException(exception));
            }
        }

        /// <summary>服务启动 / 重启过程中刷信息窗口那行描述。</summary>
        private void UpdateServiceWindow(string detail)
        {
            if (ReportStartupInApplicationWindow("正在启动 DSH", detail)) return;
            if (!_serviceWindowActive || String.IsNullOrWhiteSpace(detail))
            {
                return;
            }

            try
            {
                InfoWindowClient window = _infoWindow;
                if (window == null || window.IsClosed)
                {
                    return;
                }

                window.UpdateServiceDetail(detail);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 服务启动 / 重启收尾：绿勾 / 红叉 + 结论描述，信息窗口 3 秒后自己向右滑出。
        /// 失败原因只放一行，不把整段日志糊上去。
        /// </summary>
        private void FinishServiceWindow(bool success, string detail)
        {
            if (ReportStartupInApplicationWindow(success ? "DSH 服务已就绪" : "DSH 启动失败", detail, !success))
            {
                _serviceWindowActive = false;
                return;
            }
            if (!_serviceWindowActive)
            {
                return;
            }

            try
            {
                InfoWindowClient window = _infoWindow;
                if (window == null || window.IsClosed)
                {
                    _serviceWindowActive = false;
                    return;
                }

                window.CompleteService(success, _serviceWindowRestarting, detail);
                // 结果窗仍会展示数秒，但服务操作已经结束，不应继续阻塞后续更新窗请求。
                _serviceWindowActive = false;
            }
            catch (Exception exception)
            {
                WriteLog("服务提示信息窗口收尾失败: " + DescribeException(exception));
            }
        }

        /// <summary>
        /// DSH 服务异常退出：跟前台有没有在操作服务无关，随时可能发生 ——
        /// 拉起右下角信息窗口显示黄色感叹号 + 退出原因，3 秒后自己向右滑出。
        /// </summary>
        private void WarnServiceWindow(string title, string detail)
        {
            _serviceWindowActive = true;
            _serviceWindowRestarting = false;
            try
            {
                InvokeOnUi(delegate()
                {
                    try
                    {
                        InfoWindowClient window = EnsureInfoWindowOnUi(LauncherReminderKind.Service, progress: false);
                        window.Show();
                        window.CompleteServiceWarning(title, detail);
                    }
                    catch (Exception exception)
                    {
                        WriteLog("服务异常退出信息窗口失败: " + DescribeException(exception));
                    }
                });
            }
            catch (Exception exception)
            {
                WriteLog("服务异常退出信息窗口调度失败: " + DescribeException(exception));
            }
        }

        /// <summary>
        /// 服务进程还认得出来的时候，把退出原因压成一行；认不出来就给一句人话。
        /// </summary>
        private string DescribeUnexpectedExit()
        {
            try
            {
                Process service = _service;
                if (service != null)
                {
                    if (service.HasExited)
                    {
                        int exitCode = service.ExitCode;
                        List<string> output = SnapshotServiceStartupOutput();
                        string cause = DescribeDshStartupCause(output, null);
                        if (String.Equals(cause, "DSH 启动未完成，服务尚未就绪。请查看启动器日志了解详细原因。", StringComparison.Ordinal))
                            cause = "DSH 服务进程已退出，请查看启动器日志了解详细原因。";
                        WriteLog("Unexpected DSH process exit code " + exitCode.ToString()
                            + "; user-facing cause: " + cause
                            + "; diagnostic output: " + FindRelevantServiceDiagnostic(output));
                        return cause;
                    }

                    return "进程还在 但端口探测不到响应";
                }
            }
            catch (Exception exception)
            {
                return "退出原因读取失败：" + ShortenServiceMessage(exception.Message);
            }

            return "DSH 服务进程已不在运行";
        }

        /// <summary>把信息窗口那行描述压成一行：失败原因可能是一整句带日志路径的话。</summary>
        private static string ShortenServiceMessage(string message)
        {
            if (String.IsNullOrWhiteSpace(message))
            {
                return "请查看启动器日志";
            }

            string[] lines = message.Split(
                new char[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            string first = lines.Length > 0 ? lines[0].Trim() : message.Trim();
            if (String.IsNullOrEmpty(first))
            {
                first = message.Trim();
            }

            if (first.Length > 60)
            {
                first = first.Substring(0, 60) + "…";
            }

            return first;
        }

        /// <summary>安全地刷信息窗口:窗口不存在、或正被服务提示占用,就什么也不做。</summary>
        private void UpdateWindow(string title, string detail, double percent,
            LauncherReminderKind kind = LauncherReminderKind.Update)
        {
            if (!LauncherReminderPolicy.Allows(_settings, kind, progress: true)) return;
            if (ReportStartupInApplicationWindow(title, detail)) return;
            try
            {
                if (IsServiceWindowBusy())
                {
                    return;
                }

                if (_infoWindow != null)
                {
                    _infoWindow.SetReminderKind(kind);
                    _infoWindow.Update(title, detail, percent);
                }
            }
            catch
            {
            }
        }

        private void FinishUpdateWindow()
        {
            if (_updateInProgress || _dshUpdateInProgress || _installerUpdateInProgress != 0 || _pluginUpdateInProgress != 0
                || _startupUpdateFlow || _backgroundStartupCheckFlow || _launcherUpdateRestartPending) return;
            if (IsServiceWindowBusy())
            {
                // 信息窗口被服务提示接管了：等它自己滑出，别当场关掉把结果吞了。
                return;
            }

            if (_infoWindow != null)
            {
                _infoWindow.Close();
                _infoWindow = null;
            }
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private void TrayContextMenuRequested()
        {
            _trayMenu.SetRunning(_serviceRunning);
            _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
            _trayMenu.ShowAtCursor();
            if ((DateTime.UtcNow - _lastMenuRefreshUtc).TotalSeconds >= 5.0)
            {
                _lastMenuRefreshUtc = DateTime.UtcNow;
                RefreshBalanceAsync();
            }
        }

        private void TrayDoubleClick()
        {
            OpenServicePage();
        }

        /// <summary>
        /// 「检查更新」。检查、下载解压都在后台线程做,替换交给独立脚本:
        /// 正在运行的程序没法覆盖自己的 exe,必须退出后由外部脚本换文件。
        /// </summary>
        private void UpdateItemClick()
        {
            _manualUpdateWindowRequested = true;
            try
            {
                UpdateItemClickCore();
            }
            finally
            {
                _manualUpdateWindowRequested = false;
            }
        }

        private void UpdateItemClickCore()
        {
            if (_updateInProgress)
            {
                ShowNotification("正在更新,请稍候…", false, LauncherReminderKind.Update);
                return;
            }

            bool hasUpdate = !string.IsNullOrEmpty(_availableUpdateVersion);
            bool installWhenAvailable = String.Equals(
                _settings.LauncherUpdateMode,
                "Install",
                StringComparison.OrdinalIgnoreCase);
            if (hasUpdate && !installWhenAvailable)
            {
                if (_settings.UpdateReminder)
                {
                    ShowNotification(
                        "发现启动器新版本 v"
                        + _availableUpdateVersion
                        + "。",
                        false, LauncherReminderKind.Update);
                }

                return;
            }

            if (hasUpdate)
            {
                WinFormsDialogResult answer = WinFormsMessageBox.Show(
                    "发现新版本 v" + _availableUpdateVersion + "(当前 v" + Constants.Version + ")。\r\n\r\n"
                    + "现在更新吗?启动器会短暂重启,DSH 服务不受影响。",
                    Constants.Title,
                    WinFormsMessageBoxButtons.OKCancel,
                    WinFormsMessageBoxIcon.Question);
                if (answer != WinFormsDialogResult.OK)
                {
                    return;
                }
            }

            lock (_dshDataOperationLock)
            {
                if (_updateInProgress || _dshDataTransferInProgress) return;
                _updateInProgress = true;
            }
            _trayIcon.UpdateTip(Constants.Title + " 正在检查更新…");
            // 手动点击“检查更新”必须显示右下角进度窗；安装模式只决定发现新版本后的行为。
            ShowUpdateWindow(LauncherUpdateWindowTitle, "正在读取 Dafeiyu-GO 版本清单");
            UpdateWindow(LauncherUpdateWindowTitle, "正在读取 Dafeiyu-GO 版本清单", -1);

            Thread worker = new Thread(delegate()
            {
                try
                {
                    if (!hasUpdate)
                    {
                        CheckForUpdate(silent: false);
                    }

                    if (string.IsNullOrEmpty(_availableUpdateVersion)) return;
                    if (!installWhenAvailable)
                    {
                        if (_settings.UpdateReminder)
                            ShowNotification("发现启动器新版本 v" + _availableUpdateVersion + "。", false, LauncherReminderKind.Update);
                        return;
                    }

                    InstallUpdate();
                }
                catch (Exception exception)
                {
                    WriteLog("手动更新失败: " + DescribeException(exception));
                    UpdateLauncherUi(UpdateUiActivity.Failed, _availableUpdateVersion,
                        "更新失败", 0, false, exception.Message);
                    ShowNotification("更新失败:" + exception.Message, true, LauncherReminderKind.Update);
                }
                finally
                {
                    if (!_launcherUpdateRestartPending) _updateInProgress = false;
                    InvokeOnUi(delegate()
                    {
                        FinishUpdateWindow();
                        if (!_launcherUpdateRestartPending)
                            _trayIcon.UpdateTip(Constants.Title + " 正在运行");
                    });
                }
            });
            worker.IsBackground = true;
            worker.Name = "DeepSeekHarnessUpdate";
            worker.Start();
        }

        /// <summary>查一次远端版本。整个过程安静进行,不打扰用户。</summary>
        private void CheckForUpdate(bool silent)
        {
            string error;
            UpdateManifest manifest = UpdateSupport.FetchManifest(
                _settings,
                out error);
            if (manifest == null)
            {
                WriteLog("检查更新失败: " + error);
                if (!silent)
                {
                    InvokeOnUi(delegate()
                    {
                        ShowNotification("检查更新失败:" + error, true, LauncherReminderKind.Update);
                    });
                }

                return;
            }

            WriteLog("远端版本 " + manifest.Version + ",本机 " + Constants.Version);
            if (!UpdateSupport.IsNewer(manifest.Version, Constants.Version))
            {
                _availableUpdateVersion = null;
                InvokeOnUi(delegate()
                {
                    _trayMenu.SetUpdateState(null);
                    if (!silent)
                    {
                        ShowNotification("已经是最新版 v" + Constants.Version + "。", false, LauncherReminderKind.Update);
                    }
                });
                return;
            }

            // 自更新是静默的:查到新版直接进下载流程,不弹"托盘菜单可更新"那种提示
            _availableUpdateVersion = manifest.Version;
            _pendingManifest = manifest;
            WriteLog("发现新版本 " + manifest.Version + ",进入静默更新流程");
        }

        private void InstallUpdate()
        {
            string staging;
            string error;
            _updateDownloadStartedUtc = DateTime.UtcNow;
            // 这里刻意不再弹「正在更新到 vX…」的气泡：右下角已经有进度小窗了，
            // 两个一起冒出来是重复的。更新完成的通知由重启后的实例推（见 Start()）。

            UpdateWindow(LauncherUpdateWindowTitle, "步骤 1/2 · Dafeiyu-GO", 0);

            staging = UpdateSupport.PrepareStaging(
                _pendingManifest,
                _launcherDirectory,
                delegate(long received, long total)
                {
                    if (total <= 0)
                    {
                        return;
                    }

                    int percent = (int)(received * 65.0 / total);
                    UpdateLauncherUi(
                        UpdateUiActivity.Installing,
                        _availableUpdateVersion,
                        "启动器下载中",
                        percent,
                        false,
                        DescribeTransfer(
                            received,
                            total,
                            _updateDownloadStartedUtc));
                    _trayIcon.UpdateTip(
                        Constants.Title + " 正在下载更新 " + percent.ToString() + "%");
                    if (_infoWindow != null)
                    {
                        UpdateWindow(
                            LauncherUpdateWindowTitle,
                            "步骤 1/2 · Dafeiyu-GO "
                                + FormatBytes(received)
                                + "/"
                                + FormatBytes(total),
                            percent);
                    }
                },
                out error,
                _settings);

            if (staging == null)
            {
                _updateInProgress = false;
                UpdateLauncherUi(
                    UpdateUiActivity.Failed,
                    _availableUpdateVersion,
                    "更新失败",
                    0,
                    false,
                    error);
                WriteLog("下载更新失败: " + error);
                InvokeOnUi(delegate()
                {
                    _trayIcon.UpdateTip(Constants.Title + " 正在运行");
                    ShowNotification("更新失败:" + error, true, LauncherReminderKind.Update);
                });
                return;
            }

            // 同上：安装器这条线出问题只警告，不挡启动器自更新。
            string installerWarning = PrepareInstallerCompanion(
                _pendingManifest.Version,
                false,
                true);
            if (!String.IsNullOrWhiteSpace(installerWarning))
            {
                WriteLog("安装器伴随更新: " + installerWarning);
                InvokeOnUi(delegate()
                {
                    ShowNotification(installerWarning, false, LauncherReminderKind.Update);
                });
            }

            WriteLog("更新包已解压到 " + staging + ",准备替换");
            UpdateLauncherUi(
                UpdateUiActivity.Installing,
                _availableUpdateVersion,
                "安装中",
                100,
                false,
                "请不要关闭软件");
            if (_infoWindow != null)
            {
                UpdateWindow(
                    LauncherUpdateWindowTitle,
                    "安装 Dafeiyu-GO 中 / 请不要关闭计算机",
                    100);
            }

            Thread.Sleep(800);
            UpdateSupport.ApplyUpdateAndExit(staging, _launcherDirectory, _infoWindow?.Session,
                _dshWindow != null && !_dshWindow.IsClosed);
            _launcherUpdateRestartPending = true;
            InvokeOnUi(ExitApplication);
        }

        /// <summary>
        /// 安装器伴随更新。
        ///
        /// 返回 null = 已处理完（更新成功、本来就不需要更新，或版本未知时已跳过）；
        /// 返回非空字符串 = 给用户看的警告。
        ///
        /// **任何情况下都不再阻断启动器更新**：安装器和启动器是两条独立发布线，
        /// 只推其中一个包是合法状态，版本号不同也不该卡住另一侧。
        /// </summary>
        private string PrepareInstallerCompanion(
            string launcherTargetVersion,
            bool forceRepair,
            bool launcherUpdateFlow = false)
        {
            if (!forceRepair && !String.Equals(_settings.InstallerUpdateMode, "Install", StringComparison.OrdinalIgnoreCase))
                return null;
            return RunInstallerUpdate(false, true, forceRepair, launcherUpdateFlow);
        }

        private void RepairInstallerFromSettings() => StartInstallerUpdateThread(true, true);

        private void StartInstallerUpdateThread(bool install, bool forceRepair)
        {
            Thread worker = new Thread(() => RunInstallerUpdate(true, install, forceRepair))
            { IsBackground = true, Name = "InstallerUpdate" };
            worker.Start();
        }

        private string RunInstallerUpdate(bool manual, bool install, bool forceRepair = false,
            bool launcherUpdateFlow = false)
        {
            if (!manual && String.Equals(_settings.InstallerUpdateMode, "Off", StringComparison.OrdinalIgnoreCase)) return null;
            lock (_dshDataOperationLock)
            {
                if (_dshDataTransferInProgress) return "数据传输正在进行，请完成后再检查或更新安装器。";
                if (Interlocked.CompareExchange(ref _installerUpdateInProgress, 1, 0) != 0) return null;
            }
            string windowTitle = launcherUpdateFlow ? LauncherUpdateWindowTitle : null;
            try
            {
                if (manual) ShowUpdateWindow("检查安装器", "正在读取安装器发布版本。");
                UpdateInstallerUi(UpdateUiActivity.Checking, "", "正在检查安装器", -1, true, "", windowTitle);
                string localVersion = InstallerVersionReader.TryRead(_root, out string localSource);
                WriteLog("本机安装器版本: " + (localVersion ?? "未知") + "，来源: " + (localSource ?? "没有记录"));
                InstallerUpdatePackage package = ReadStartupInstallerRelease(reuseResult: !manual);
                if (package == null || !String.IsNullOrWhiteSpace(_startupInstallerError))
                    throw new InvalidOperationException(_startupInstallerError ?? "安装器发布信息读取失败。");
                InstallerUpdateAction action = InstallerVersionPolicy.Decide(localVersion, package.Version, InstallerVersionReader.FilesPresent(_root));
                string judgement = InstallerVersionPolicy.Describe(action, localVersion, package.Version, forceRepair);
                WriteLog("安装器判定: " + judgement);
                if (!forceRepair && !InstallerVersionPolicy.NeedsDownload(action, false))
                {
                    UpdateInstallerUi(action == InstallerUpdateAction.UnknownLocal ? UpdateUiActivity.Failed : UpdateUiActivity.UpToDate,
                        package.Version, "检查完成", 100, false, judgement, windowTitle);
                    return action == InstallerUpdateAction.UnknownLocal ? judgement : null;
                }
                if (!install)
                {
                    UpdateInstallerUi(UpdateUiActivity.Available, package.Version, "发现新版本", 0, false, judgement, windowTitle);
                    if (LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.Update) && _settings.LastNotifiedInstallerVersion != package.Version)
                    {
                        _settings.LastNotifiedInstallerVersion = package.Version;
                        LauncherSettingsStore.Save(_settings);
                        ShowNotification("发现安装器新版本 v" + package.Version + "。", false, LauncherReminderKind.Update);
                    }
                    return null;
                }
                if (!InstallerUpdateService.IsValidSha256(package.Sha256))
                    throw new InvalidOperationException("安装器 " + package.Version + " 缺少 SHA-256 校验值，无法安装。");
                UpdateInstallerUi(UpdateUiActivity.Installing, package.Version, "正在下载安装器", -1, true, "", windowTitle);
                if (!InstallerUpdateService.PrepareAndApplyDetailed(package, _root, info =>
                {
                    double percent = info.Percent;
                    string detail = info.Describe();
                    if (launcherUpdateFlow) detail = "步骤 2/2 · 安装器 " + detail;
                    UpdateInstallerUi(UpdateUiActivity.Installing, package.Version, "正在下载安装器", percent, percent < 0, detail, windowTitle);
                }, state =>
                {
                    string display = state.StartsWith("下载失败，等待 ", StringComparison.Ordinal)
                        ? "安装器" + state
                        : state.StartsWith("正在重试下载", StringComparison.Ordinal)
                            ? "正在重新下载安装器。"
                            : state;
                    if (launcherUpdateFlow) display = "步骤 2/2 · 安装器 " + display;
                    UpdateInstallerUi(UpdateUiActivity.Installing, package.Version, display, -1, true, state, windowTitle);
                }, out string error, _settings)) throw new InvalidOperationException(error ?? "安装器替换失败。");
                InstallerRegistration.SynchronizeInstallerVersion(package.Version, _root);
                UpdateInstallerUi(UpdateUiActivity.Completed, package.Version, "安装器已更新", 100, false, "安装器和卸载器已替换", windowTitle);
                WriteLog("安装器与卸载器已更新到 v" + package.Version);
                return null;
            }
            catch (Exception exception)
            {
                WriteLog("安装器更新失败: " + DescribeException(exception));
                UpdateInstallerUi(UpdateUiActivity.Failed, "", "安装器检查或更新失败", 0, false, exception.Message, windowTitle);
                return exception.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _installerUpdateInProgress, 0);
                if (manual && !_updateInProgress && !_dshUpdateInProgress && _pluginUpdateInProgress == 0
                    && !_startupUpdateFlow && !_backgroundStartupCheckFlow) FinishUpdateWindow();
                PublishUpdateState();
            }
        }

        private void UpdateInstallerUi(UpdateUiActivity activity, string version, string text, double progress, bool indeterminate, string detail,
            string windowTitle = null, bool publishWindow = true)
        {
            _installerUpdateUi = new UpdateUiSnapshot
            { Activity = activity, Version = version ?? "", ProgressText = text, Progress = progress,
                IsIndeterminate = indeterminate, Detail = detail ?? "" };
            string windowText = activity == UpdateUiActivity.Installing && !String.IsNullOrWhiteSpace(detail)
                ? detail : text;
            if (windowTitle != null && !windowText.StartsWith("步骤 2/2", StringComparison.Ordinal))
                windowText = "步骤 2/2 · 安装器 " + windowText;
            double windowProgress = windowTitle != null && progress >= 0 ? 65 + progress * 0.3 : progress;
            if (publishWindow && !IsServiceWindowBusy()) UpdateWindow(windowTitle ?? (activity == UpdateUiActivity.Installing ? "更新安装器" : "检查安装器"), windowText, windowProgress);
            PublishUpdateState();
        }

        private void BalanceItemClick()
        {
            ShowSettings("Api");
        }

        private void SettingsItemClick()
        {
            ShowSettings("General");
        }

        private bool _migrationShowing;

        private void OpenRequestedPage()
        {
            if (!_settings.FinalMigrationWelcomeSeen) OpenMigration(true);
            else OpenServicePage();
        }

        internal async void OpenMigration(bool openPageAfterDismiss = false)
        {
            if (_exiting) return;
            if (_migrationShowing) { _settingsWindow?.Activate(); return; }
            _migrationShowing = true;
            try
            {
                ShowSettings("Home");
                bool resume = await Program.ShowMigrationWhenReadyAsync(_settingsWindow);
                if (resume && openPageAfterDismiss && !_exiting) OpenServicePage();
            }
            catch (Exception error)
            {
                WriteLog("打开迁移引导失败：" + error.GetType().Name);
                ShowNotification("请在设置首页重新打开迁移引导。", true);
            }
            finally { _migrationShowing = false; }
        }

        private void ShowSettings(string pageTag)
        {
            if (_settingsWindow == null)
            {
                SettingsWindowHost host = new SettingsWindowHost
                {
                    Settings = _settings,
                    GetNoticePresence = () => _noticePresence,
                    GetServiceUrl = CurrentServiceEntry,
                    GetDeepSeekBalance = () => _lastBalanceText,
                    SetPresencePollingEnabled = SetSettingsPresencePolling,
                    NoticeSettingsChanged = NoticeSettingsChanged,
                    RemindersChanged = ApplyReminderSettings,
                    ExecuteNotificationAction = ExecuteHomeNotificationAction,
                    DeveloperIdentityActivated = () => { _developerIdentityActive = true; RefreshDeveloperFeedbackNotifications(); },
                    DeveloperCredentialsChanged = RefreshDeveloperFeedbackNotifications,
                    PatchProgress = delegate(string title, string detail, double percent)
                    {
                        UpdatePatchWindow(title, detail, percent);
                    },
                    PatchCompleted = delegate(bool success, string detail, bool restartRequired)
                    {
                        CompletePatchWindow(success, detail, restartRequired);
                    },
                    GetServiceStatus = delegate
                    {
                        if (_startupInProgress || _startupUpdateFlow) return "正在启动";
                        return _serviceRunning
                            ? "正在运行 · 端口 " + _port.ToString()
                            : "已停止";
                    },
                    IsDshDataInUse = IsDshDataInUse,
                    TryBeginDshDataTransfer = TryBeginDshDataTransfer,
                    EndDshDataTransfer = () => { lock (_dshDataOperationLock) _dshDataTransferInProgress = false; },
                    RestartService = RestartItemClick,
                    StopService = delegate { StopService(); },
                    RecheckEnvironment = RecheckEnvironmentFromSettings,
                    CheckLauncherUpdate = CheckLauncherUpdateForSettings,
                    InstallLauncherUpdate = InstallLauncherUpdateForSettings,
                    CheckInstallerUpdate = () => StartInstallerUpdateThread(false, false),
                    InstallInstallerUpdate = () => StartInstallerUpdateThread(true, false),
                    CheckDshUpdate = CheckDshUpdateForSettings,
                    InstallDshUpdate = InstallDshUpdateForSettings,
                    LoadDshVersions = LoadDshVersionsForSettings,
                    InstallDshVersion = InstallDshVersionForSettings,
                    RollbackDshToStable = RollbackDshToStableForSettings,
                    SetDshChannel = delegate(string channel)
                    {
                        InvokeOnUi(() => _settingsWindow?.SetDshChannelFromHost(channel));
                    },
                    SetDshUpdateMode = delegate(string mode)
                    {
                        InvokeOnUi(() => _settingsWindow?.SetDshUpdateModeFromHost(mode));
                    },
                    DshVersionOperationRejected = delegate(string message)
                    {
                        InvokeOnUi(() => _settingsWindow?.RejectDshVersionOperation(message));
                    },
                    CheckPluginUpdates = CheckPluginUpdatesForSettings,
                    InstallPluginUpdates = InstallAllPluginUpdatesForSettings,
                    InstallPluginUpdate = InstallPluginUpdateForSettings,
                    GetLauncherUpdateState = delegate { return _launcherUpdateUi; },
                    GetDshUpdateState = delegate { return _dshUpdateUi; },
                    GetInstallerUpdateState = delegate { return _installerUpdateUi; },
                    GetPluginUpdateState = delegate { return _pluginUpdateUi; },
                    ApplyApiKey = ApplyApiKeyFromSettings,
                    RefreshBalance = RefreshBalanceAsync,
                    SynchronizeInstallerPaths = SynchronizeInstallerPaths,
                    RepairInstaller = RepairInstallerFromSettings,
                    GetInstallerVersion = delegate
                    {
                        string versionSource;
                        return InstallerVersionReader.TryRead(_root, out versionSource);
                    },
                    Log = WriteLog
                };
                _settingsHost = host;
                _settingsWindow = new SettingsWindow(
                    _trayIcon.WindowHandle,
                    host);
                _settingsWindow.Destroyed += delegate
                {
                    _settingsWindow = null;
                    _settingsHost = null;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(750).ConfigureAwait(false);
                        LauncherMemoryCleanup.Trim(WriteLog);
                    });
                };
            }

            _settingsWindow.ShowWindow(pageTag);
        }

        private void ApplyApiKeyFromSettings(string apiKey)
        {
            _apiKey = apiKey ?? String.Empty;
            _lastBalanceText = null;
            _settingsHost?.RaiseBalanceChanged();
            _lastBalanceUpdatedUtc = DateTime.MinValue;
            _balanceAlertTracker.Reset();
            if (String.IsNullOrEmpty(_apiKey))
            {
                SetBalanceUnconfigured();
            }
            else
            {
                SetBalanceLoading();
                RefreshBalanceAsync();
            }
        }

        private void RunDshUpdate(
            bool manual,
            bool forceInstall = false,
            DshUpdatePackage selectedPackage = null,
            string channelOverride = null,
            bool changingVersion = false,
            bool disableAutomaticUpdates = false,
            string channelAfterInstall = null,
            bool operationLockAlreadyAcquired = false)
        {
            if (!manual
                && String.Equals(
                    _settings.DshUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool blockedByOperation = false;
            if (!operationLockAlreadyAcquired)
            {
                lock (_dshDataOperationLock)
                {
                    if (_dshUpdateInProgress) return;
                    blockedByOperation = _dshDataTransferInProgress || _startupInProgress || _startupUpdateFlow || _exiting;
                    if (!blockedByOperation) _dshUpdateInProgress = true;
                }
            }
            if (blockedByOperation)
            {
                if (changingVersion)
                {
                    UpdateDshUi(
                        UpdateUiActivity.Failed,
                        selectedPackage == null ? null : selectedPackage.Version,
                        "版本更换未开始",
                        0,
                        false,
                        "DSH 数据传输或启动正在进行，请完成后再应用版本。自动更新设置未更改。");
                }
                return;
            }

            string packagePath = null;
            string latest = selectedPackage == null ? null : selectedPackage.Version;
            try
            {
                // Confirmation turns off automatic updates even if a later install fails.
                if (disableAutomaticUpdates)
                {
                    _settings.DshUpdateMode = "Off";
                    LauncherSettingsStore.Save(_settings);
                    _settingsHost?.SetDshUpdateMode("Off");
                    WriteLog("DSH automatic updates disabled for manual version selection.");
                }

                UpdateDshUi(
                    UpdateUiActivity.Checking,
                    latest,
                    changingVersion ? "正在更换 DSH 版本" : "检测更新中",
                    -1,
                    true,
                    String.Empty);
                if (changingVersion)
                {
                    ShowUpdateWindow("正在更换 DSH 版本", "正在读取目标版本信息…");
                    UpdateWindow("正在更换 DSH 版本", "正在读取目标版本信息…", -1);
                }
                string error;
                DshUpdatePackage package = selectedPackage;
                if (package == null)
                {
                    package = String.IsNullOrWhiteSpace(channelOverride)
                        ? DshUpdateService.FetchLatestPackage(_settings, out error)
                        : DshUpdateService.FetchLatestPackageForChannel(
                            _settings,
                            channelOverride,
                            out error,
                            requireExactChannel: changingVersion);
                }
                else
                {
                    error = null;
                }
                if (package == null
                    || String.IsNullOrWhiteSpace(package.Version))
                {
                    UpdateDshUi(
                        UpdateUiActivity.Failed,
                        null,
                        changingVersion ? "读取目标版本失败" : "检查失败",
                        0,
                        false,
                        error);
                    if (changingVersion)
                        UpdateWindow("更换 DSH 版本失败", error ?? "未找到目标版本。", 0);
                    WriteLog("DSH 版本检查失败: " + error);
                    if (manual && _settings.UpdateReminder)
                    {
                        ShowNotification(error, true, LauncherReminderKind.Update);
                    }

                    return;
                }

                latest = package.Version;
                string installed = DshUpdateService.GetInstalledVersion(
                    _settings.DshRoot);
                DateTimeOffset? installedPublishedAt =
                    DshUpdateService.GetPublishedAt(package, installed);
                WriteLog(
                    "DSH 更新检查: 远端 "
                    + latest
                    + " / "
                    + FormatPublishedAt(package.PublishedAt)
                    + ", 本机 "
                    + (String.IsNullOrWhiteSpace(installed)
                        ? "(未安装)"
                        : installed)
                    + " / "
                    + FormatPublishedAt(installedPublishedAt));
                // An explicit install also repairs a same-version package whose
                // package.json survived an incomplete dependency installation.
                if (!DshUpdateService.ShouldInstall(package, installed, forceInstall, changingVersion))
                {
                    UpdateDshUi(
                        UpdateUiActivity.UpToDate,
                        installed,
                        "已是新版本",
                        0,
                        false,
                        String.Empty);
                    WriteLog("DSH 已经是最新版 " + installed);
                    if (manual && _settings.UpdateReminder)
                    {
                        ShowNotification(
                            "DSH 已经是最新版"
                            + (String.IsNullOrEmpty(installed)
                                ? "。"
                                : " v" + installed + "。"),
                            false, LauncherReminderKind.Update);
                    }

                    return;
                }

                bool install = changingVersion || forceInstall || String.Equals(
                    _settings.DshUpdateMode,
                    "Install",
                    StringComparison.OrdinalIgnoreCase);
                if (!install)
                {
                    UpdateDshUi(
                        UpdateUiActivity.Available,
                        latest,
                        "发现新版本",
                        0,
                        false,
                        String.Empty);
                    if (LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.Update)
                        && !String.Equals(
                            _settings.LastNotifiedDshVersion,
                            latest,
                            StringComparison.Ordinal))
                    {
                        _settings.LastNotifiedDshVersion = latest;
                        LauncherSettingsStore.Save(_settings);
                        ShowNotification(
                            "发现 DSH 新版本 v" + latest + "。",
                            false, LauncherReminderKind.Update);
                    }

                    return;
                }

                WriteLog(
                    (changingVersion ? "开始更换 DSH 版本 " : "开始安装 DSH 更新 ")
                    + installed
                    + " -> "
                    + latest);
                UpdateDshUi(
                    UpdateUiActivity.Installing,
                    latest,
                    "初始化更新引擎…",
                    -1,
                    true,
                    String.Empty);
                ShowUpdateWindow(
                    changingVersion ? "正在更换版本" : "正在更新 DSH",
                    "初始化更新引擎…");
                UpdateWindow(
                    changingVersion ? "正在更换版本" : "正在更新 DSH",
                    "初始化更新引擎…",
                    -1);

                string downloadError;
                bool preparingDependencies = false;
                bool downloaded = DshUpdateService.PreparePackage(
                    package,
                    _settings.NodePath,
                    _settings,
                    delegate(string text, double packagePercent)
                    {
                        bool indeterminate = packagePercent < 0;
                        // Keep a larger range for extraction and cleanup, measured in local logs.
                        if (text != null && (text.StartsWith("正在准备 DSH", StringComparison.Ordinal)
                            || text.StartsWith("准备依赖", StringComparison.Ordinal))) preparingDependencies = true;
                        double percent = DafeiyuGo.Shared.DshBundleDeployment.PreparationProgress(packagePercent, preparingDependencies);
                        UpdateDshUi(
                            UpdateUiActivity.Installing,
                            latest,
                            text,
                            indeterminate ? -1 : percent,
                            indeterminate,
                            String.Empty);
                        UpdateWindow(null, text, percent);
                    },
                    out packagePath,
                    out downloadError,
                    WriteLog);
                if (!downloaded)
                {
                    UpdateDshUi(
                        UpdateUiActivity.Failed,
                        latest,
                        "安装包准备失败",
                        0,
                        false,
                        downloadError);
                    UpdateWindow(changingVersion ? "更换 DSH 版本失败" : "更新失败", downloadError, 0);
                    WriteLog("DSH 安装包准备失败: " + downloadError);

                    // 失败必弹,不看「更新提醒」开关 ——
                    // 关掉提醒的人更需要知道这次更新没成(以前这里被开关一起静默了)。
                    ShowNotification(
                        (changingVersion ? "更换 DSH 版本失败: " : "DSH 更新失败: ") + downloadError,
                        true, LauncherReminderKind.Update);

                    return;
                }

                bool preparedDirectory = Directory.Exists(packagePath);
                string deploymentDetail = preparedDirectory ? "正在部署 DSH…" : "正在解压 DSH…";
                UpdateDshUi(
                    UpdateUiActivity.Installing,
                    latest,
                    deploymentDetail,
                    DafeiyuGo.Shared.DshBundleDeployment.PreparationEndPercent,
                    false,
                    String.Empty);
                UpdateWindow(
                    changingVersion ? "正在更换版本" : "正在更新 DSH",
                    deploymentDetail,
                    DafeiyuGo.Shared.DshBundleDeployment.PreparationEndPercent);
                StopService();
                string installError;
                bool installedOk = DshUpdateService.InstallPackage(
                    _settings.DshRoot,
                    _settings.NodePath,
                    packagePath,
                    DshUpdateService.ResolveInstallRegistry(_settings),
                    delegate(string text, double percent)
                    {
                        // Prepared dependencies skip extraction; retain the final 2% for service readiness.
                        double installPercent = DafeiyuGo.Shared.DshBundleDeployment.DeploymentProgress(
                            percent, preparedDirectory, waitForService: true);
                        UpdateDshUi(
                            UpdateUiActivity.Installing,
                            latest,
                            text,
                            installPercent,
                            installPercent < 0,
                            String.Empty);
                        UpdateWindow(null, text, installPercent);
                    },
                    out installError,
                    WriteLog);
                if (!installedOk)
                {
                    WriteLog((changingVersion ? "更换 DSH 版本失败: " : "DSH 更新失败: ") + installError);
                    UpdateWindow(
                        changingVersion ? "正在更换 DSH 版本" : "正在更新 DSH v" + latest,
                        "正在恢复原版本…",
                        0);
                    // 完整归档部署在提交前会校验并保留旧目录；失败时旧版本仍在原位。
                    // 不要为了回滚归档再次启动 npm，避免把失败路径重新拖回生命周期脚本。
                    if (!preparedDirectory && !String.IsNullOrWhiteSpace(installed)
                        && (String.IsNullOrWhiteSpace(packagePath)
                            || !packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        string rollbackError;
                        bool rolledBack = DshUpdateService.InstallVersion(
                            _settings.DshRoot,
                            _settings.NodePath,
                            installed,
                            DshUpdateService.ResolveInstallRegistry(_settings),
                            null,
                            out rollbackError);
                        WriteLog(
                            rolledBack
                                ? "DSH 已回滚到 " + installed
                                : "DSH 回滚失败: " + rollbackError);
                    }

                    // 失败必弹,不看「更新提醒」开关(同上:关掉提醒的人更需要知道出了事)
                    ShowNotification((changingVersion ? "更换 DSH 版本失败: " : "DSH 更新失败: ") + installError, true, LauncherReminderKind.Update);
                }
                else
                {
                    string compatibleNode = DshUpdateService.ResolveCompatibleNode(_settings.DshRoot, _settings.NodePath, WriteLog);
                    if (!String.Equals(compatibleNode, _settings.NodePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _settings.NodePath = compatibleNode;
                        _nodePath = compatibleNode;
                        LauncherSettingsStore.Save(_settings);
                        WriteLog("DSH 部署验证已通过，已保存兼容运行时路径；系统 Node.js 不变。");
                    }
                    UpdateDshUi(
                        UpdateUiActivity.Installing,
                        latest,
                        "正在启动 DSH…",
                        98,
                        false,
                        String.Empty);
                    WriteLog((changingVersion ? "DSH 版本更换完成: " : "DSH 更新完成: ") + latest);
                    if (!String.IsNullOrWhiteSpace(channelAfterInstall))
                    {
                        _settings.DshChannel = channelAfterInstall;
                        LauncherSettingsStore.Save(_settings);
                        _settingsHost?.SetDshChannel(channelAfterInstall);
                    }
                    _pendingUpdateNotification = changingVersion
                        ? "DSH 版本已更换为 v" + latest + "，服务已恢复。"
                        : "DSH 已更新到 v" + latest + "，服务已恢复。";
                }

                if (!_startupUpdateFlow)
                {
                    UpdateWindow(
                        changingVersion ? "正在更换版本" : "正在更新 DSH",
                        "正在启动 DSH…",
                        98);
                    RestartThreadProc(preserveVersionChangeProgress: changingVersion, dshUpdateOwner: true,
                        dshCompletionTitle: installedOk
                            ? (String.IsNullOrWhiteSpace(installed) ? "DSH 安装完成" : "DSH 更新完成")
                            : (changingVersion ? "DSH 版本更换失败，原服务已恢复" : "DSH 更新失败，原服务已恢复"));
                }
                if (installedOk)
                {
                    bool serviceRestored = _serviceRunning || _startupUpdateFlow;
                    if (serviceRestored)
                    {
                        UpdateDshUi(
                            UpdateUiActivity.UpToDate,
                            latest,
                            String.IsNullOrWhiteSpace(installed) ? "DSH 安装完成" : "DSH 更新完成",
                            0,
                            false,
                            changingVersion ? "已更换到 v" + latest : String.Empty);
                    }
                    else
                    {
                        string restartError = "DSH 版本已安装，但服务没有重新就绪。请检查启动器日志后重试启动服务。";
                        UpdateDshUi(
                            UpdateUiActivity.Failed,
                            latest,
                            "版本已安装，服务未就绪",
                            0,
                            false,
                            restartError);
                        UpdateWindow("更换 DSH 版本失败", restartError, 0);
                    }
                }
                else
                {
                    UpdateDshUi(
                        UpdateUiActivity.Failed,
                        latest,
                        "安装失败",
                        0,
                        false,
                        installError);
                    if (changingVersion)
                        UpdateWindow("更换 DSH 版本失败", "安装失败，已尝试恢复原版本。" + installError, 0);
                }
            }
            catch (Exception exception)
            {
                if (changingVersion)
                {
                    UpdateDshUi(
                        UpdateUiActivity.Failed,
                        latest,
                        "版本更换失败",
                        0,
                        false,
                        DescribeException(exception));
                }
                WriteLog("DSH 更新出错: " + DescribeException(exception));
            }
            finally
            {
                DshUpdateService.CleanupPackage(packagePath, WriteLog);
                lock (_dshDataOperationLock) _dshUpdateInProgress = false;
                FinishUpdateWindow();
            }
        }

        private void CheckDshUpdateNow()
        {
            Thread thread = new Thread(new ThreadStart(delegate
            {
                RunDshUpdate(true);
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshUpdate";
            thread.Start();
        }

        private int _windowUpdateCheckInProgress;

        private async void CheckUpdatesFromWindow(string target)
        {
            if (_exiting) return;
            bool reserved = false;
            lock (_dshDataOperationLock)
            {
                if (_windowUpdateCheckInProgress != 0) return;
                if (!_updateInProgress && _installerUpdateInProgress == 0 && !_dshUpdateInProgress
                    && _pluginUpdateInProgress == 0 && !_startupInProgress && !_startupUpdateFlow
                    && !_backgroundStartupCheckFlow && !_dshDataTransferInProgress)
                {
                    _windowUpdateCheckInProgress = 1;
                    if (target == "启动器/安装器")
                    {
                        _updateInProgress = true;
                        Interlocked.Exchange(ref _installerUpdateInProgress, 1);
                    }
                    else if (target == "DSH") _dshUpdateInProgress = true;
                    else if (target == "插件") Interlocked.Exchange(ref _pluginUpdateInProgress, 1);
                    reserved = true;
                }
            }
            InfoWindowClient window = null;
            try
            {
                window = new InfoWindowClient(_dispatcherQueue, WriteLog,
                    target == "插件" ? LauncherReminderKind.PluginUpdate : LauncherReminderKind.Update);
                window.Show();
                if (!reserved)
                {
                    window.CompleteInfo(InfoOutcome.Information, "暂时无法检查更新", "其他启动、更新或数据操作正在进行，请稍后重试。", false);
                    return;
                }
                window.ShowInfo("检查更新", "正在读取" + target + "版本…");
                var details = new List<string>();
                bool failed = false;
                bool available = false;
                await Task.Run(delegate
                {
                    void Check(string label, Func<string> run)
                    {
                        try { details.Add(run()); }
                        catch (Exception error)
                        {
                            failed = true;
                            details.Add(label + "检查失败，请查看日志。");
                            WriteLog(label + "手动检查失败: " + DescribeException(error));
                            if (label == "启动器") UpdateLauncherUi(UpdateUiActivity.Failed, "", "检查失败", 0, false, error.Message);
                            else if (label == "安装器") UpdateInstallerUi(UpdateUiActivity.Failed, "", "检查失败", 0, false, error.Message, publishWindow: false);
                            else if (label == "DSH") UpdateDshUi(UpdateUiActivity.Failed, "", "检查失败", 0, false, error.Message);
                            else UpdatePluginUi(UpdateUiActivity.Failed, "", "检查失败", 0, false, error.Message);
                        }
                    }
                    if (target == "启动器/安装器")
                    {
                        Check("启动器", delegate
                        {
                            UpdateManifest manifest = UpdateSupport.FetchManifest(_settings, out string error);
                            if (manifest == null) throw new InvalidOperationException(error ?? "发布信息读取失败。");
                            bool newer = UpdateSupport.IsNewer(manifest.Version, Constants.Version);
                            available |= newer;
                            _availableUpdateVersion = newer ? manifest.Version : null;
                            _pendingManifest = newer ? manifest : null;
                            UpdateLauncherUi(newer ? UpdateUiActivity.Available : UpdateUiActivity.UpToDate,
                                manifest.Version, newer ? "发现新版本" : "已是最新版本", 0, false, "");
                            return newer ? "启动器可更新至 v" + manifest.Version : "启动器已是最新版本。";
                        });
                        Check("安装器", delegate
                        {
                            InstallerUpdatePackage package = InstallerUpdateService.FetchLatestRelease(_settings, out string error, true);
                            if (package == null) throw new InvalidOperationException(error ?? "发布信息读取失败。");
                            bool partial = !String.IsNullOrWhiteSpace(error);
                            failed |= partial;
                            if (partial) WriteLog("安装器在线检查未完成: " + error);
                            string installed = InstallerVersionReader.TryRead(_root, out _);
                            InstallerUpdateAction action = InstallerVersionPolicy.Decide(installed, package.Version,
                                InstallerVersionReader.FilesPresent(_root));
                            bool unknown = action == InstallerUpdateAction.UnknownLocal;
                            bool newer = InstallerVersionPolicy.NeedsDownload(action, false);
                            failed |= unknown;
                            available |= newer;
                            string detail = unknown ? "无法确认本机安装器版本。"
                                : action == InstallerUpdateAction.Repair ? "安装器尚未安装，最新版本 v" + package.Version
                                : newer ? "安装器可更新至 v" + package.Version : "安装器已是最新版本。";
                            if (partial) detail = "安装器在线检查未完成；已知版本 v" + package.Version + "。";
                            UpdateInstallerUi(unknown || partial ? UpdateUiActivity.Failed : newer ? UpdateUiActivity.Available : UpdateUiActivity.UpToDate,
                                package.Version, partial ? "在线检查未完成" : "检查完成", 100, false, detail, publishWindow: false);
                            return detail;
                        });
                    }
                    else if (target == "DSH")
                    {
                        Check("DSH", delegate
                        {
                            DshUpdatePackage package = DshUpdateService.FetchLatestPackage(_settings, out string error);
                            if (String.IsNullOrWhiteSpace(package?.Version))
                                throw new InvalidOperationException(error ?? "发布信息读取失败。");
                            string installed = DshUpdateService.GetInstalledVersion(_settings.DshRoot);
                            bool newer = DshUpdateService.IsNewer(package, installed);
                            available |= newer;
                            string detail = String.IsNullOrWhiteSpace(installed) ? "未检测到 DSH，最新版本 v" + package.Version
                                : newer ? "DSH 可更新至 v" + package.Version : "DSH 已是最新版本。";
                            UpdateDshUi(newer ? UpdateUiActivity.Available : UpdateUiActivity.UpToDate,
                                package.Version, "检查完成", 100, false, package.Channel ?? "");
                            return detail;
                        });
                    }
                    else if (target == "插件")
                    {
                        Check("插件", delegate
                        {
                            PluginUpdateCheckResult result = PluginUpdateService.Check(_settings, true, WriteLog);
                            int count = result.Updates.Count;
                            bool partial = !String.IsNullOrWhiteSpace(result.Error) || result.RateLimited;
                            failed |= partial;
                            available |= count > 0;
                            _startupPluginUpdateCount = count;
                            string detail = count > 0 ? "发现 " + count + " 个插件更新。" : "受管理的插件已是最新版本。";
                            if (partial) detail = count > 0 ? detail + "部分插件未能完成检查。" : "插件检查未完成，请查看日志。";
                            if (partial) WriteLog("插件检查未完成: " + (result.Error ?? "远端限流"));
                            UpdatePluginUi(count > 0 ? UpdateUiActivity.Available : partial ? UpdateUiActivity.Failed : UpdateUiActivity.UpToDate,
                                "", "检查完成", 100, false, detail);
                            return detail;
                        });
                    }
                    else throw new ArgumentOutOfRangeException(nameof(target));
                });
                if (!_exiting && !window.IsClosed)
                    window.CompleteInfo(failed ? InfoOutcome.Warning : available ? InfoOutcome.Information : InfoOutcome.Success,
                        failed ? "更新检查未全部完成" : available ? "发现可用更新" : "更新检查完成",
                        String.Join("\n", details), false);
            }
            catch (Exception error)
            {
                WriteLog("窗口手动更新检查失败: " + DescribeException(error));
                if (!_exiting && window != null && !window.IsClosed)
                    window.CompleteInfo(InfoOutcome.Failure, "检查更新失败", "请稍后重试，详细原因已记录到日志。", false);
            }
            finally
            {
                if (reserved)
                {
                    lock (_dshDataOperationLock)
                    {
                        if (target == "启动器/安装器")
                        {
                            _updateInProgress = false;
                            Interlocked.Exchange(ref _installerUpdateInProgress, 0);
                        }
                        else if (target == "DSH") _dshUpdateInProgress = false;
                        else if (target == "插件") Interlocked.Exchange(ref _pluginUpdateInProgress, 0);
                        _windowUpdateCheckInProgress = 0;
                    }
                }
            }
        }

        private void CheckLauncherUpdateForSettings()
        {
            if (_updateInProgress)
            {
                return;
            }

            UpdateLauncherUi(
                UpdateUiActivity.Checking,
                null,
                "检测更新中",
                -1,
                true,
                String.Empty);

            Thread thread = new Thread(new ThreadStart(delegate
            {
                string error;
                UpdateManifest manifest = UpdateSupport.FetchManifest(
                    _settings,
                    out error);
                if (manifest == null)
                {
                    UpdateLauncherUi(
                        UpdateUiActivity.Failed,
                        null,
                        "检查失败",
                        0,
                        false,
                        error);
                    return;
                }

                if (UpdateSupport.IsNewer(
                    manifest.Version,
                    Constants.Version))
                {
                    _availableUpdateVersion = manifest.Version;
                    _pendingManifest = manifest;
                    UpdateLauncherUi(
                        UpdateUiActivity.Available,
                        manifest.Version,
                        "发现新版本",
                        0,
                        false,
                        String.Empty);
                }
                else
                {
                    _availableUpdateVersion = null;
                    _pendingManifest = null;
                    UpdateLauncherUi(
                        UpdateUiActivity.UpToDate,
                        Constants.Version,
                        "已是新版本",
                        0,
                        false,
                        String.Empty);
                }
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessLauncherUpdateCheck";
            thread.Start();
        }

        private void InstallLauncherUpdateForSettings()
        {
            lock (_dshDataOperationLock)
            {
                if (_updateInProgress || _dshDataTransferInProgress) return;
                _updateInProgress = true;
            }
            UpdateLauncherUi(
                UpdateUiActivity.Installing,
                _availableUpdateVersion,
                "下载中",
                -1,
                true,
                String.Empty);
            Thread thread = new Thread(new ThreadStart(delegate
            {
                try
                {
                    InstallUpdate();
                }
                catch (Exception exception)
                {
                    _updateInProgress = false;
                    UpdateLauncherUi(
                        UpdateUiActivity.Failed,
                        _availableUpdateVersion,
                        "更新失败",
                        0,
                        false,
                        DescribeException(exception));
                }
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessLauncherUpdateInstall";
            thread.Start();
        }

        private void CheckDshUpdateForSettings()
        {
            lock (_dshDataOperationLock)
            {
                if (_dshUpdateInProgress || _dshDataTransferInProgress || _startupInProgress || _startupUpdateFlow || _exiting) return;
                _dshUpdateInProgress = true;
            }
            UpdateDshUi(
                UpdateUiActivity.Checking,
                null,
                "检测更新中",
                -1,
                true,
                String.Empty);
            Thread thread = new Thread(new ThreadStart(delegate
            {
                try
                {
                    string error;
                    DshUpdatePackage package =
                        DshUpdateService.FetchLatestPackage(
                        _settings,
                        out error);
                    if (package == null
                        || String.IsNullOrWhiteSpace(package.Version))
                    {
                        UpdateDshUi(
                            UpdateUiActivity.Failed,
                            null,
                            "检查失败",
                            0,
                            false,
                            error);
                        return;
                    }

                    string latest = package.Version;
                    string installed = DshUpdateService.GetInstalledVersion(
                        _settings.DshRoot);
                    bool newer = DshUpdateService.IsNewer(
                        package,
                        installed);
                    // 把命中的发布通道带出去，界面上就能显示「v0.1.7-rc.1（next 通道）」，
                    // 免得用户看到版本号和 npm 上的 latest 对不上时一头雾水。
                    string channelNote = String.IsNullOrWhiteSpace(package.Channel)
                        ? String.Empty
                        : package.Channel + " 通道";
                    UpdateDshUi(
                        newer
                            ? UpdateUiActivity.Available
                            : UpdateUiActivity.UpToDate,
                        newer ? latest : installed,
                        newer
                            ? "发现新版本"
                            : "已是新版本",
                        0,
                        false,
                        channelNote);
                }
                finally
                {
                    lock (_dshDataOperationLock) _dshUpdateInProgress = false;
                }
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshUpdateCheck";
            thread.Start();
        }

        private void InstallDshUpdateForSettings()
        {
            Thread thread = new Thread(new ThreadStart(delegate
            {
                RunDshUpdate(true, true);
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshUpdateInstall";
            thread.Start();
        }

        private void LoadDshVersionsForSettings(
            Action<List<DshUpdatePackage>, string> completed)
        {
            Thread thread = new Thread(new ThreadStart(delegate
            {
                string error;
                List<DshUpdatePackage> packages = DshUpdateService.FetchAllVersions(
                    _settings,
                    out error);
                InvokeOnUi(() => completed?.Invoke(packages, error));
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshVersionCatalog";
            thread.Start();
        }

        private bool TryAcquireDshVersionOperation(out string rejection)
        {
            lock (_dshDataOperationLock)
            {
                if (_dshUpdateInProgress)
                {
                    rejection = "DSH 正在进行另一项更新操作，请完成后再试。";
                    return false;
                }
                if (_dshDataTransferInProgress)
                {
                    rejection = "DSH 数据传输正在进行，请完成后再应用版本。";
                    return false;
                }
                if (_startupInProgress || _startupUpdateFlow || _exiting)
                {
                    rejection = "DSH 正在启动或重启，请完成后再应用版本。";
                    return false;
                }
                _dshUpdateInProgress = true;
            }
            rejection = null;
            return true;
        }

        private void InstallDshVersionForSettings(DshUpdatePackage package)
        {
            if (package == null) return;
            if (!TryAcquireDshVersionOperation(out string rejection))
            {
                _settingsHost?.DshVersionOperationRejected(rejection);
                return;
            }
            Thread thread = new Thread(new ThreadStart(delegate
            {
                RunDshUpdate(
                    true,
                    true,
                    selectedPackage: package,
                    changingVersion: true,
                    disableAutomaticUpdates: true,
                    operationLockAlreadyAcquired: true);
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshVersionInstall";
            thread.Start();
        }

        private void RollbackDshToStableForSettings()
        {
            if (!TryAcquireDshVersionOperation(out string rejection))
            {
                _settingsHost?.DshVersionOperationRejected(rejection);
                return;
            }
            Thread thread = new Thread(new ThreadStart(delegate
            {
                RunDshUpdate(
                    true,
                    true,
                    channelOverride: "latest",
                    changingVersion: true,
                    channelAfterInstall: "latest",
                    operationLockAlreadyAcquired: true);
            }));
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessDshStableRollback";
            thread.Start();
        }

        private void CheckPluginUpdatesForSettings()
        {
            StartPluginUpdateThread(false, null);
        }

        private void InstallAllPluginUpdatesForSettings()
        {
            StartPluginUpdateThread(true, null);
        }

        private void InstallPluginUpdateForSettings(string key)
        {
            StartPluginUpdateThread(true, key);
        }

        private void StartPluginUpdateThread(bool install, string onlyKey)
        {
            Thread thread = new Thread(delegate()
            {
                RunPluginUpdates(true, install, onlyKey);
            });
            thread.IsBackground = true;
            thread.Name = "DeepSeekHarnessPluginUpdate";
            thread.Start();
        }

        private void RunPluginUpdates(
            bool manual,
            bool install,
            string onlyKey)
        {
            if (!manual
                && String.Equals(
                    _settings.PluginUpdateMode,
                    "Off",
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            lock (_dshDataOperationLock)
            {
                if (_dshDataTransferInProgress || Interlocked.CompareExchange(ref _pluginUpdateInProgress, 1, 0) != 0) return;
            }

            try
            {
                UpdatePluginUi(
                    UpdateUiActivity.Checking,
                    String.Empty,
                    "检测插件更新中",
                    -1,
                    true,
                    String.Empty);
                PluginUpdateCheckResult check = PluginUpdateService.Check(
                    _settings,
                    manual,
                    WriteLog);
                if (!String.IsNullOrWhiteSpace(check.Error)
                    && check.Updates.Count == 0)
                {
                    UpdatePluginUi(
                        UpdateUiActivity.Failed,
                        String.Empty,
                        "检查失败",
                        0,
                        false,
                        check.Error);
                    return;
                }

                List<PluginUpdateMatch> updates =
                    new List<PluginUpdateMatch>();
                for (int index = 0; index < check.Updates.Count; index++)
                {
                    PluginUpdateMatch match = check.Updates[index];
                    if (String.IsNullOrWhiteSpace(onlyKey)
                        || String.Equals(
                            match.Key,
                            onlyKey,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        updates.Add(match);
                    }
                }

                _startupPluginUpdateCount = updates.Count;
                if (updates.Count == 0)
                {
                    UpdatePluginUi(
                        UpdateUiActivity.UpToDate,
                        String.Empty,
                        "插件已是最新",
                        0,
                        false,
                        "没有发现需要更新的插件。");
                    return;
                }

                if (!install)
                {
                    UpdatePluginUi(
                        UpdateUiActivity.Available,
                        String.Empty,
                        "发现插件更新",
                        0,
                        false,
                        "发现 " + updates.Count + " 个插件可更新。");
                    return;
                }

                int succeeded = 0;
                List<string> failures = new List<string>();
                for (int index = 0; index < updates.Count; index++)
                {
                    PluginUpdateMatch match = updates[index];
                    double baseProgress = index * 100.0 / updates.Count;
                    double span = 100.0 / updates.Count;
                    UpdatePluginUi(
                        UpdateUiActivity.Installing,
                        String.Empty,
                        "正在更新 " + match.Key,
                        baseProgress,
                        false,
                        (index + 1) + " / " + updates.Count);
                    PluginStoreService.InstallResult installResult =
                        PluginUpdateService.Install(
                            _settings,
                            match,
                            delegate(string text, double progress)
                            {
                                UpdatePluginUi(
                                    UpdateUiActivity.Installing,
                                    String.Empty,
                                    match.Key + " · " + text,
                                    baseProgress + span * progress / 100.0,
                                    false,
                                    (index + 1) + " / " + updates.Count);
                            },
                            WriteLog);
                    if (installResult.Ok)
                    {
                        succeeded++;
                    }
                    else
                    {
                        failures.Add(
                            match.Key + "：" + (installResult.Error
                                ?? "未知错误"));
                    }
                }

                if (failures.Count > 0)
                {
                    UpdatePluginUi(
                        UpdateUiActivity.Failed,
                        String.Empty,
                        "插件更新失败",
                        succeeded * 100.0 / updates.Count,
                        false,
                        String.Join("；", failures.ToArray()));
                    return;
                }

                UpdatePluginUi(
                    UpdateUiActivity.Completed,
                    String.Empty,
                    "插件更新完成",
                    100,
                    false,
                    "已更新 " + succeeded + " 个插件，重启 DSH 后生效。");
                if (_settings.PluginUpdateReminder)
                {
                    NotificationService.ShowPluginUpdateCompleted(succeeded);
                }
            }
            catch (Exception exception)
            {
                UpdatePluginUi(
                    UpdateUiActivity.Failed,
                    String.Empty,
                    "插件更新失败",
                    0,
                    false,
                    DescribeException(exception));
            }
            finally
            {
                Interlocked.Exchange(ref _pluginUpdateInProgress, 0);
                FinishUpdateWindow();
            }
        }

        private void UpdatePluginUi(
            UpdateUiActivity activity,
            string version,
            string progressText,
            double progress,
            bool indeterminate,
            string detail)
        {
            _pluginUpdateUi = new UpdateUiSnapshot
            {
                Activity = activity,
                Version = version ?? String.Empty,
                ProgressText = progressText ?? String.Empty,
                Progress = progress,
                IsIndeterminate = indeterminate,
                Detail = detail ?? String.Empty
            };
            if ((_startupUpdateFlow || _backgroundStartupCheckFlow) && !IsServiceWindowBusy())
                UpdateWindow(activity == UpdateUiActivity.Installing ? "更新插件" : "检查插件",
                    activity == UpdateUiActivity.Checking ? "正在读取插件版本。"
                    : activity == UpdateUiActivity.Installing ? "正在更新插件，请稍候。"
                    : activity == UpdateUiActivity.Failed ? "检查失败，请查看日志。"
                    : activity == UpdateUiActivity.Available ? "发现 " + _startupPluginUpdateCount + " 个插件更新。"
                    : "插件已是最新版本。", indeterminate ? -1 : progress, LauncherReminderKind.PluginUpdate);
            PublishUpdateState();
        }

        private void UpdateLauncherUi(
            UpdateUiActivity activity,
            string version,
            string progressText,
            double progress,
            bool indeterminate,
            string detail)
        {
            _launcherUpdateUi = new UpdateUiSnapshot
            {
                Activity = activity,
                Version = version ?? String.Empty,
                ProgressText = progressText ?? String.Empty,
                Progress = progress,
                IsIndeterminate = indeterminate,
                Detail = detail ?? String.Empty
            };
            PublishUpdateState();
        }

        private void UpdateDshUi(
            UpdateUiActivity activity,
            string version,
            string progressText,
            double progress,
            bool indeterminate,
            string detail)
        {
            _dshUpdateUi = new UpdateUiSnapshot
            {
                Activity = activity,
                Version = version ?? String.Empty,
                ProgressText = progressText ?? String.Empty,
                Progress = progress,
                IsIndeterminate = indeterminate,
                Detail = detail ?? String.Empty
            };
            PublishUpdateState();
        }

        private void PublishUpdateState()
        {
            InvokeOnUi(delegate
            {
                if (_settingsHost != null)
                {
                    _settingsHost.RaiseUpdateStateChanged();
                }
            });
        }

        private void RecheckEnvironmentFromSettings()
        {
            string root = LauncherLocator.FindRoot();
            string node = LauncherLocator.FindNode();
            if (!String.IsNullOrWhiteSpace(root))
            {
                _settings.DshRoot = root;
            }

            if (!String.IsNullOrWhiteSpace(node))
            {
                _settings.NodePath = node;
            }

            LauncherSettingsStore.Save(_settings);
            SynchronizeInstallerPaths();
            WriteLog(
                "Environment re-detected. DSH="
                + (_settings.DshRoot ?? String.Empty)
                + ", node="
                + (_settings.NodePath ?? String.Empty));
        }

        private void SynchronizeInstallerPaths()
        {
            InstallerRegistration.SynchronizeDshRoot(_settings.DshRoot);
        }

        private void ApplyAppearanceFromSettings()
        {
            ApplyWindowAppearance(_settings);
            _infoWindow?.ApplyAppearance();
        }

        internal static void ApplyWindowAppearance(LauncherSettings settings)
        {
            CornerRadiusHelper.SetWindowStyle(settings?.WindowStyle);

            ElementTheme theme = settings?.Theme switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
            LauncherAppearance.SetTheme(theme);

            LauncherMaterialKind material = settings?.Material switch
            {
                "MicaAlt" => LauncherMaterialKind.MicaAlt,
                "AcrylicThin" => LauncherMaterialKind.AcrylicThin,
                "AcrylicBase" => LauncherMaterialKind.AcrylicBase,
                "Solid" => LauncherMaterialKind.Solid,
                _ => LauncherMaterialKind.Mica
            };
            LauncherAppearance.SetMaterial(material);
        }

        private void ApplyReminderSettings()
        {
            InfoWindowClient.ReapplyReminderPolicy();
            _dshWindow?.SetStartupProgressVisible(_settings.ProgressReminder);
            if (_activeNotice != null && !LauncherReminderPolicy.AllowsNotice(_settings, _activeNotice))
                DeferActiveNotice();
            if (!LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.BackendConnection))
                _backendStatusNotices.Clear();
        }

        private void OpenItemClick()
        {
            OpenServicePage();
        }

        private void RestartItemClick()
        {
            bool wasRunning = _serviceRunning;

            if (!TryBeginServiceRestart(false))
            {
                ShowNotification("数据传输、DSH 更新或启动正在进行，请完成后再启动服务。", false, LauncherReminderKind.Service);
                return;
            }
            _dshWindow?.SetStartupProgressVisible(_settings.ProgressReminder);
            _dshWindow?.BeginStartup("Restarting DSH", wasRunning
                ? "Restart requested. Stopping the current DSH service..."
                : "Start requested. Resolving the DSH service configuration...");
            _trayMenu.SetRunning(false);
            _trayIcon.UpdateTip(
                Constants.Title
                + (wasRunning ? " 正在重启..." : " 正在启动..."));

            Thread restartThread = new Thread(new ThreadStart(delegate { RestartThreadProc(startupClaimed: true); }));
            restartThread.IsBackground = true;
            restartThread.Name = "DeepSeekHarnessRestart";
            restartThread.Start();
        }

        private bool TryBeginServiceRestart(bool dshUpdateOwner)
        {
            lock (_dshDataOperationLock)
            {
                if (_dshDataTransferInProgress || _startupInProgress || _startupUpdateFlow || _exiting
                    || (dshUpdateOwner ? !_dshUpdateInProgress : _dshUpdateInProgress))
                    return false;
                _startupInProgress = true;
                InvalidateServicePageRequests();
                return true;
            }
        }

        // Caller holds the operation lock; old probes/readers cannot publish into a new lifecycle.
        private void InvalidateServicePageRequests()
        {
            Interlocked.Increment(ref _serviceGeneration);
            ++_openPageRequestId;
            _openPageProbeInProgress = false;
            _serviceUrl = null;
        }

        private bool TryOpenCurrentServicePage(string url, int generation, int port)
        {
            lock (_dshDataOperationLock)
            {
                if (_exiting || generation != _serviceGeneration || port != _port || !_serviceRunning
                    || _startupInProgress || _dshUpdateInProgress || !ServicePageUrl.IsUsable(url, port)
                    || (_serviceStartedByUs && !String.Equals(url, _serviceUrl, StringComparison.Ordinal)
                        && !(_serviceUrl == null && url == Program.BuildServiceUrl(port)
                            && DateTime.UtcNow - _startupServiceReadyUtc >= TimeSpan.FromSeconds(3))))
                    return false;
                _pendingOpenAfterStartup = false;
                _autoOpenPageTimer?.Stop();
                Program.OpenPage(url);
                return true;
            }
        }

        internal void RestartAfterPluginUpdate()
        {
            InvokeOnUi(RestartItemClick);
        }

        private void ForceStopItemClick()
        {
            if (StopService())
            {
                SetTrayState(false, Constants.Title + " 已停止");
                WriteLog("DSH 服务已被强行终止；停止原因由托盘状态呈现，不再弹通知。");
            }
            else
            {
                WriteLog("强行终止：没有找到正在运行的 DSH 服务。");
            }
        }

        private void StartNoticeClient()
        {
            try
            {
                _noticeStore = ClientNoticeStore.ForLauncher();
                _noticeStore.LoadSettings();
                _noticeHttp = NoticeTransport.CreateHttpClient(TimeSpan.FromSeconds(15));
                _feedbackReplyClient = new FeedbackClient(_noticeStore, () => _noticeStore.LoadSettings(), _noticeHttp);
                _feedbackReplyStop = new CancellationTokenSource();
                CancellationToken feedbackReplyToken = _feedbackReplyStop.Token;
                _feedbackReplyTask = Task.Run(() => FeedbackReplyLoopAsync(feedbackReplyToken));
                _noticeClient = new ClientNoticeClient(_noticeStore, () => _noticeStore.LoadSettings(),
                    message => InvokeOnUi(() => ShowClientNotice(message)),
                    presence => InvokeOnUi(() => SetNoticePresence(_noticeClient?.PresencePollingEnabled == true ? presence : null)),
                    _noticeHttp, message => WriteLog(message),
                    online => InvokeOnUi(() => BackendAvailabilityChanged(online)));
                _noticeClient.InitialFeedCheckProgress = (state, detail, elapsed)
                    => ReportStartupCheck("检查通知", state, detail, elapsed);
                _noticeTimer = _dispatcherQueue.CreateTimer();
                _noticeTimer.Interval = TimeSpan.FromMilliseconds(500);
                _noticeTimer.Tick += (_, _) => TryShowNextNotice();
                _noticeTimer.Start();
                UpdatePresencePolling();
                _ = _noticeClient.StartAsync();
                _ = Task.Run(() => RunStartupCheck("检查公告", () =>
                {
                    try
                    {
                        AnnouncementResult announcements = AnnouncementService.Load(_settings, true, WriteLog);
                        _startupAnnouncementError = announcements.Error;
                        if (announcements.Error != null && !announcements.FromCache) return;
                        int unread = 0;
                        foreach (AnnouncementItem item in announcements.Items)
                        {
                            ClientNoticeMessage message = AnnouncementService.ToNotice(item);
                            if (message == null || _noticeStore.IsAnnouncementRead(message.Id)
                                || message.ExpiresAt <= DateTimeOffset.UtcNow) continue;
                            unread++;
                            InvokeOnUi(() => ShowClientNotice(message));
                        }
                        _startupAnnouncementDetail = (announcements.FromCache ? "使用本地缓存 · " : "")
                            + (announcements.Items.Count == 0 ? "暂无公告"
                                : unread == 0 ? "无新公告" : unread + " 条新公告");
                    }
                    catch (Exception exception) { _startupAnnouncementError = exception.Message; WriteLog("启动公告获取失败：" + DescribeException(exception)); }
                }, () => _startupAnnouncementError, completedDetail: () => _startupAnnouncementDetail));
            }
            catch (Exception exception) { WriteLog("通知客户端启动失败：" + DescribeException(exception)); }
        }

        private async Task FeedbackReplyLoopAsync(CancellationToken token)
        {
            DateTimeOffset nextPoll = DateTimeOffset.MinValue;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    ClientNoticeSettings settings = _noticeStore.LoadSettings();
                    if (DateTimeOffset.UtcNow >= nextPoll)
                    {
                        nextPoll = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(settings.PollIntervalSeconds, 60, 86400));
                        int? offset = 0;
                        do
                        {
                            FeedbackListResponse page = await _feedbackReplyClient.ListPageAsync(token, true, offset.Value, updatedOrder: true).ConfigureAwait(false);
                            foreach (FeedbackModel item in page.Feedback)
                            {
                                FeedbackSupplementModel latest = item.LatestDeveloperReply;
                                string reply = latest?.Body ?? item.Reply;
                                DateTimeOffset repliedAt = latest?.CreatedAt ?? item.UpdatedAt;
                                if (token.IsCancellationRequested || !item.Mine || String.IsNullOrWhiteSpace(reply)
                                    || !_noticeStore.TryMarkFeedbackReplySeen(item.Id, reply, repliedAt, latest?.Id)) continue;
                                ClientNoticeMessage message = BuildFeedbackReplyNotice(item, reply, repliedAt, latest?.Id);
                                InvokeOnUi(() => ShowClientNotice(message));
                            }
                            offset = page.NextOffset;
                        } while (offset.HasValue && !token.IsCancellationRequested);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception exception) { WriteLog("反馈回复检查失败：" + DescribeException(exception)); }
                try { await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }

        private void RefreshDeveloperFeedbackNotifications()
        {
            string credential = _developerIdentityActive ? _settings.AdminTokenProtected : String.Empty;
            if (_exiting || String.Equals(credential, _developerFeedbackCredential, StringComparison.Ordinal)) return;
            StopDeveloperFeedbackNotifications();
            _developerFeedbackCredential = credential;
            if (String.IsNullOrWhiteSpace(credential)) return;
            string adminToken = LauncherSettingsStore.ReadAdminToken(_settings);
            if (String.IsNullOrWhiteSpace(adminToken)) return;
            var cancellation = new CancellationTokenSource();
            _developerFeedbackStop = cancellation;
            _developerFeedbackTask = Task.Run(() => DeveloperFeedbackLoopAsync(adminToken, cancellation.Token));
        }

        private void StopDeveloperFeedbackNotifications()
        {
            _developerFeedbackStop?.Cancel();
            _developerFeedbackStop?.Dispose();
            _developerFeedbackStop = null;
            _developerFeedbackTask = null;
            _noticeQueue.RemoveWaiting(message => message.IsDeveloperFeedback);
            if (_activeNotice?.IsDeveloperFeedback == true)
            {
                _noticeQueue.Complete(_activeNotice);
                _activeNotice = null;
                _noticeWindow?.Close();
                _noticeWindow = null;
            }
        }

        private async Task DeveloperFeedbackLoopAsync(string adminToken, CancellationToken token)
        {
            var tracker = new DeveloperFeedbackNotificationTracker();
            using var client = new DeveloperFeedbackAdminClient();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    tracker.BeginPoll();
                    int? offset = 0;
                    do
                    {
                        var page = await client.ListPageAsync(BackendDownloadSource.BaseUrl, adminToken, token, offset.Value, updatedOrder: true).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        DeveloperFeedbackNotificationPage observed = tracker.ObservePage(page.Feedback);
                        IReadOnlyList<FeedbackModel> added = observed.NewItems;
                        offset = observed.ScanNextPage ? page.NextOffset : null;
                        if (added.Count == 0) continue;
                        string detail = String.Join("\n\n", added.Take(3).Select(item =>
                            (item.Category == "Bug" ? "问题反馈：" : "建议：")
                            + (item.Body.Length > 120 ? item.Body.Substring(0, 120) + "…" : item.Body)));
                        var notice = new ClientNoticeMessage
                        {
                            Id = "developer-feedback-" + Guid.NewGuid().ToString("N"),
                            IsLocal = true,
                            IsDeveloperFeedback = true,
                            AutoDismiss = true,
                            Title = added.Count == 1 ? "收到新的反馈与建议" : "收到 " + added.Count + " 条新的反馈与建议",
                            Markdown = detail,
                            PublishedAt = DateTimeOffset.UtcNow,
                            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                            Buttons = new List<ClientNoticeButton>
                            {
                                new ClientNoticeButton { Text = "查看反馈", LocalAction = () => ShowSettings("Developer:Feedback") }
                            }
                        };
                        InvokeOnUi(() => { if (!token.IsCancellationRequested && !_exiting) ShowClientNotice(notice); });
                    } while (offset.HasValue && !token.IsCancellationRequested);
                    tracker.CompletePoll();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized || exception.StatusCode == HttpStatusCode.Forbidden)
                {
                    WriteLog("开发者反馈提醒已停止：管理员授权失效，请重新保存有效 Token。");
                    InvokeOnUi(() => { if (!token.IsCancellationRequested) StopDeveloperFeedbackNotifications(); });
                    break;
                }
                catch (Exception exception) { WriteLog("开发者反馈检查失败：" + exception.GetType().Name); }
                try { await Task.Delay(TimeSpan.FromSeconds(60), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }

        private static ClientNoticeMessage BuildFeedbackReplyNotice(FeedbackModel item, string reply, DateTimeOffset repliedAt, string replyId)
        {
            reply = reply.Trim();
            string fingerprint = ClientNoticeStore.FeedbackReplyFingerprint(reply, repliedAt, replyId);
            string detail = reply.Length > 180 ? reply.Substring(0, 180) + "…" : reply;
            return new ClientNoticeMessage
            {
                Id = "feedback-" + item.Id + "-" + fingerprint.Substring(0, 16),
                Kind = "notification",
                IsFeedbackReply = true,
                Title = "反馈有新回复",
                Markdown = detail,
                PublishedAt = repliedAt == default ? DateTimeOffset.UtcNow : repliedAt,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                Buttons = new List<ClientNoticeButton>
                {
                    new ClientNoticeButton { Text = "查看反馈", Action = "settings", Page = "About" }
                }
            };
        }

        private void ShowClientNotice(ClientNoticeMessage message)
        {
            if (_exiting || !_noticeQueue.Enqueue(message)) return;
            if (!message.IsFeedbackReply && !message.IsLocal) ReportNotice(message, "received", null);
        }
        private string _startupAnnouncementError;
        private string _startupAnnouncementDetail;

        private void UpdatePatchWindow(string title, string detail, double percent)
        {
            try
            {
                InvokeOnUi(delegate
                {
                    InfoWindowClient window = EnsureInfoWindowOnUi();
                    window.SetReminderKind(LauncherReminderKind.Patch);
                    window.UpdatePatch(title, detail, percent);
                });
            }
            catch (Exception exception)
            {
                WriteLog("补丁信息窗口更新失败：" + DescribeException(exception));
            }
        }

        private void CompletePatchWindow(bool success, string detail, bool restartRequired)
        {
            try
            {
                InvokeOnUi(delegate
                {
                    InfoWindowClient window = EnsureInfoWindowOnUi();
                    window.SetReminderKind(LauncherReminderKind.Patch);
                    window.CompletePatch(success, detail, restartRequired);
                });
            }
            catch (Exception exception)
            {
                WriteLog("补丁信息窗口收尾失败：" + DescribeException(exception));
            }
        }

        private void SetNoticePresence(ClientNoticePresence presence)
        {
            _noticePresence = presence;
            _dshWindow?.SetOnlinePresence(presence);
            _settingsHost?.RaiseNoticePresenceChanged();
        }

        private bool _settingsPresenceRequested;

        private void SetSettingsPresencePolling(bool enabled)
        {
            _settingsPresenceRequested = enabled;
            UpdatePresencePolling();
        }

        private void UpdatePresencePolling()
        {
            _noticeClient?.SetPresencePollingEnabled(_settingsPresenceRequested
                || (_dshWindow != null && !_dshWindow.IsClosed));
        }

        private void BackendAvailabilityChanged(bool online)
        {
            if (_exiting) return;
            if (_backendWasOffline.HasValue && _backendWasOffline.Value == !online) return;
            bool wasOffline = _backendWasOffline == true;
            _backendWasOffline = !online;
            if (online && !wasOffline) return;
            if (!online) SetNoticePresence(null);
            if (!LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.BackendConnection)) return;
            // Keep connection changes pending while the shared information window is occupied.
            if (_backendStatusNotices.Count == 2) _backendStatusNotices.Dequeue();
            _backendStatusNotices.Enqueue(online);
        }

        private void NoticeSettingsChanged()
        {
            SetNoticePresence(null);
            if (_noticeClient == null) StartNoticeClient();
            _noticeClient?.RefreshSettings();
        }

        private void TryShowNextNotice()
        {
            if (_exiting) return;
            if (_activeNotice != null && !LauncherReminderPolicy.AllowsNotice(_settings, _activeNotice))
                DeferActiveNotice();
            if (!_settings.NotificationsEnabled) return;
            if (FullscreenWindowDetector.IsFullscreenApplicationRunning(Environment.ProcessId))
            {
                _noticeQueue.MarkWaitingFullscreenDeferred();
                if (_activeNotice != null)
                {
                    if (_noticeWindow?.HasDisplayedNotice == true)
                    {
                        // It was already shown before fullscreen began. Remove the overlay,
                        // but do not send a duplicate delivery or defer receipt.
                        _noticeQueue.Complete(_activeNotice);
                        _noticeWindow.Close();
                        _noticeWindow = null;
                        _activeNotice = null;
                    }
                    else
                    {
                        _noticeQueue.MarkFullscreenDeferred(_activeNotice);
                        DeferActiveNotice();
                    }
                }
                return;
            }
            if (_noticePresence != null && (DateTimeOffset.UtcNow - _noticePresence.ObservedAt).TotalSeconds > 300)
                SetNoticePresence(null);
            if (_startupInProgress || _startupUpdateFlow || _updateInProgress || _dshUpdateInProgress
                || _pluginUpdateInProgress != 0 || _installerUpdateInProgress != 0 || _launcherUpdateRestartPending
                || _backgroundStartupCheckFlow
                || (_infoWindow != null && !_infoWindow.IsClosed))
            {
                DeferActiveNotice();
                return;
            }
            if (_activeNotice != null)
            {
                if (_activeNotice.Kind == "announcement" && (_backendStatusNotices.Count > 0
                    || _noticeQueue.HasWaitingNotification(DateTimeOffset.UtcNow,
                        candidate => LauncherReminderPolicy.AllowsNotice(_settings, candidate))))
                {
                    DeferActiveNotice();
                    return;
                }
                if (!_activeNotice.IsFeedbackReply && (_noticeWindow == null
                    || !_noticeWindow.HasDisplayedNotice && (_noticeWindow.IsClosed || _noticeWindow.IsNoticeDisplayTimedOut)))
                {
                    RetryActiveNotice("信息窗口未确认展示");
                    return;
                }
                if (_noticeWindow != null && !_noticeWindow.IsClosed) return;
                if (_activeNotice.IsFeedbackReply || _activeNotice.IsLocal && _noticeWindow?.HasDisplayedNotice == true)
                {
                    _noticeQueue.Complete(_activeNotice);
                    _activeNotice = null;
                    _noticeWindow = null;
                }
                else DeferActiveNotice();
                return;
            }
            if (_backendStatusNotices.Count > 0)
            {
                bool online = _backendStatusNotices.Dequeue();
                if (!LauncherReminderPolicy.Allows(_settings, LauncherReminderKind.BackendConnection)) return;
                try
                {
                    InfoWindowClient window = EnsureInfoWindowOnUi(LauncherReminderKind.BackendConnection, progress: false);
                    window.SetReminderKind(LauncherReminderKind.BackendConnection);
                    window.CompleteInfo(online ? InfoOutcome.Success : InfoOutcome.Warning,
                        online ? "你的大肥鱼又上线了" : "大肥鱼后端服务器离线",
                        online ? "后端服务器已恢复在线状态，所有功能均可正常使用。"
                            : "您可能无法及时收到公告与通知，不影响依靠后端的基础功能，以及DeepSeek Harness的使用。", true);
                }
                catch (Exception exception) { WriteLog("后端连接提示失败：" + DescribeException(exception)); }
                return;
            }
            ClientNoticeMessage message = _noticeQueue.TryTake(DateTimeOffset.UtcNow,
                candidate => LauncherReminderPolicy.AllowsNotice(_settings, candidate));
            if (message == null) return;
            _activeNotice = message;
            try
            {
                if (message.WasFullscreenDeferred && !message.FullscreenDeferredMetricSent
                    && !message.IsLocal && !message.IsFeedbackReply)
                {
                    message.FullscreenDeferredMetricSent = true;
                    ReportNotice(message, "deferred", null);
                }
                if (!message.IsLocal && _noticeStore.IsMessageHandled(message))
                { _noticeQueue.Complete(message); _activeNotice = null; return; }
                _noticeWindow = new InfoWindowClient(_dispatcherQueue, WriteLog, LauncherReminderPolicy.KindForNotice(message));
                _noticeWindow.NoticeAction += HandleNoticeAction;
                _noticeWindow.NoticeDisplayed += id =>
                {
                    if (_activeNotice?.Id == id && !_activeNotice.IsFeedbackReply && !_activeNotice.IsLocal)
                    {
                        _noticeStore.MarkNotificationDisplayed(_activeNotice);
                        ReportNotice(_activeNotice, "displayed", null);
                    }
                };
                _noticeWindow.Show();
                if (message.IsFeedbackReply)
                    _noticeWindow.NotifyFeedbackReply(message.Title, message.Markdown);
                else _noticeWindow.ShowNotice(message);
            }
            catch (Exception exception)
            {
                WriteLog("公告展示失败：" + DescribeException(exception));
                RetryActiveNotice(exception.Message);
            }
        }

        private void RetryActiveNotice(string reason)
        {
            if (_activeNotice == null) return;
            WriteLog("通知展示未完成，将重试（" + _activeNotice.Id + "）：" + reason);
            _noticeQueue.RetryDisplay(_activeNotice, DateTimeOffset.UtcNow);
            _activeNotice = null;
            _noticeWindow?.Close();
            _noticeWindow = null;
        }

        private void DeferActiveNotice()
        {
            if (_activeNotice == null) return;
            _noticeQueue.Defer(_activeNotice);
            _activeNotice = null;
            _noticeWindow?.Close();
            _noticeWindow = null;
        }

        private void ReportNotice(ClientNoticeMessage message, string eventName, int? index)
        {
            ClientNoticeClient client = _noticeClient;
            if (client == null || message == null || message.IsLocal || message.IsFeedbackReply) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await client.HeartbeatOnceAsync(timeout.Token);
                    await client.ReportAsync(message, eventName, index, timeout.Token);
                }
                catch (Exception exception) { WriteLog("公告回执失败：" + DescribeException(exception)); }
            });
        }

        private void HandleNoticeAction(string noticeId, int? buttonIndex)
        {
            ClientNoticeMessage message = _activeNotice;
            if (_noticeStore == null || message == null || message.Id != noticeId || !message.Validate(out _)
                || (buttonIndex.HasValue && (buttonIndex < 0 || buttonIndex >= message.Buttons.Count))) return;
            try
            {
                // Persist the user's acknowledgement before an external action or receipt can fail.
                if (!message.IsLocal)
                {
                    if (_noticeClient != null) _noticeClient.AcknowledgeAction(message, buttonIndex);
                    else _noticeStore.MarkMessageRead(message);
                }
                if (!message.IsFeedbackReply && !message.IsLocal)
                {
                    if (buttonIndex.HasValue) ReportNotice(message, "click", buttonIndex);
                    ReportNotice(message, "read", null);
                }
                if (buttonIndex.HasValue && !ExecuteNoticeButton(message, buttonIndex.Value)) return;
                _noticeQueue.Complete(message);
                _activeNotice = null;
                _noticeWindow?.Close();
                _noticeWindow = null;
            }
            catch (Exception exception) { WriteLog("公告操作失败：" + DescribeException(exception)); }
        }

        private bool ExecuteHomeNotificationAction(ClientNoticeMessage message, int buttonIndex)
        {
            if (_noticeStore == null || message == null || !message.Validate(out _)
                || buttonIndex < 0 || buttonIndex >= message.Buttons.Count)
                throw new InvalidOperationException("通知按钮内容无效，请刷新后重试。");
            if (!ExecuteNoticeButton(message, buttonIndex)) return false;
            if (!message.IsLocal)
            {
                if (_noticeClient != null) _noticeClient.AcknowledgeAction(message, buttonIndex);
                else _noticeStore.MarkMessageRead(message);
                ReportNotice(message, "click", buttonIndex);
                ReportNotice(message, "read", null);
            }
            _noticeQueue.Complete(message);
            if (_activeNotice?.Id == message.Id)
            {
                _activeNotice = null;
                _noticeWindow?.Close();
                _noticeWindow = null;
            }
            return true;
        }

        private bool ExecuteNoticeButton(ClientNoticeMessage message, int buttonIndex)
        {
            ClientNoticeButton button = message.Buttons[buttonIndex];
            if (message.IsLocal && button.LocalAction != null) button.LocalAction();
            else if (button.Action == "url" && !UrlLauncher.TryOpen(button.ActionTarget, out string error))
                throw new InvalidOperationException(error);
            else if (button.Action == "settings") ShowSettings(message.IsFeedbackReply ? "Feedback" : button.ActionTarget switch
                { "Extensions" => "Plugins", "Core" => "Service", _ => button.ActionTarget });
            else if (button.Action == "powershell")
            {
                if (ClientNoticeClient.ResolveBase(_noticeStore.LoadSettings())?.Scheme != "https")
                    throw new InvalidOperationException("PowerShell 按钮只接受 HTTPS 消息来源。");
                if (WinFormsMessageBox.Show("通知：" + message.Title + "\r\n\r\n即将运行以下 PowerShell 命令：\r\n\r\n"
                    + button.ActionTarget + "\r\n\r\n命令将以当前启动器权限运行。是否执行？", "确认运行 PowerShell",
                    WinFormsMessageBoxButtons.OKCancel, System.Windows.Forms.MessageBoxIcon.Warning,
                    System.Windows.Forms.MessageBoxDefaultButton.Button2) != WinFormsDialogResult.OK) return false;
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NoExit -EncodedCommand "
                    + Convert.ToBase64String(Encoding.Unicode.GetBytes(button.ActionTarget))) { UseShellExecute = true });
            }
            return true;
        }
        private void ExitItemClick()
        {
            if (_serviceRunning)
            {
                if (!StopService())
                {
                    ShowNotification("DSH 服务尚未完成停止，请稍后重试退出。", true, LauncherReminderKind.Service);
                    return;
                }
            }

            ExitApplication();
        }

        private void PromptForApiKeyOnFirstRun()
        {
            if (!String.IsNullOrEmpty(_apiKey) || File.Exists(_apiPromptedPath))
            {
                return;
            }

            _apiPromptTimer = _dispatcherQueue.CreateTimer();
            _apiPromptTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _apiPromptTimer.IsRepeating = false;
            _apiPromptTimer.Tick += delegate(DispatcherQueueTimer sender, object args)
            {
                sender.Stop();
                if (!String.IsNullOrEmpty(_apiKey) || File.Exists(_apiPromptedPath))
                {
                    return;
                }

                try
                {
                    File.WriteAllText(
                        _apiPromptedPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        new UTF8Encoding(false));
                }
                catch
                {
                }

                ShowApiSettings();
            };
            _apiPromptTimer.Start();
        }

        private async void ShowApiSettings()
        {
            if (_apiSettingsOpen)
            {
                return;
            }

            _apiSettingsOpen = true;
            try
            {
                WinUIApiSettingsDialog dialog = new WinUIApiSettingsDialog(_apiKey);
                WinUIApiSettingsResult settings = await dialog.ShowAsync();
                if (!settings.Confirmed)
                {
                    return;
                }

                string apiKey = settings.ApiKey;
                try
                {
                    bool apiKeyChanged = !String.Equals(_apiKey, apiKey, StringComparison.Ordinal);
                    CredentialStore.SaveApiKey(_root, apiKey);
                    _apiKey = apiKey;
                    _lastBalanceText = null;
                    _lastBalanceUpdatedUtc = DateTime.MinValue;
                    if (apiKeyChanged)
                    {
                        _balanceAlertTracker.Reset();
                    }

                    if (String.IsNullOrEmpty(_apiKey))
                    {
                        SetBalanceUnconfigured();
                    }
                    else
                    {
                        SetBalanceLoading();
                        RefreshBalanceAsync();
                    }
                }
                catch (Exception exception)
                {
                    WriteLog("API settings save failed: " + exception);
                    WinFormsMessageBox.Show(
                        "API 设置保存失败：" + exception.Message,
                        Constants.Title,
                        WinFormsMessageBoxButtons.OK,
                        WinFormsMessageBoxIcon.Error);
                }
            }
            catch (Exception exception)
            {
                WriteLog("API settings dialog failed: " + exception);
                WinFormsMessageBox.Show(
                    "无法打开 API 设置：" + exception.Message,
                    Constants.Title,
                    WinFormsMessageBoxButtons.OK,
                    WinFormsMessageBoxIcon.Error);
            }
            finally
            {
                _apiSettingsOpen = false;
            }
        }

        private void RefreshBalanceAsync()
        {
            if (String.IsNullOrEmpty(_apiKey))
            {
                SetBalanceUnconfigured();
                return;
            }

            if (Interlocked.CompareExchange(ref _balanceRequestInProgress, 1, 0) != 0)
            {
                return;
            }

            if (String.IsNullOrEmpty(_lastBalanceText))
            {
                SetBalanceLoading();
            }

            Thread balanceThread = new Thread(BalanceThreadProc);
            balanceThread.IsBackground = true;
            balanceThread.Name = "DeepSeekHarnessBalance";
            balanceThread.Start();
        }

        private void BalanceThreadProc()
        {
            BalanceResult result;
            BalanceAlertUpdate alertUpdate = null;
            try
            {
                result = DeepSeekBalanceClient.Fetch(_apiKey);
                if (result.Ok)
                {
                    alertUpdate = _balanceAlertTracker.Observe(result);

                }
            }
            catch (Exception exception)
            {
                result = new BalanceResult
                {
                    Ok = false,
                    Error = "余额查询失败：" + exception.Message
                };
            }

            WriteLog(result.Ok
                ? "Balance refreshed: " + result.Display
                : "Balance refresh failed: " + result.Error);

            InvokeOnUi(delegate()
            {
                ApplyBalanceResult(result, alertUpdate);
            });
            Interlocked.Exchange(ref _balanceRequestInProgress, 0);
        }

        private void ApplyBalanceResult(BalanceResult result, BalanceAlertUpdate alertUpdate)
        {
            if (result.Ok)
            {
                _lastBalanceDisplay = result.Display;
                _lastBalanceText = "余额：" + result.Display;
                _settingsHost?.RaiseBalanceChanged();
                _lastBalanceUpdatedUtc = result.UpdatedAtUtc;
                _balanceToolTip = "点击修改 API 设置。更新时间："
                    + result.UpdatedAtUtc.ToLocalTime().ToString("HH:mm:ss");
                if (alertUpdate != null && alertUpdate.IsCny)
                {
                    _balanceToolTip += "；今日已用：" + FormatMoney(alertUpdate.TodaySpend);
                }

                _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
                _trayMenu.SetRunning(_serviceRunning);
                UpdateTrayToolTip();

                if (alertUpdate != null && !String.IsNullOrEmpty(alertUpdate.Notification))
                {
                    ShowNotification(alertUpdate.Notification, alertUpdate.Critical, LauncherReminderKind.Balance);
                }

                return;
            }

            if (!String.IsNullOrEmpty(_lastBalanceText))
            {
                _balanceToolTip = "点击修改 API 设置。刷新失败：" + result.Error;
                _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
                return;
            }

            _lastBalanceText = "余额：查询失败（点击设置 API）";
            _settingsHost?.RaiseBalanceChanged();
            _balanceToolTip = result.Error;
            _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
        }

        private static string FormatMoney(decimal amount)
        {
            return "¥" + amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        }

        private void SetBalanceLoading()
        {
            if (String.IsNullOrEmpty(_lastBalanceText))
            {
                _lastBalanceText = "余额：正在查询...";
                _settingsHost?.RaiseBalanceChanged();
            }

            _balanceToolTip = "正在从 DeepSeek 查询余额，点击可修改 API 设置。";
            _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
        }

        private void SetBalanceUnconfigured()
        {
            _lastBalanceText = "余额：未配置（点击设置 API）";
            _settingsHost?.RaiseBalanceChanged();
            _balanceToolTip = "点击后填写 DeepSeek API Key，保存后自动刷新余额。";
            _trayMenu.SetBalance(_lastBalanceText, _balanceToolTip);
            _lastBalanceDisplay = String.Empty;
            UpdateTrayToolTip();
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                System.Reflection.Assembly assembly = System.Reflection.Assembly.GetExecutingAssembly();
                using (Stream stream = assembly.GetManifestResourceStream("AppIcon.ico"))
                {
                    if (stream != null)
                    {
                        using (Icon icon = new Icon(stream))
                        {
                            return (Icon)icon.Clone();
                        }
                    }
                }
            }
            catch
            {
            }

            return SystemIcons.Application;
        }

        private void StartupThreadProc()
        {
            _startupInProgress = true;
            WriteLog("Checking whether the service is already available.");

            // 首次拉起服务：右下角信息窗口跟着走完 启动中 -> 已启动 / 启动失败。
            ShowServiceWindow(false, "正在解析 DSH 目录与端口");

            string portFailureMessage;
            try
            {
                if (!TryPrepareServicePort(true, out portFailureMessage))
                {
                    FailStartup(portFailureMessage, false);
                    return;
                }
            }
            catch (Exception exception)
            {
                FailStartup(DescribeDshStartupCause(exception), false);
                return;
            }

            if (IsServiceReady())
            {
                ReportStartupInApplicationWindow("Local service", "Existing DSH service responded on port " + _port + ". Reusing this service.");
                WriteLog("服务已经在跑,直接接管,不再新建 node 进程。");
                _serviceStartedByUs = false;
                InspectRunningMobileUi();
                FinishSuccessfulStartup(true);
                return;
            }

            // 端口被占但 HTTP 还没响应:多半是上一次的 DSH 正在启动或正忙。
            // 这时候再起一个 node 只会撞端口,等一会儿再看。
            if (DshPortResolver.LooksLikeDsh(_port))
            {
                WriteLog("端口 " + _port + " 已被占用,等现有服务响应,不新建进程。");
                UpdateServiceWindow("等待服务就绪（" + Program.BuildServiceUrl(_port) + "）");
                string waitMessage;
                if (WaitForServiceReady(out waitMessage))
                {
                    _serviceStartedByUs = false;
                    InspectRunningMobileUi();
                    FinishSuccessfulStartup(true);
                    return;
                }

                WriteLog("等到超时现有服务还没响应:" + waitMessage);
                // Do not launch a second DSH against the same data while the first one
                // is still alive, including when a random-port preference is enabled.
                if (IsServicePortListening(_port))
                {
                    FailStartup("已有 DSH 服务长时间没有响应。请先正常退出旧服务，然后重试或从设置首页迁移数据。");
                    return;
                }
            }

            _serviceUrl = null;
            try
            {
                ReportStartupInApplicationWindow("Local service", "Starting DSH from " + _dshBin + ".");
                UpdateServiceWindow("正在拉起 DSH 服务进程");
                string startFailureMessage;
                if (!StartService(out startFailureMessage))
                {
                    FailStartup(startFailureMessage ?? "无法创建 DSH 服务进程。", startFailureMessage == null);
                    return;
                }

                UpdateServiceWindow("等待服务就绪（" + Program.BuildServiceUrl(_port) + "）");
                string failureMessage;
                if (!WaitForServiceReady(out failureMessage))
                {
                    _suppressExitNotification = true;
                    StopService();
                    FailStartup(failureMessage);
                    return;
                }

                FinishSuccessfulStartup(true);
            }
            catch (Exception exception)
            {
                _suppressExitNotification = true;
                StopService();
                WriteLog("DSH startup exception: " + RedactServiceDiagnosticSecrets(DescribeException(exception)));
                FailStartup(DescribeDshStartupCause(exception));
            }
        }

        /// <summary>端口有没有人在听。用来区分"服务在跑"和"端口被占但没响应"。</summary>
        private static bool IsServicePortListening(int port)
        {
            return DshPortResolver.IsPortListening(port);
        }

        private bool WaitForServiceReady(out string failureMessage)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(60))
            {
                if (_exiting)
                {
                    failureMessage = "启动器正在退出。";
                    return false;
                }
                if (_service != null)
                {
                    try
                    {
                        if (_service.HasExited)
                        {
                            int exitCode = _service.ExitCode;
                            WaitForServiceOutputDrain();
                            List<string> output = SnapshotServiceStartupOutput();
                            string cause = DescribeDshStartupCause(output, null);
                            WriteLog("DSH startup process exited with code " + exitCode.ToString()
                                + "; user-facing cause: " + cause
                                + "; diagnostic output: " + FindRelevantServiceDiagnostic(output));
                            failureMessage = cause;
                            return false;
                        }
                    }
                    catch
                    {
                    }
                }

                if (IsServiceReady())
                {
                    failureMessage = null;
                    return true;
                }

                Thread.Sleep(500);
            }

            WaitForServiceOutputDrain();
            List<string> timeoutOutput = SnapshotServiceStartupOutput();
            string timeoutCause = timeoutOutput.Count == 0
                ? "DSH 启动超时，服务尚未就绪。请稍后重试。"
                : DescribeDshStartupCause(timeoutOutput, null);
            WriteLog("DSH startup timed out; user-facing cause: " + timeoutCause
                + "; diagnostic output: " + FindRelevantServiceDiagnostic(timeoutOutput));
            failureMessage = timeoutCause;
            return false;
        }

        private bool TryPrepareServicePort(bool allowExistingDsh, out string failureMessage)
        {
            failureMessage = null;
            if (!IsServicePortListening(_port))
            {
                return true;
            }

            bool randomMode = String.Equals(_settings.PortMode, "Random", StringComparison.OrdinalIgnoreCase);
            bool occupiedByDsh = false;
            if (allowExistingDsh || !randomMode)
            {
                occupiedByDsh = DshPortResolver.LooksLikeDsh(_port);
                if (allowExistingDsh && occupiedByDsh) return true;
            }

            if (randomMode)
            {
                int occupiedPort = _port;
                _port = DshPortResolver.ResolveConfiguredPort(_settings, ref _randomPort);
                Program.ServicePort = _port;
                _serviceUrl = null;
                WriteLog("随机端口 " + occupiedPort.ToString() + " 已被占用，改选空闲端口 " + _port.ToString() + "。");
                return true;
            }

            if (occupiedByDsh)
            {
                failureMessage = "端口 " + _port.ToString()
                    + " 上的 DSH 服务仍在运行，已取消启动新进程。请先停止该服务，再重试。";
                WriteLog(failureMessage);
                return false;
            }

            failureMessage = "本机端口 " + _port.ToString()
                + " 已被其他程序占用，或无法确认占用者是 DSH。已取消启动 DSH，不会使用该端口。"
                + "\r\n\r\n请在设置中更换服务端口，或选择随机端口模式，然后重试。";
            WriteLog(failureMessage);
            string promptMessage = failureMessage;
            InvokeOnUi(delegate()
            {
                WinFormsDialogResult result = WinFormsMessageBox.Show(
                    promptMessage + "\r\n\r\n是否打开设置更换端口？",
                    Constants.Title,
                    WinFormsMessageBoxButtons.YesNo,
                    WinFormsMessageBoxIcon.Warning);
                if (result == WinFormsDialogResult.Yes) ShowSettings("General");
            });
            return false;
        }

        private void InspectRunningMobileUi()
        {
            // An HTTP response does not attest which DSH_HOME/profile the existing
            // service loaded. Never install, upgrade or restart it on adoption.
            WriteLog("已有 DSH 保持运行；未确认其 web profile，手机网页插件准备留到安全重启。");
        }

        private bool PrepareMobileUiForOwnedLaunch(out string failureMessage)
        {
            failureMessage = null;
            string diagnostic;
            try
            {
                UpdateServiceWindow("正在检查手机网页插件");
                var prepared = ManagedConnectionPluginsService.InspectAsync(_settings, "mobile-ui", WriteLog,
                    CancellationToken.None).GetAwaiter().GetResult();
                if (String.IsNullOrEmpty(prepared.Error))
                {
                    WriteLog(prepared.Installed ? "手机网页美化插件已安装：" + prepared.Version
                        : "手机网页美化插件未安装，可在连接页安装。");
                    return true;
                }
                diagnostic = prepared.Error;
            }
            catch (Exception exception) when (exception is IOException
                || exception is UnauthorizedAccessException || exception is InvalidOperationException
                || exception is ArgumentException || exception is System.Text.Json.JsonException
                || exception is System.Net.Http.HttpRequestException || exception is OperationCanceledException)
            {
                diagnostic = exception.Message;
            }
            // This skin is optional for ordinary PC use. A failed attestation
            // never enables phone web capabilities and must not disable the
            // user's normal desktop service (e.g. after a newer upstream SDK).
            WriteLog(RedactServiceDiagnosticSecrets("手机网页插件未就绪："
                + diagnostic + "；普通 PC 服务继续，手机网页可用性未确认。"));
            return true;
        }

        private bool StartService(out string failureMessage)
        {
            failureMessage = null;
            if (_service != null && _serviceStartedByUs && !StopService())
            {
                failureMessage = "上一次 DSH 进程或输出清理尚未完成，请重试停止后再启动。";
                return false;
            }
            lock (_serviceStartupOutputLock) _serviceStartupOutput.Clear();
            _serviceOutputThread = null;
            _serviceErrorThread = null;
            _serviceOutputEof = false;
            _serviceErrorEof = false;
            _serviceOutputCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _serviceErrorCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            string proxyError = ProxySupport.DshConfigurationError(_settings);
            if (proxyError != null) throw new InvalidOperationException(proxyError);
            if (!File.Exists(_nodePath))
            {
                throw new FileNotFoundException("找不到 Node.js：" + _nodePath, _nodePath);
            }

            if (!File.Exists(_dshBin))
            {
                throw new FileNotFoundException("找不到 DSH 入口文件：" + _dshBin, _dshBin);
            }

            if (!TryPrepareServicePort(false, out failureMessage)) return false;
            if (!PrepareMobileUiForOwnedLaunch(out failureMessage)) return false;
            // Recheck after package preparation; another process may have claimed
            // the configured port while the SDK/profile lease was busy.
            if (!TryPrepareServicePort(false, out failureMessage)) return false;

            ProcessStartInfo startInfo = new ProcessStartInfo();
            startInfo.FileName = _nodePath;
            startInfo.Arguments = Program.QuoteArgument(_dshBin)
                + " web --port "
                + _port.ToString()
                + " --no-open";
            startInfo.WorkingDirectory = _root;
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;
            startInfo.EnvironmentVariables["DSH_HOME"] = DshPluginCliService.ResolveDshHome(_settings.DshRoot);
            // Preserve local archive-deletion admission for existing installations.
            // This does not start Aries, attach a provider pipe or install Connect.
            ConnectionArchivePreload.Configure(startInfo, _dshBin, DshPluginCliService.ResolveDshHome(_settings.DshRoot),
                DshProfileService.ResolveProfileDirectory(_settings.DshRoot),
                Path.Combine(LauncherSettingsStore.DirectoryPath, "connection-plugin-packages"), WriteLog);
            // 只有用户打开「对 DSH 服务生效」时才写代理环境变量，默认不接管。
            ProxySupport.ApplyDshProcessEnvironment(startInfo, _settings);
            DshStartupCompatibility.Configure(startInfo, _root, WriteLog);

            Process process = new Process();
            process.StartInfo = startInfo;
            process.EnableRaisingEvents = true;
            process.Exited += ServiceExited;
            _suppressExitNotification = false;

            if (!process.Start())
            {
                return false;
            }

            // Retain the identity from our original process handle while Node
            // initializes, before the first listener exists or WMI catches up.
            NativeDshProcessQuery.RememberStartedProcess(process);

            int generation;
            lock (_dshDataOperationLock)
            {
                _service = process;
                _serviceStartedByUs = true;
                _serviceUrl = null;
                generation = _serviceGeneration;
            }
            WriteLog("Started elevated node process " + process.Id.ToString() + ".");
            ReportStartupInApplicationWindow("Local service", "DSH process " + process.Id + " started. Listening for readiness on port " + _port + ".");

            var outputCompleted = _serviceOutputCompleted;
            var errorCompleted = _serviceErrorCompleted;
            _serviceOutputThread = new Thread(delegate() { ReadProcessStream(process.StandardOutput, "OUT", process, generation, outputCompleted); });
            _serviceOutputThread.IsBackground = true;
            _serviceOutputThread.Start();

            _serviceErrorThread = new Thread(delegate() { ReadProcessStream(process.StandardError, "ERR", process, generation, errorCompleted); });
            _serviceErrorThread.IsBackground = true;
            _serviceErrorThread.Start();

            return true;
        }

        private void ReadProcessStream(StreamReader reader, string prefix, Process process, int generation,
            TaskCompletionSource completed = null)
        {
            try
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lock (_dshDataOperationLock)
                    {
                        // A stale generation suppresses publication, but must
                        // keep draining the actual pipe until EOF.
                        if (generation != _serviceGeneration || !Object.ReferenceEquals(process, _service)) continue;
                        CaptureServiceUrl(line);
                    }
                    string safeLine = RedactServiceDiagnosticSecrets(line);
                    lock (_serviceStartupOutputLock)
                    {
                        if (_serviceStartupOutput.Count >= 200) _serviceStartupOutput.Dequeue();
                        _serviceStartupOutput.Enqueue(safeLine.Length > 2000 ? safeLine.Substring(0, 2000) : safeLine);
                    }
                    WriteLog(prefix + " " + safeLine);
                }
                lock (_dshDataOperationLock)
                {
                    if (prefix == "OUT") _serviceOutputEof = true;
                    else _serviceErrorEof = true;
                }
                completed?.TrySetResult();
            }
            catch (Exception exception)
            {
                completed?.TrySetException(new IOException("DSH output did not reach EOF.", exception));
                WriteLog(prefix + " stream read failed: " + exception.GetType().Name);
            }
        }

        private string CurrentServiceEntry()
        {
            if (_exiting || !_serviceRunning || _startupInProgress || _port <= 0) return null;
            int port = _port;
            string entry = _serviceUrl;
            if (ServicePageUrl.IsUsable(entry, port))
            {
                if (!entry.Contains('?')) return entry;
                var owner = _service;
                try
                {
                    if (!_serviceStartedByUs || owner == null || owner.HasExited
                        || !DshPortResolver.LooksLikeDsh(port) || _serviceUrl != entry
                        || !ReferenceEquals(owner, _service) || port != _port) return null;
                }
                catch (InvalidOperationException) { return null; }
                return entry;
            }
            if (_serviceStartedByUs && DateTime.UtcNow - _startupServiceReadyUtc < TimeSpan.FromSeconds(3))
                return null;
            return Program.BuildServiceUrl(port);
        }

        private void CaptureServiceUrl(string line)
        {
            // Only the active child's announced entry on our selected port may bootstrap login.
            // Independent browser and model clients each need the root exchange.
            if (!ServicePageUrl.TryReadAnnouncement(line, _port, out string value)) return;
            if (_serviceUrl?.Contains('?') == true && !value.Contains('?')) return;
            _serviceUrl = value;
            try
            {
                File.WriteAllText(_lastUrlPath, ServicePageUrl.StripToken(value), new UTF8Encoding(false));
            }
            catch (Exception exception)
            {
                WriteLog("Could not save the service URL: " + DescribeException(exception));
            }
        }

        private static string RedactSensitiveUrl(string line)
        {
            if (String.IsNullOrEmpty(line))
            {
                return line;
            }

            return Regex.Replace(
                line,
                @"(?i)([?&]token=)[^\s&""']+",
                "$1<redacted>");
        }

        private List<string> SnapshotServiceStartupOutput()
        {
            lock (_serviceStartupOutputLock) return _serviceStartupOutput.ToList();
        }

        private void WaitForServiceOutputDrain()
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(900);
            Thread[] readers = { _serviceOutputThread, _serviceErrorThread };
            foreach (Thread reader in readers)
            {
                if (reader == null || reader == Thread.CurrentThread) continue;
                int remaining = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remaining == 0) break;
                try { reader.Join(remaining); }
                catch { }
            }
        }

        private string DescribeDshStartupCause(Exception exception)
        {
            return DescribeDshStartupCause(SnapshotServiceStartupOutput(), exception);
        }

        private string DescribeDshStartupCause(List<string> output, Exception exception)
        {
            return DshStartupDiagnostics.Describe(output, exception, _port, _nodePath);
        }

        private static string FindRelevantServiceDiagnostic(List<string> output)
        {
            return DshStartupDiagnostics.FindRelevant(output);
        }

        private static string RedactServiceDiagnosticSecrets(string line)
        {
            if (String.IsNullOrEmpty(line)) return line;
            string safe = RedactSensitiveUrl(line);
            safe = Regex.Replace(safe, @"(?i)(\bBearer\s+)[A-Za-z0-9._~+/-]{8,}=*", "$1<redacted>");
            safe = Regex.Replace(safe,
                @"(?i)([?&](?:[A-Z0-9_-]*_)?(?:access[_-]?token|api[_-]?key|apikey|secret|password|authorization|_authToken|key)=)[^\s&""'<>]+",
                "$1<redacted>");
            safe = Regex.Replace(safe,
                @"(?i)(\b(?:[A-Z0-9_-]+_)?(?:access[_-]?token|token|api[_-]?key|apikey|secret|password|authorization|_authToken|key)\b[""']?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,}]+)",
                "$1\"<redacted>\"");
            safe = Regex.Replace(safe, @"(?i)\b(?:sk|ds|ghp|github_pat)-[A-Za-z0-9_-]{12,}\b", "<redacted>");
            return safe;
        }

        private void ServiceExited(object sender, EventArgs eventArgs)
        {
            if (_suppressExitNotification)
            {
                return;
            }

            int generation;
            lock (_dshDataOperationLock)
            {
                if (!Object.ReferenceEquals(sender, _service)) return;
                InvalidateServicePageRequests();
                generation = _serviceGeneration;
                _serviceRunning = false;
                _serviceUrl = null;
            }
            WriteLog("Service process exited.");
            InvokeOnUi(delegate()
            {
                if (_exiting || generation != _serviceGeneration)
                {
                    return;
                }

                SetTrayState(false, Constants.Title + " 已停止");
            });
        }

        private void FinishSuccessfulStartup(bool openPage)
        {
            _serviceRunning = true;
            _startupServiceReadyUtc = DateTime.UtcNow;
            WriteLog("Service is ready.");

            // 服务 HTTP 已经通了就算成功，信息窗口收绿勾；带 token 的地址慢慢等不影响结论。
            FinishServiceWindow(
                true,
                _serviceWindowRestarting
                    ? "已重新就绪，页面可以继续访问"
                    : "已就绪，可以正常访问");

            int generation = Volatile.Read(ref _serviceGeneration);
            _startupInProgress = false;
            InvokeOnUi(delegate()
            {
                if (_exiting || generation != _serviceGeneration || !_serviceRunning || _startupInProgress) return;
                SetTrayState(true, Constants.Title + " 正在运行");
                QueueApplicationWindowRecovery(generation);
                string pendingUpdate = _pendingUpdateNotification;
                _pendingUpdateNotification = String.Empty;
                if (!String.IsNullOrWhiteSpace(pendingUpdate))
                {
                    ShowNotification(pendingUpdate, false, LauncherReminderKind.Update);
                }

                if (openPage || _pendingOpenAfterStartup)
                {
                    // 带自启参数时(开机自启)只驻留托盘并弹气泡,不自动拉起浏览器
                    if (Program.NoBrowser)
                    {
                        _pendingOpenAfterStartup = false;
                        WriteLog("Browser page suppressed (no-browser startup argument).");
                    }
                    else
                    {
                        QueueAutoOpenPage();
                    }
                }
            });
        }

        private void QueueAutoOpenPage()
        {
            _autoOpenPageTimer?.Stop();
            if (_exiting) return;
            _pendingOpenAfterStartup = true;
            string currentUrl = CurrentServiceEntry();
            int generation = Volatile.Read(ref _serviceGeneration);
            if (_serviceRunning && !_startupInProgress && !_dshUpdateInProgress && !_openPageProbeInProgress
                && ServicePageUrl.IsUsable(currentUrl, _port))
            {
                if (TryOpenCurrentServicePage(currentUrl, generation, _port)) return;
            }
            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            DispatcherQueueTimer timer = _dispatcherQueue.CreateTimer();
            _autoOpenPageTimer = timer;
            timer.Interval = TimeSpan.FromMilliseconds(200);
            timer.IsRepeating = true;
            timer.Tick += delegate(DispatcherQueueTimer sender, object args)
            {
                if (_exiting || !_pendingOpenAfterStartup || !Object.ReferenceEquals(sender, _autoOpenPageTimer))
                {
                    sender.Stop();
                    return;
                }
                // Installation/restart time is not part of the ready-service token budget.
                if (!_serviceRunning || _startupInProgress || _dshUpdateInProgress)
                {
                    deadline = DateTime.UtcNow.AddSeconds(25);
                    return;
                }
                if (_openPageProbeInProgress) return;
                if (DateTime.UtcNow >= deadline)
                {
                    sender.Stop();
                    WriteLog("Token URL was not ready before automatic page-open timeout.");
                    _pendingOpenAfterStartup = false;
                    ReportStartupInApplicationWindow("对话页面连接超时", "本地服务没有返回可用的页面地址，请重启 DSH 后重试。", true);
                    return;
                }

                int currentGeneration = Volatile.Read(ref _serviceGeneration);
                int port = _port;
                string url = CurrentServiceEntry();

                if (!ServicePageUrl.IsUsable(url, port))
                {
                    return;
                }

                TryOpenCurrentServicePage(url, currentGeneration, port);
            };
            timer.Start();
        }

        private void FailStartup(string message, bool showRecovery = true)
        {
            _startupInProgress = false;
            _pendingUpdateNotification = String.Empty;
            WriteLog("Startup failed: " + message);
            // 窗口只显示简短原因，完整输出和退出详情留在 launcher.log。
            FinishServiceWindow(false, message);
            InvokeOnUi(delegate()
            {
                SetTrayState(false, Constants.Title + " 启动失败");

                // Keep the tray alive for recovery. A delayed exit could interrupt
                // a retry, a folder picker, or a migration started from settings.
                if (!showRecovery || Program.NoBrowser || _exiting || _migrationShowing
                    || _startupInProgress || _dshDataTransferInProgress) return;
                ShowSettings("Service");
            });
        }

        private void SetTrayState(bool running, string tooltip)
        {
            _serviceRunning = running;
            _trayMenu.SetRunning(running);
            _trayIcon.UpdateTip(tooltip);
            UpdateTrayToolTip();
            if (_settingsHost != null)
            {
                _settingsHost.RaiseServiceStateChanged();
            }
        }

        private void UpdateTrayToolTip()
        {
            if (!_serviceRunning)
            {
                return;
            }

            string tooltip = "DSH运行中";
            if (!String.IsNullOrWhiteSpace(_lastBalanceDisplay))
            {
                tooltip += " · 剩余 "
                    + _lastBalanceDisplay.Replace('¥', '￥');
            }

            _trayIcon.UpdateTip(tooltip);
        }

        private void OpenServicePage()
        {
            WriteLog("Open page requested.");
            if (_dshWindow != null && !_dshWindow.IsClosed) _dshWindow.Activate();
            _autoOpenPageTimer?.Stop();
            _pendingOpenAfterStartup = false;
            if (_startupInProgress || _dshUpdateInProgress || !_serviceRunning)
            {
                if (_startupInProgress || _dshUpdateInProgress)
                {
                    _pendingOpenAfterStartup = true;
                    return;
                }

                WinFormsMessageBox.Show(
                    "DSH 服务当前没有运行。请使用“重启 DSH 服务”重新启动。",
                    Constants.Title,
                    WinFormsMessageBoxButtons.OK,
                    WinFormsMessageBoxIcon.Warning);
                return;
            }

            int requestId, generation, port;
            lock (_dshDataOperationLock)
            {
                if (_openPageProbeInProgress) return;
                if (_exiting || _startupInProgress || _dshUpdateInProgress || !_serviceRunning)
                {
                    if (!_exiting) _pendingOpenAfterStartup = true;
                    return;
                }
                _openPageProbeInProgress = true;
                requestId = ++_openPageRequestId;
                generation = _serviceGeneration;
                port = _port;
            }
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                bool ready = false;
                string cachedUrl = null;
                try
                {
                    ready = IsServiceReady(port);
                    if (!_serviceStartedByUs) cachedUrl = Program.ReadLastUrl();
                }
                catch (Exception exception)
                {
                    WriteLog("Page readiness probe failed: " + exception.GetType().Name);
                }
                InvokeOnUi(delegate()
                {
                    lock (_dshDataOperationLock)
                    {
                        if (requestId != _openPageRequestId) return;
                        _openPageProbeInProgress = false;
                        if (_exiting || generation != _serviceGeneration || port != _port
                            || _startupInProgress || _dshUpdateInProgress || !_serviceRunning) return;
                    }
                    if (!ready)
                    {
                        WinFormsMessageBox.Show(
                            "DSH 服务当前没有响应。请使用“重启 DSH 服务”。",
                            Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Warning);
                        return;
                    }
                    string url = CurrentServiceEntry();
                    if (!ServicePageUrl.IsUsable(url, port) && !_serviceStartedByUs) url = cachedUrl;
                    if (!ServicePageUrl.IsUsable(url, port))
                    {
                        WinFormsMessageBox.Show(
                            "还没收到 DSH 的本机登录地址，请稍后再试。若仍打不开，请重启 DSH 服务。",
                            Constants.Title, WinFormsMessageBoxButtons.OK, WinFormsMessageBoxIcon.Information);
                        return;
                    }
                    WriteLog("Opening page: " + RedactSensitiveUrl(url));
                    TryOpenCurrentServicePage(url, generation, port);
                });
            });
        }

        private void RestartThreadProc(bool preserveVersionChangeProgress = false, bool dshUpdateOwner = false, bool startupClaimed = false,
            string dshCompletionTitle = null)
        {
            if (!startupClaimed && !TryBeginServiceRestart(dshUpdateOwner)) return;
            WriteLog("Restart requested.");

            // 服务本来在跑 = 重启；本来停着（比如「强行终止」之后又点启动）= 启动。
            bool restarting = _serviceRunning;

            // 重启路径（托盘菜单 / 设置页插件区 / 插件自更新 / DSH 更新后）统一在这里
            // 拉起右下角信息窗口：重启中 -> 已重启 / 重启失败。
            string initialDetail = dshUpdateOwner ? "正在启动 DSH…" : restarting
                ? "正在停止旧的 DSH 服务"
                : "正在解析 DSH 目录与端口";
            if (preserveVersionChangeProgress || dshUpdateOwner)
                UpdateWindow(preserveVersionChangeProgress ? "正在更换版本" : "正在更新 DSH", initialDetail, dshUpdateOwner ? 98 : -1);
            else
                ShowServiceWindow(restarting, initialDetail);
            try
            {
                bool hadOwnedService = _service != null && _serviceStartedByUs;
                if (!StopService() && (hadOwnedService || IsServicePortListening(_port)))
                {
                    FailRestart("旧 DSH 服务尚未完成停止或输出清理，请重试后再启动。");
                    return;
                }
                ReloadConfiguredPaths();
                bool found;
                bool deferred;
                _port = DshPortResolver.Resolve(
                    _root,
                    _settings,
                    ref _randomPort,
                    out found,
                    out deferred);
                Program.ServicePort = _port;
                _serviceUrl = null;
                _suppressExitNotification = false;
                _startupInProgress = true;

                string startDetail = dshUpdateOwner ? "正在启动 DSH…" : restarting
                    ? "已停止旧进程，正在重新拉起"
                    : "正在拉起 DSH 服务进程";
                if (preserveVersionChangeProgress || dshUpdateOwner)
                    UpdateWindow(preserveVersionChangeProgress ? "正在更换版本" : "正在更新 DSH", startDetail, dshUpdateOwner ? 98 : -1);
                else
                    UpdateServiceWindow(startDetail);
                string startFailureMessage;
                if (!StartService(out startFailureMessage))
                {
                    FailRestart(startFailureMessage ?? "无法重新创建 DSH 服务进程。");
                    return;
                }

                string readyDetail = dshUpdateOwner ? "正在启动 DSH…"
                    : "等待服务就绪（" + Program.BuildServiceUrl(_port) + "）";
                if (preserveVersionChangeProgress || dshUpdateOwner)
                    UpdateWindow(preserveVersionChangeProgress ? "正在更换版本" : "正在更新 DSH", readyDetail, dshUpdateOwner ? 98 : -1);
                else
                    UpdateServiceWindow(readyDetail);
                string failureMessage;
                if (!WaitForServiceReady(out failureMessage))
                {
                    _suppressExitNotification = true;
                    StopService();
                    FailRestart(failureMessage);
                    return;
                }

                if (dshUpdateOwner) UpdateWindow(dshCompletionTitle ?? "DSH 更新完成", "服务已就绪", 100);
                FinishSuccessfulStartup(false);
            }
            catch (Exception exception)
            {
                _suppressExitNotification = true;
                StopService();
                WriteLog("DSH restart exception: " + RedactServiceDiagnosticSecrets(DescribeException(exception)));
                FailRestart(DescribeDshStartupCause(exception));
            }
        }

        private void ReloadConfiguredPaths()
        {
            if (!String.IsNullOrWhiteSpace(_settings.DshRoot))
            {
                string marker = Path.Combine(
                    _settings.DshRoot,
                    @"node_modules\@deepseek-ai\dsh\lib\bin.js");
                if (File.Exists(marker))
                {
                    _root = _settings.DshRoot;
                    _dshBin = marker;
                }
            }

            if (!String.IsNullOrWhiteSpace(_settings.NodePath)
                && File.Exists(_settings.NodePath))
            {
                _nodePath = _settings.NodePath;
            }

            string logDirectory = Path.Combine(_root, "logs");
            Directory.CreateDirectory(logDirectory);
            _lastUrlPath = Path.Combine(logDirectory, "last-url.txt");
            _balanceAlertTracker = new DeepSeekBalanceAlertTracker(
                Path.Combine(_root, @".dsh\launcher-alerts.json"),
                Path.Combine(_root, @".dsh\.dshw-usage.json"),
                _settings);
        }

        private void FailRestart(string message)
        {
            _startupInProgress = false;
            _pendingUpdateNotification = String.Empty;
            WriteLog("Restart failed: " + message);
            // 重启使用同一服务就绪检查，保留失败详情中的换行。
            FinishServiceWindow(false, message);
            InvokeOnUi(delegate()
            {
                SetTrayState(false, Constants.Title + " 重启失败");
            });
        }

        private void ShowNotification(string message, bool critical, LauncherReminderKind kind = LauncherReminderKind.General)
        {
            if (!NotificationService.Show(message, critical, kind))
            {
                WriteLog("信息窗通知排队失败：" + message);
            }
        }

        private bool StopService()
        {
            lock (_dshDataOperationLock)
            {
                InvalidateServicePageRequests();
                _serviceRunning = false;
            }
            Process owned = _service;
            if (owned != null && _serviceStartedByUs)
            {
                try
                {
                    _suppressExitNotification = true;
                    if (!owned.HasExited) owned.Kill(entireProcessTree: true);
                    if (!owned.WaitForExit(5000))
                    {
                        WriteLog("DSH 进程尚未退出，保留运行句柄以便重试停止。");
                        return false;
                    }
                    DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                    Task[] streams = new[] { _serviceOutputCompleted?.Task, _serviceErrorCompleted?.Task };
                    if (streams.Any(task => task == null)) return false;
                    if (!Task.WhenAll(streams).Wait(TimeSpan.FromSeconds(5)))
                    {
                        WriteLog("DSH 输出流尚未到达 EOF，保留运行句柄以便重试清理。");
                        return false;
                    }
                    foreach (Thread reader in new[] { _serviceOutputThread, _serviceErrorThread })
                    {
                        if (reader == null || reader == Thread.CurrentThread) continue;
                        int remaining = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                        if (remaining == 0 || !reader.Join(remaining))
                        {
                            WriteLog("DSH 输出流尚未完成，保留运行句柄以便重试清理。");
                            return false;
                        }
                    }
                    if (!_serviceOutputEof || !_serviceErrorEof || IsServicePortListening(_port))
                    {
                        WriteLog("DSH 输出结束或监听关闭尚未确认，未报告停止成功。");
                        return false;
                    }
                    lock (_dshDataOperationLock)
                    {
                        if (Object.ReferenceEquals(_service, owned))
                        {
                            _service = null;
                            _serviceStartedByUs = false;
                        }
                    }
                    owned.Dispose();
                    return true;
                }
                catch (Exception exception)
                {
                    WriteLog("Owned DSH cleanup failed: " + exception.GetType().Name);
                    return false;
                }
            }
            int processId = 0;
            if (_service != null)
            {
                try
                {
                    if (!_service.HasExited)
                    {
                        processId = _service.Id;
                    }
                }
                catch
                {
                }
            }

            if (processId <= 0)
            {
                processId = FindDshListenerProcessId();
            }

            if (processId <= 0)
            {
                _serviceRunning = false;
                return false;
            }

            try
            {
                WriteLog("Force stopping process tree " + processId.ToString() + ".");
                string taskkill = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "taskkill.exe");

                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = taskkill;
                startInfo.Arguments = "/PID " + processId.ToString() + " /T /F";
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;
                startInfo.WindowStyle = ProcessWindowStyle.Hidden;

                using (Process killer = Process.Start(startInfo))
                {
                    if (killer != null)
                    {
                        killer.WaitForExit(5000);
                    }
                }

                WaitForPortToClose(5000);
                if (IsServicePortListening(_port))
                {
                    WriteLog("DSH 监听尚未关闭，未报告停止成功。");
                    return false;
                }
                _suppressExitNotification = true;
                _serviceRunning = false;
                _service = null;
                return true;
            }
            catch (Exception exception)
            {
                WriteLog("Stop failed: " + DescribeException(exception));
                return false;
            }
        }

        private int FindDshListenerProcessId()
        {
            return DshPortResolver.FindDshListenerProcessId(_port);
        }

        private void WaitForPortToClose(int timeoutMilliseconds)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsServicePortListening(_port))
                {
                    return;
                }

                Thread.Sleep(200);
            }
        }

        private bool IsServiceReady()
        {
            return IsServiceReady(_port);
        }

        private bool IsServiceReady(int port)
        {
            if (!DshPortResolver.LooksLikeDsh(port)) return false;

            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(Program.BuildServiceUrl(port));
                request.Method = "GET";
                request.Timeout = 900;
                request.ReadWriteTimeout = 900;
                request.AllowAutoRedirect = true;
                request.Proxy = null;

                using (WebResponse response = request.GetResponse())
                {
                    return response != null;
                }
            }
            catch (WebException exception)
            {
                if (exception.Response != null)
                {
                    exception.Response.Close();
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private bool IsDshDataInUse()
        {
            lock (_dshDataOperationLock)
                return _serviceRunning || _startupInProgress || _startupUpdateFlow || _dshUpdateInProgress
                    || _pluginUpdateInProgress != 0 || _updateInProgress || _installerUpdateInProgress != 0
                    || _backgroundStartupCheckFlow || _dshDataTransferInProgress || _exiting
                    || IsServicePortListening(_port);
        }

        private bool TryBeginDshDataTransfer()
        {
            lock (_dshDataOperationLock)
            {
                if (IsDshDataInUse()) return false;
                _dshDataTransferInProgress = true;
                return true;
            }
        }

        private void ServiceMonitorThreadProc()
        {
            int stoppedSamples = 0;
            int runningSamples = 0;
            while (!_exiting)
            {
                Thread.Sleep(1500);
                if (_exiting
                    || _startupInProgress
                    || _updateInProgress
                    || _dshUpdateInProgress
                    || _dshDataTransferInProgress)
                {
                    stoppedSamples = 0;
                    runningSamples = 0;
                    continue;
                }

                int generation = Volatile.Read(ref _serviceGeneration);
                bool running = IsServiceReady();
                if (running == _serviceRunning)
                {
                    stoppedSamples = 0;
                    runningSamples = 0;
                    continue;
                }

                if (running)
                {
                    runningSamples++;
                    stoppedSamples = 0;
                }
                else
                {
                    stoppedSamples++;
                    runningSamples = 0;
                }

                int samples = running ? runningSamples : stoppedSamples;
                if (samples < 2 || samples < LauncherStartupPolicy.SamplesBeforeTransition(
                    running, !running && DshPortResolver.LooksLikeDsh(_port)))
                {
                    continue;
                }

                stoppedSamples = 0;
                runningSamples = 0;
                WriteLog(
                    "Service monitor observed state: "
                    + (running ? "running" : "stopped"));
                InvokeOnUi(delegate()
                {
                    if (LauncherStartupPolicy.AcceptObservation(generation, _serviceGeneration,
                        _exiting, _startupInProgress, _updateInProgress || _dshUpdateInProgress, _dshDataTransferInProgress))
                        ApplyObservedServiceState(running);
                });
            }
        }

        private void ApplyObservedServiceState(bool running)
        {
            if (_exiting || _serviceRunning == running)
            {
                return;
            }

            if (!running)
            {
                // 走到这里说明我们是「看着它还活着」的时候它自己没了 —— 强行终止和正常停止
                // 都会先把 _serviceRunning 置 false，不会进这个分支。
                string reason = DescribeUnexpectedExit();
                lock (_dshDataOperationLock)
                {
                    InvalidateServicePageRequests();
                    // Preserve owned handles until StopService verifies exit,
                    // both stream EOFs and listener cleanup.
                    if (!_serviceStartedByUs) _service = null;
                }
                WriteLog("DSH 服务异常退出：" + reason);
                WarnServiceWindow("DSH 服务异常退出", ShortenServiceMessage(reason));
            }

            SetTrayState(
                running,
                Constants.Title + (running ? " 正在运行" : " 已停止"));
        }

        private void InvokeOnUi(Action action)
        {
            try
            {
                _dispatcherQueue.TryEnqueue(() => action());
            }
            catch
            {
            }
        }

        private void WriteLog(string message)
        {
            LauncherLog.Write(_logPath, "[thread=" + Thread.CurrentThread.ManagedThreadId
                + " caller=" + LauncherLog.CallerLocation() + "] " + message);
        }

        private DshWindow _dshWindow;
        private string _dshWindowOrigin;
        private DispatcherQueueTimer _windowRecoveryTimer;

        private void QueueApplicationWindowRecovery(int generation)
        {
            _windowRecoveryTimer?.Stop();
            DshWindow window = _dshWindow;
            if (window == null || window.IsClosed) return;
            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            DispatcherQueueTimer timer = _dispatcherQueue.CreateTimer();
            _windowRecoveryTimer = timer;
            timer.Interval = TimeSpan.FromMilliseconds(200);
            timer.Tick += delegate
            {
                if (_exiting || generation != _serviceGeneration || !ReferenceEquals(window, _dshWindow))
                {
                    timer.Stop();
                    return;
                }
                if (DateTime.UtcNow >= deadline)
                {
                    timer.Stop();
                    window.ReportStartup("Page connection timed out", "DSH is running but its authenticated page address is unavailable. Retry restarting DSH.", true);
                    return;
                }
                if (!_serviceRunning || _startupInProgress || _dshUpdateInProgress) return;
                string url = CurrentServiceEntry();
                if (!ServicePageUrl.IsUsable(url, _port) && !_serviceStartedByUs) url = Program.ReadLastUrl();
                if (!ServicePageUrl.IsUsable(url, _port)) return;
                timer.Stop();
                OpenApplicationWindow(url, window);
            };
            timer.Start();
        }

        internal void OpenApplicationWindow(string url, DshWindow expectedWindow = null)
        {
            int generation = Volatile.Read(ref _serviceGeneration);
            InvokeOnUi(delegate
            {
                if (_exiting || generation != _serviceGeneration || !ServicePageUrl.IsUsable(url, _port)
                    || !_serviceRunning || _startupInProgress || _dshUpdateInProgress
                    || (expectedWindow != null && !ReferenceEquals(expectedWindow, _dshWindow))) return;
                try
                {
                    string origin = new Uri(url).GetLeftPart(UriPartial.Authority);
                    if (_dshWindow != null && _dshWindowOrigin != null
                        && !String.Equals(_dshWindowOrigin, origin, StringComparison.OrdinalIgnoreCase))
                    {
                        _dshWindow.Close();
                        _dshWindow = null;
                    }
                    if (_dshWindow == null)
                    {
                        DshWindow window = new DshWindow(url, _settings, WriteLog, Program.OpenBrowserPage,
                            () => ShowSettings("General"),
                            () => CheckUpdatesFromWindow("启动器/安装器"),
                            () => CheckUpdatesFromWindow("DSH"),
                            () => CheckUpdatesFromWindow("插件"),
                            RestartFromApplicationWindow,
                            OpenServerSettingsFromApplicationWindow, OpenAboutFromApplicationWindow);
                        _dshWindow = window;
                        _dshWindowOrigin = origin;
                        window.SetOnlinePresence(_noticePresence);
                        UpdatePresencePolling();
                        window.Closed += delegate
                        {
                            if (ReferenceEquals(_dshWindow, window))
                            {
                                _windowRecoveryTimer?.Stop();
                                _dshWindow = null;
                                _dshWindowOrigin = null;
                                UpdatePresencePolling();
                            }
                        };
                    }
                    else
                    {
                        _dshWindowOrigin = origin;
                        _dshWindow.Navigate(url);
                    }
                    _dshWindow.Activate();
                }
                catch (Exception exception)
                {
                    WriteLog("Application window failed: " + exception.GetType().Name);
                    _dshWindow?.Close();
                    _dshWindow = null;
                    Program.OpenBrowserPage(url);
                }
            });
        }

        private void ExitApplication()
        {
            if (_exiting)
            {
                return;
            }

            _exiting = true;
            if (_serviceStartedByUs && _service != null && !StopService())
            {
                _exiting = false;
                WriteLog("DSH 退出清理尚未完成，保留进程句柄供重试。");
                ShowNotification("DSH 服务尚未完成停止，请稍后重试退出。", true, LauncherReminderKind.Service);
                return;
            }
            _windowRecoveryTimer?.Stop();
            _dshWindow?.Close();
            _dshWindow = null;
            _pendingOpenAfterStartup = false;
            _autoOpenPageTimer?.Stop();
            lock (_dshDataOperationLock) InvalidateServicePageRequests();
            StopDeveloperFeedbackNotifications();
            InfoWindowClient.CloseAllAndWait(_launcherUpdateRestartPending ? _infoWindow?.Session : null);
            try
            {
                _balanceTimer.Stop();
                _noticeTimer?.Stop();
                _noticeWindow?.Close();
                if (_feedbackReplyStop != null)
                {
                    _feedbackReplyStop.Cancel();
                    try { _feedbackReplyTask?.GetAwaiter().GetResult(); } catch { }
                    _feedbackReplyStop.Dispose();
                    _feedbackReplyStop = null;
                    _feedbackReplyTask = null;
                    _feedbackReplyClient?.Dispose();
                    _feedbackReplyClient = null;
                }
                if (_noticeClient != null)
                {
                    try { _noticeClient.StopAsync().GetAwaiter().GetResult(); } catch { }
                    _noticeClient = null;
                }
                if (_noticeHttp != null) { _noticeHttp.Dispose(); _noticeHttp = null; }
                if (!_launcherUpdateRestartPending) _infoWindow?.Close();
                _settingsWindow = null;
                _settingsHost = null;

                if (_openPageWait != null)
                {
                    _openPageWait.Unregister(null);
                }

                _trayMenu.Close();
                NotificationService.Shutdown();
                _trayIcon.Dispose();
                WriteLog("Launcher stopped.");
                if (_appIcon != null && !ReferenceEquals(_appIcon, SystemIcons.Application))
                {
                    _appIcon.Dispose();
                }
            }
            catch
            {
            }

            // WinUI 3 的 Application.Exit 会继续走原生窗口销毁链，
            // 在部分机器上仍会触发不可捕获的 0xc0000005。
            // 自己的资源已经清理完，直接结束进程，避免进入这条原生退出路径。
            LauncherAppearance.BeginShutdown();
            Environment.Exit(0);
        }

    }

    internal sealed class WinUIApiSettingsResult
    {
        public bool Confirmed { get; set; }
        public string ApiKey { get; set; }
    }

    internal sealed class WinUIApiSettingsDialog
    {
        private readonly WinUIWindow _window;
        private readonly Microsoft.UI.Xaml.Controls.PasswordBox _apiKeyBox;
        private readonly Microsoft.UI.Xaml.Controls.CheckBox _showKeyCheckBox;
        private readonly TaskCompletionSource<WinUIApiSettingsResult> _completion =
            new TaskCompletionSource<WinUIApiSettingsResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _completed;

        public WinUIApiSettingsDialog(string currentApiKey)
        {
            _window = new WinUIWindow();
            _window.Title = "Dafeiyu-Go API 设置";
            _window.AppWindow.IsShownInSwitchers = true;

            OverlappedPresenter presenter = _window.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            _apiKeyBox = new Microsoft.UI.Xaml.Controls.PasswordBox();
            _showKeyCheckBox = new Microsoft.UI.Xaml.Controls.CheckBox();

            Grid root = new Grid
            {
                Padding = new Thickness(26, 22, 26, 22),
                RowSpacing = 12,
                Background = GetDialogBackground()
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock heading = new TextBlock
            {
                Text = "DeepSeek API Key",
                FontSize = 22,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            TextBlock description = new TextBlock
            {
                Text = "用于查询 DeepSeek 账户余额。Key 会保存到启动器自己的 Windows 加密凭据文件；未设置时读取 DSH 凭据。",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.76
            };
            Grid.SetRow(description, 1);
            root.Children.Add(description);

            _apiKeyBox.Password = currentApiKey ?? String.Empty;
            _apiKeyBox.PlaceholderText = "sk-...";
            _apiKeyBox.PasswordRevealMode = PasswordRevealMode.Hidden;
            _apiKeyBox.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
            _apiKeyBox.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
            Grid.SetRow(_apiKeyBox, 2);
            root.Children.Add(_apiKeyBox);

            _showKeyCheckBox.Content = "显示 API Key";
            _showKeyCheckBox.Checked += delegate
            {
                _apiKeyBox.PasswordRevealMode = PasswordRevealMode.Visible;
            };
            _showKeyCheckBox.Unchecked += delegate
            {
                _apiKeyBox.PasswordRevealMode = PasswordRevealMode.Hidden;
            };
            Grid.SetRow(_showKeyCheckBox, 3);
            root.Children.Add(_showKeyCheckBox);

            HyperlinkButton credentialLink = new HyperlinkButton
            {
                Content = "打开 DeepSeek API Keys 页面",
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                Padding = new Thickness(0)
            };
            credentialLink.Click += delegate
            {
                string openError;
                if (!UrlLauncher.TryOpen(
                    "https://platform.deepseek.com/api_keys",
                    out openError))
                {
                    // 打不开就得说话,别让用户对着一个没反应的按钮发呆
                    WinFormsMessageBox.Show(
                        "没能打开浏览器。\r\n\r\n网址（可以手动复制）：\r\n"
                        + "https://platform.deepseek.com/api_keys"
                        + "\r\n\r\n原因：" + openError,
                        Constants.Title,
                        WinFormsMessageBoxButtons.OK,
                        WinFormsMessageBoxIcon.Warning);
                }
            };
            Grid.SetRow(credentialLink, 4);
            root.Children.Add(credentialLink);

            StackPanel buttons = new StackPanel
            {
                Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right
            };

            Microsoft.UI.Xaml.Controls.Button clearButton = CreateButton("清空", false);
            clearButton.Click += delegate
            {
                _apiKeyBox.Password = String.Empty;
                Complete(true, String.Empty);
            };

            Microsoft.UI.Xaml.Controls.Button cancelButton = CreateButton("取消", false);
            cancelButton.Click += delegate
            {
                Complete(false, String.Empty);
            };

            Microsoft.UI.Xaml.Controls.Button saveButton = CreateButton("保存", true);
            saveButton.Click += delegate
            {
                Complete(true, _apiKeyBox.Password.Trim());
            };

            buttons.Children.Add(clearButton);
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(saveButton);
            Grid.SetRow(buttons, 6);
            root.Children.Add(buttons);

            _apiKeyBox.Loaded += delegate
            {
                _apiKeyBox.Focus(FocusState.Programmatic);
            };
            _window.Content = root;
            _window.Closed += delegate
            {
                Complete(false, String.Empty, false);
            };
        }

        public Task<WinUIApiSettingsResult> ShowAsync()
        {
            try
            {
                // 顺序很重要:先 Activate 让它成为真窗口,再摆位置、再抢前台。
                // 有些机器(尤其 Win10)只调 AppWindow.Show() 会显示成不可见/在屏幕外。
                _window.Activate();
                PositionWindow();
                _window.AppWindow.Show();
                IntPtr handle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                NativeMethods.SetForegroundWindow(handle);
                TryLogDialogShown(handle);
            }
            catch (Exception exception)
            {
                _completed = true;
                _completion.TrySetException(exception);
            }

            return _completion.Task;
        }

        /// <summary>把窗口实际落点写进日志,排查"看不到窗口"用。</summary>
        private void TryLogDialogShown(IntPtr handle)
        {
            try
            {
                Windows.Graphics.SizeInt32 size = _window.AppWindow.Size;
                Windows.Graphics.PointInt32 position = _window.AppWindow.Position;
                DisplayArea area = DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Primary);
                RectInt32 work = area != null ? area.WorkArea : new RectInt32(0, 0, 0, 0);
                string directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DeepSeekHarness");
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "launcher-boot.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        + "  API 设置窗: hwnd=" + handle.ToInt64().ToString()
                        + " pos=(" + position.X + "," + position.Y + ")"
                        + " size=" + size.Width + "x" + size.Height
                        + " visible=" + _window.AppWindow.IsVisible
                        + " 工作区=" + work.Width + "x" + work.Height
                        + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        private void Complete(bool confirmed, string apiKey)
        {
            Complete(confirmed, apiKey, true);
        }

        private void Complete(bool confirmed, string apiKey, bool closeWindow)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _completion.TrySetResult(new WinUIApiSettingsResult
            {
                Confirmed = confirmed,
                ApiKey = apiKey
            });
            if (closeWindow)
            {
                try
                {
                    _window.Close();
                }
                catch
                {
                }
            }
        }

        private void PositionWindow()
        {
            IntPtr hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            uint dpi = NativeMethods.GetDpiForWindow(hostHandle);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int width = (int)Math.Round(620 * scale);
            int height = (int)Math.Round(360 * scale);
            DisplayArea displayArea = DisplayArea.GetFromWindowId(
                _window.AppWindow.Id,
                DisplayAreaFallback.Primary);
            if (displayArea == null)
            {
                return;
            }

            RectInt32 workArea = displayArea.WorkArea;
            int x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - height) / 2);
            _window.AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }

        private static Microsoft.UI.Xaml.Media.Brush GetDialogBackground()
        {
            try
            {
                Microsoft.UI.Xaml.Media.Brush brush =
                    Microsoft.UI.Xaml.Application.Current.Resources[
                        "SolidBackgroundFillColorBaseBrush"] as Microsoft.UI.Xaml.Media.Brush;
                if (brush != null)
                {
                    return brush;
                }
            }
            catch
            {
            }

            return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        private static Microsoft.UI.Xaml.Controls.Button CreateButton(
            string text,
            bool accent)
        {
            Microsoft.UI.Xaml.Controls.Button button =
                new Microsoft.UI.Xaml.Controls.Button
                {
                    Content = text,
                    MinWidth = 92,
                    Height = 32
                };
            if (accent)
            {
                Style style = Microsoft.UI.Xaml.Application.Current.Resources[
                    "AccentButtonStyle"] as Style;
                if (style != null)
                {
                    button.Style = style;
                }
            }

            return button;
        }
    }

    /// <summary>
    /// 1.6.1 补丁：高风险补丁（脚本 / 要替换程序文件）的二次确认窗。
    ///
    /// 这里没有直接用 ContentDialog：自动更新跑在托盘常驻的后台线程上，
    /// 那时候通常一个 WinUI 窗口都没有，ContentDialog 需要的 XamlRoot 拿不到。
    /// 所以照 WinUIApiSettingsDialog 的做法开一个独立小窗，
    /// 两个按钮的语义跟 ContentDialog 的 PrimaryButton / CloseButton 一一对应：
    /// 主按钮「仍要安装」、关闭按钮「取消」且默认焦点落在取消上。
    /// 后台更新线程怎么把结果取回去，见 LauncherContext.ConfirmHighRiskPatch。
    /// </summary>
    internal sealed class WinUIHighRiskPatchDialog
    {
        private readonly WinUIWindow _window;
        private readonly TaskCompletionSource<bool> _completion =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _completed;

        public WinUIHighRiskPatchDialog(string message)
        {
            _window = new WinUIWindow();
            _window.Title = "高风险补丁";
            _window.AppWindow.IsShownInSwitchers = true;

            OverlappedPresenter presenter = _window.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            Grid root = new Grid
            {
                Padding = new Thickness(24, 20, 24, 20),
                RowSpacing = 12,
                Background = GetDialogBackground()
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock heading = new TextBlock
            {
                Text = "高风险补丁",
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            TextBlock body = new TextBlock
            {
                Text = message ?? String.Empty,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.86
            };
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            StackPanel buttons = new StackPanel
            {
                Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right
            };

            // 「取消」放左边，默认焦点也在它身上：回车不会误装高风险补丁。
            Microsoft.UI.Xaml.Controls.Button cancelButton =
                CreateDialogButton("取消", false);
            cancelButton.Click += delegate { Complete(false); };

            Microsoft.UI.Xaml.Controls.Button installButton =
                CreateDialogButton("仍要安装", true);
            installButton.Click += delegate { Complete(true); };

            buttons.Children.Add(cancelButton);
            buttons.Children.Add(installButton);
            Grid.SetRow(buttons, 2);
            root.Children.Add(buttons);

            cancelButton.Loaded += delegate
            {
                cancelButton.Focus(FocusState.Programmatic);
            };

            _window.Content = root;
            _window.Closed += delegate
            {
                // 用户直接关窗 = 取消。
                Complete(false, false);
            };
        }

        /// <summary>显示并在用户选择后返回：true = 仍要安装，false = 取消 / 关窗。</summary>
        public Task<bool> ShowAsync()
        {
            try
            {
                _window.Activate();
                PositionWindow();
                _window.AppWindow.Show();
                IntPtr handle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                NativeMethods.SetForegroundWindow(handle);
            }
            catch (Exception exception)
            {
                _completed = true;
                _completion.TrySetException(exception);
            }

            return _completion.Task;
        }

        /// <summary>超时兜底：把还开着的确认窗关掉，结果按取消处理。</summary>
        public void ForceClose()
        {
            Complete(false);
        }

        private void PositionWindow()
        {
            IntPtr hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            uint dpi = NativeMethods.GetDpiForWindow(hostHandle);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int width = (int)Math.Round(460 * scale);
            int height = (int)Math.Round(300 * scale);
            DisplayArea displayArea = DisplayArea.GetFromWindowId(
                _window.AppWindow.Id,
                DisplayAreaFallback.Primary);
            if (displayArea == null)
            {
                return;
            }

            RectInt32 workArea = displayArea.WorkArea;
            int x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - height) / 2);
            _window.AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }

        private void Complete(bool install)
        {
            Complete(install, true);
        }

        private void Complete(bool install, bool closeWindow)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _completion.TrySetResult(install);
            if (closeWindow)
            {
                try
                {
                    _window.Close();
                }
                catch
                {
                }
            }
        }

        private static Microsoft.UI.Xaml.Controls.Button CreateDialogButton(
            string text,
            bool accent)
        {
            Microsoft.UI.Xaml.Controls.Button button =
                new Microsoft.UI.Xaml.Controls.Button
                {
                    Content = text,
                    MinWidth = 96,
                    Height = 32
                };
            if (accent)
            {
                Style style =
                    Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"]
                        as Style;
                if (style != null)
                {
                    button.Style = style;
                }
            }

            return button;
        }

        private static Microsoft.UI.Xaml.Media.Brush GetDialogBackground()
        {
            try
            {
                Microsoft.UI.Xaml.Media.Brush brush =
                    Microsoft.UI.Xaml.Application.Current.Resources[
                        "SolidBackgroundFillColorBaseBrush"] as Microsoft.UI.Xaml.Media.Brush;
                if (brush != null)
                {
                    return brush;
                }
            }
            catch
            {
            }

            return new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 32, 32, 32));
        }
    }

    internal sealed class WinUITrayMenu
    {
        private readonly WinUIWindow _window;
        private readonly Grid _anchor;
        private readonly MenuFlyout _flyout;
        private readonly MenuFlyoutItem _balanceItem;
        private readonly MenuFlyoutItem _openItem;
        private readonly MenuFlyoutItem _restartItem;
        private readonly MenuFlyoutItem _forceStopItem;
        private readonly MenuFlyoutItem _exitItem;
        private readonly NativeMethods.WinEventDelegate _foregroundChanged;
        private readonly NativeMethods.LowLevelMouseProc _lowLevelMouse;
        private readonly DispatcherQueueTimer _showTimer;
        private IntPtr _foregroundHook;
        private IntPtr _mouseHook;
        private bool _menuOpen;
        private bool _showPending;
        private NativeMethods.POINT _pendingCursor;

        public WinUITrayMenu()
        {
            _foregroundChanged = OnForegroundChanged;
            _lowLevelMouse = OnLowLevelMouse;
            _window = new WinUIWindow();
            _window.Title = Constants.Title;
            _window.ExtendsContentIntoTitleBar = true;
            _window.AppWindow.IsShownInSwitchers = false;

            IntPtr hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            int extendedStyle = unchecked((int)NativeMethods.GetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE).ToInt64());
            NativeMethods.SetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE,
                new IntPtr(extendedStyle
                    | NativeMethods.WS_EX_LAYERED
                    | NativeMethods.WS_EX_TOOLWINDOW));
            NativeMethods.SetLayeredWindowAttributes(
                hostHandle,
                0,
                0,
                NativeMethods.LWA_ALPHA);

            OverlappedPresenter presenter = _window.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            _anchor = new Grid
            {
                Width = 1,
                Height = 1,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                RequestedTheme = ElementTheme.Default
            };
            _window.Content = _anchor;

            _flyout = new MenuFlyout
            {
                AreOpenCloseAnimationsEnabled = false,
                MenuFlyoutPresenterStyle = CreatePresenterStyle()
            };

            _flyout.Opened += delegate
            {
                DispatcherQueue dispatcher = _anchor.DispatcherQueue;
                if (dispatcher != null)
                {
                    dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PlayOpenAnimation);
                }
            };
            _flyout.Closed += delegate
            {
                StopInteractionHooks();
                HideWindow();
            };

            _showTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _showTimer.Interval = TimeSpan.FromMilliseconds(50);
            _showTimer.IsRepeating = false;
            _showTimer.Tick += delegate { ShowFlyoutAtCursor(); };

            _balanceItem = CreateItem("余额：正在查询...", "\uE8C7", false);
            _balanceItem.Click += delegate { BalanceClicked(); };

            _openItem = CreateItem("打开页面", "\uE8A7", true);
            _openItem.Click += delegate { OpenClicked(); };

            _restartItem = CreateItem("重启 DSH 服务", "\uE72C", false);
            _restartItem.Click += delegate { RestartClicked(); };

            _forceStopItem = CreateItem("强行终止", "\uE71A", false);
            _forceStopItem.Click += delegate { ForceStopClicked(); };

            _exitItem = CreateItem("退出", "\uE7E8", false);
            _exitItem.Click += delegate { ExitClicked(); };

            _flyout.Items.Add(_balanceItem);
            _flyout.Items.Add(new MenuFlyoutSeparator());
            _flyout.Items.Add(_openItem);
            _flyout.Items.Add(_restartItem);
            _flyout.Items.Add(new MenuFlyoutSeparator());
            _flyout.Items.Add(_forceStopItem);
            _flyout.Items.Add(_exitItem);
        }

        public event Action BalanceClicked = delegate { };
        public event Action OpenClicked = delegate { };
        public event Action RestartClicked = delegate { };
        public event Action ForceStopClicked = delegate { };
        public event Action ExitClicked = delegate { };

        public void ShowAtCursor()
        {
            NativeMethods.GetCursorPos(out _pendingCursor);
            _showPending = true;
            _window.AppWindow.MoveAndResize(new RectInt32(
                _pendingCursor.X,
                _pendingCursor.Y,
                1,
                1));
            _window.Activate();
            _showTimer.Stop();
            _showTimer.Start();
        }

        private void ShowFlyoutAtCursor()
        {
            if (!_showPending)
            {
                return;
            }

            _showPending = false;
            _window.AppWindow.MoveAndResize(new RectInt32(
                _pendingCursor.X,
                _pendingCursor.Y,
                1,
                1));
            if (_flyout.IsOpen)
            {
                _flyout.Hide();
            }

            _menuOpen = true;
            _flyout.ShowAt(_anchor, new FlyoutShowOptions
            {
                Position = new Windows.Foundation.Point(0, 0),
                ShowMode = FlyoutShowMode.Standard
            });
            StartInteractionHooks();
        }

        public void SetBalance(string text, string tooltip)
        {
            if (!String.IsNullOrEmpty(text))
            {
                _balanceItem.Text = text;
            }

            ToolTipService.SetToolTip(
                _balanceItem,
                String.IsNullOrEmpty(tooltip) ? "点击修改 API 设置。" : tooltip);
        }

        public void SetRunning(bool running)
        {
            _openItem.IsEnabled = running;
            _restartItem.IsEnabled = true;
            _forceStopItem.IsEnabled = running;
            TextBlock restartLabel = _restartItem.Tag as TextBlock;
            if (restartLabel != null)
            {
                restartLabel.Text = running
                    ? "重启 DSH 服务"
                    : "启动 DSH 服务";
            }
        }

        public void Close()
        {
            _showTimer.Stop();
            _showPending = false;
            _menuOpen = false;
            StopInteractionHooks();
            try
            {
                _flyout.Hide();
            }
            catch
            {
            }

            HideWindow();
        }

        private void OnForegroundChanged(
            IntPtr hook,
            uint eventType,
            IntPtr windowHandle,
            int objectId,
            int childId,
            uint eventThread,
            uint eventTime)
        {
            if (!_menuOpen || windowHandle == IntPtr.Zero)
            {
                return;
            }

            uint processId;
            NativeMethods.GetWindowThreadProcessId(windowHandle, out processId);
            if (processId == (uint)Environment.ProcessId)
            {
                return;
            }

            DispatcherQueue dispatcher = _anchor.DispatcherQueue;
            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(delegate
                {
                    if (_menuOpen)
                    {
                        Close();
                    }
                });
            }
        }

        private IntPtr OnLowLevelMouse(int code, IntPtr message, IntPtr dataPointer)
        {
            if (code >= 0 && _menuOpen && dataPointer != IntPtr.Zero)
            {
                long mouseMessage = message.ToInt64();
                bool buttonDown = mouseMessage == NativeMethods.WM_LBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_RBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_MBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_XBUTTONDOWN;
                if (buttonDown)
                {
                    NativeMethods.MSLLHOOKSTRUCT data =
                        Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(dataPointer);
                    IntPtr target = NativeMethods.WindowFromPoint(data.Point);
                    uint processId;
                    NativeMethods.GetWindowThreadProcessId(target, out processId);
                    if (processId != (uint)Environment.ProcessId)
                    {
                        DispatcherQueue dispatcher = _anchor.DispatcherQueue;
                        if (dispatcher != null)
                        {
                            dispatcher.TryEnqueue(delegate
                            {
                                if (_menuOpen)
                                {
                                    Close();
                                }
                            });
                        }
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_mouseHook, code, message, dataPointer);
        }

        private void PlayOpenAnimation()
        {
            if (!_menuOpen || _anchor.XamlRoot == null)
            {
                return;
            }

            MenuFlyoutPresenter presenter = null;
            foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_anchor.XamlRoot))
            {
                presenter = FindDescendant<MenuFlyoutPresenter>(popup.Child);
                if (presenter != null)
                {
                    break;
                }
            }

            if (presenter == null)
            {
                return;
            }

            Visual visual = ElementCompositionPreview.GetElementVisual(presenter);
            visual.StopAnimation("Offset");
            visual.StopAnimation("Opacity");
            Vector3 end = visual.Offset;
            Vector3 start = new Vector3(end.X, end.Y + 24, end.Z);
            visual.Offset = start;
            visual.Opacity = 0;

            Vector3KeyFrameAnimation animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertKeyFrame(0, start);
            animation.InsertKeyFrame(
                1,
                end,
                visual.Compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.16f, 1.0f),
                    new Vector2(0.30f, 1.0f)));
            animation.Duration = TimeSpan.FromMilliseconds(190);
            visual.StartAnimation("Offset", animation);

            ScalarKeyFrameAnimation fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0);
            fade.InsertKeyFrame(1, 1);
            fade.Duration = TimeSpan.FromMilliseconds(150);
            visual.StartAnimation("Opacity", fade);
        }

        private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null)
            {
                return null;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                T match = child as T;
                if (match != null)
                {
                    return match;
                }

                match = FindDescendant<T>(child);
                if (match != null)
                {
                    return match;
                }
            }

            return null;
        }

        private void StartInteractionHooks()
        {
            StopInteractionHooks();
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundChanged,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL,
                _lowLevelMouse,
                NativeMethods.GetModuleHandle(null),
                0);
        }

        private void StopInteractionHooks()
        {
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }

            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }

        private void HideWindow()
        {
            try
            {
                _window.AppWindow.Hide();
            }
            catch
            {
            }
        }

        private static MenuFlyoutItem CreateItem(string text, string glyph, bool emphasized)
        {
            MenuFlyoutItem item = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon
                {
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons"),
                    Glyph = glyph
                }
            };
            if (emphasized)
            {
                item.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            }

            return item;
        }

        private static Style CreatePresenterStyle()
        {
            Style style = new Style(typeof(MenuFlyoutPresenter));
            style.Setters.Add(new Setter(
                MenuFlyoutPresenter.CornerRadiusProperty,
                CornerRadiusHelper.SurfaceRadius));
            style.Setters.Add(new Setter(
                Microsoft.UI.Xaml.Controls.Control.PaddingProperty,
                new Thickness(4)));
            style.Setters.Add(new Setter(
                Microsoft.UI.Xaml.Controls.Control.BorderThicknessProperty,
                new Thickness(1)));
            style.Setters.Add(new Setter(
                Microsoft.UI.Xaml.Controls.Control.BorderBrushProperty,
                GetThemeBrush(
                    "DividerStrokeColorDefaultBrush",
                    Windows.UI.Color.FromArgb(255, 104, 112, 128))));
            style.Setters.Add(new Setter(
                MenuFlyoutPresenter.BackgroundProperty,
                new SolidColorBrush(Microsoft.UI.Colors.Transparent)));
            style.Setters.Add(new Setter(
                MenuFlyoutPresenter.SystemBackdropProperty,
                new MicaBackdrop
                {
                    Kind = MicaKind.BaseAlt
                }));

            return style;
        }

        private static Microsoft.UI.Xaml.Media.Brush GetThemeBrush(
            string key,
            Windows.UI.Color fallback)
        {
            try
            {
                object value = Microsoft.UI.Xaml.Application.Current.Resources[key];
                Microsoft.UI.Xaml.Media.Brush brush =
                    value as Microsoft.UI.Xaml.Media.Brush;
                if (brush != null)
                {
                    return brush;
                }
            }
            catch
            {
            }

            return new SolidColorBrush(fallback);
        }
    }

    internal sealed class WinUICompositionTrayMenu
    {
        private const int MenuWidth = 260;
        private const int AnimationMilliseconds = 180;
        private const int AnimationOffset = 16;

        /// <summary>菜单内容面板。高度靠量它得出来,不再写死。</summary>
        private readonly StackPanel _itemsPanel;

        /// <summary>当前菜单实际高度(按内容量出来的),定位时用。</summary>
        private int _menuHeight = 320;

        private readonly WinUIWindow _window;
        private readonly Border _surface;
        private readonly Microsoft.UI.Xaml.Controls.Button _balanceItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _openItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _restartItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _updateItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _settingsItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _forceStopItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _exitItem;
        private readonly NativeMethods.WinEventDelegate _foregroundChanged;
        private readonly NativeMethods.LowLevelMouseProc _lowLevelMouse;
        private readonly IntPtr _hostHandle;
        private IntPtr _foregroundHook;
        private IntPtr _mouseHook;
        private bool _menuOpen;
        private int _animationSerial;

        private int _openAnimationSerial = -1;

        public WinUICompositionTrayMenu()
        {
            _foregroundChanged = OnForegroundChanged;
            _lowLevelMouse = OnLowLevelMouse;
            _window = new WinUIWindow();
            _window.Title = Constants.Title;
            _window.AppWindow.IsShownInSwitchers = false;
            _hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            _window.Activated += delegate
            {
                ConfigureNativeWindow(_hostHandle);
            };

            ConfigureNativeWindow(_hostHandle);

            OverlappedPresenter presenter = _window.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            ConfigureNativeWindow(_hostHandle);

            _balanceItem = CreateItem("余额：正在查询...", "\uE8C7", false);
            _openItem = CreateItem("打开页面", "\uE8A7", true);
            _restartItem = CreateItem("重启 DSH 服务", "\uE72C", false);
            _updateItem = CreateItem("检查更新", "\uE895", false);
            _settingsItem = CreateItem("设置", "\uE713", false);
            _forceStopItem = CreateItem("强行终止", "\uE71A", false);
            _exitItem = CreateItem("退出", "\uE7E8", false);

            _balanceItem.Click += delegate
            {
                Close();
                BalanceClicked();
            };
            _openItem.Click += delegate
            {
                Close();
                OpenClicked();
            };
            _restartItem.Click += delegate
            {
                Close();
                RestartClicked();
            };
            _updateItem.Click += delegate
            {
                Close();
                UpdateClicked();
            };
            _settingsItem.Click += delegate
            {
                Close();
                SettingsClicked();
            };
            _forceStopItem.Click += delegate
            {
                Close();
                ForceStopClicked();
            };
            _exitItem.Click += delegate
            {
                Close();
                ExitClicked();
            };

            _itemsPanel = new StackPanel
            {
                Spacing = 2
            };
            _itemsPanel.Children.Add(_balanceItem);
            _itemsPanel.Children.Add(CreateSeparator());
            _itemsPanel.Children.Add(_openItem);
            _itemsPanel.Children.Add(_restartItem);
            _itemsPanel.Children.Add(_forceStopItem);
            _itemsPanel.Children.Add(CreateSeparator());
            _itemsPanel.Children.Add(_updateItem);
            _itemsPanel.Children.Add(_settingsItem);
            _itemsPanel.Children.Add(CreateSeparator());
            _itemsPanel.Children.Add(_exitItem);

            _surface = new Border
            {
                Width = MenuWidth,
                Padding = new Thickness(5),
                CornerRadius = CornerRadiusHelper.SurfaceRadius,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = _itemsPanel
            };
            _surface.Loaded += TraySurface_Loaded;
            _surface.ActualThemeChanged += delegate { ApplyThemeStates(); };
            // Keep the HWND for tray callbacks without keeping a shown XAML
            // composition target and backdrop alive while the menu is closed.
            _window.AppWindow.Hide();
        }

        public event Action BalanceClicked = delegate { };
        public event Action OpenClicked = delegate { };
        public event Action RestartClicked = delegate { };
        public event Action UpdateClicked = delegate { };
        public event Action SettingsClicked = delegate { };
        public event Action ForceStopClicked = delegate { };
        public event Action ExitClicked = delegate { };

        /// <summary>
        /// 量一下菜单真实高度。
        /// 行数以后可能变(加项、改字号、系统缩放),写死高度迟早会把最后一项裁掉,
        /// 所以直接问 XAML 内容要多高。
        /// </summary>
        private void MeasureMenuHeight()
        {
            try
            {
                double available = MenuWidth - 10; // 减去 Border 左右内边距
                _itemsPanel.Measure(new Windows.Foundation.Size(available, double.PositiveInfinity));
                double content = _itemsPanel.DesiredSize.Height;
                if (content > 10)
                {
                    // 加回 Border 上下内边距,再留一点余量,免得最后一行被切
                    _menuHeight = (int)Math.Ceiling(content) + 12;
                }
            }
            catch
            {
            }
        }

        public void ShowAtCursor()
        {
            PrepareForOpen();
            MeasureMenuHeight();

            NativeMethods.POINT cursor;
            NativeMethods.GetCursorPos(out cursor);
            uint dpi = NativeMethods.GetDpiForWindow(_hostHandle);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int windowWidth = (int)Math.Round(MenuWidth * scale);
            int windowHeight = (int)Math.Round(_menuHeight * scale);
            Screen screen = Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y));
            System.Drawing.Rectangle workArea = screen.WorkingArea;
            int x = Math.Max(
                workArea.Left + 8,
                Math.Min(cursor.X - 12, workArea.Right - windowWidth - 8));
            int y = cursor.Y + 8;
            if (y + windowHeight > workArea.Bottom - 8)
            {
                y = cursor.Y - windowHeight - 8;
            }

            y = Math.Max(workArea.Top + 8, y);

            ConfigureNativeWindow(_hostHandle);
            _window.AppWindow.MoveAndResize(new RectInt32(
                x,
                y,
                windowWidth,
                windowHeight));
            SetSurfaceHidden();

            _menuOpen = true;
            int serial = ++_animationSerial;
            ConfigureNativeWindow(_hostHandle);
            _window.AppWindow.Show(false);
            NativeMethods.SetWindowPos(
                _hostHandle,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE
                    | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOACTIVATE
                    | NativeMethods.SWP_SHOWWINDOW);
            StartInteractionHooks();
            PlayOpenAnimation(serial);
            _surface.DispatcherQueue.TryEnqueue(delegate { PlayOpenAnimation(serial); });
        }

        public void SetBalance(string text, string tooltip)
        {
            if (!String.IsNullOrEmpty(text))
            {
                TextBlock label = _balanceItem.Tag as TextBlock;
                if (label != null)
                {
                    label.Text = text;
                }
            }

            ToolTipService.SetToolTip(
                _balanceItem,
                String.IsNullOrEmpty(tooltip) ? "点击修改 API 设置。" : tooltip);
        }

        public void SetRunning(bool running)
        {
            _openItem.IsEnabled = running;
            _restartItem.IsEnabled = true;
            _forceStopItem.IsEnabled = running;
        }

        /// <summary>更新那一行的状态:发现新版本就标出来。</summary>
        public void SetUpdateState(string availableVersion)
        {
            TextBlock label = _updateItem.Tag as TextBlock;
            if (label == null)
            {
                return;
            }

            label.Text = string.IsNullOrEmpty(availableVersion)
                ? "检查更新"
                : "检查更新  ·  v" + availableVersion;
        }

        public void Close()
        {
            _menuOpen = false;
            _animationSerial++;
            StopInteractionHooks();
            SetSurfaceHidden();
            _window.AppWindow.Hide();
            LauncherAppearance.Unregister(_window);
            _window.Content = null;
        }

        private void PrepareForOpen()
        {
            _menuOpen = false;
            _animationSerial++;
            StopInteractionHooks();
            if (_window.Content == null)
            {
                _window.Content = _surface;
                LauncherAppearance.Register(
                    _window,
                    _surface,
                    delegate(Microsoft.UI.Xaml.Media.Brush brush)
                    {
                        _surface.Background = brush;
                    });
            }
            SetSurfaceHidden();
            ApplyThemeStates();
        }

        // 菜单按钮本身是透明的,悬停高亮得自己给,不然浅色模式下默认笔刷几乎看不见
        private void ApplyThemeStates()
        {
            bool dark;
            try
            {
                dark = _surface.ActualTheme == ElementTheme.Dark;
            }
            catch
            {
                dark = false;
            }

            Windows.UI.Color hover = dark
                ? Windows.UI.Color.FromArgb(36, 255, 255, 255)
                : Windows.UI.Color.FromArgb(28, 0, 0, 0);
            Windows.UI.Color pressed = dark
                ? Windows.UI.Color.FromArgb(64, 255, 255, 255)
                : Windows.UI.Color.FromArgb(48, 0, 0, 0);

            Microsoft.UI.Xaml.Controls.Button[] items = new Microsoft.UI.Xaml.Controls.Button[]
            {
                _balanceItem,
                _openItem,
                _restartItem,
                // 「检查更新」也要进这个数组,漏了它悬停高亮就跟别的行不一样
                _updateItem,
                _settingsItem,
                _forceStopItem,
                _exitItem
            };

            for (int index = 0; index < items.Length; index++)
            {
                if (items[index] == null)
                {
                    continue;
                }

                items[index].Resources["ButtonBackgroundPointerOver"] =
                    new SolidColorBrush(hover);
                items[index].Resources["ButtonBackgroundPressed"] =
                    new SolidColorBrush(pressed);
                items[index].Resources["ButtonBackgroundDisabled"] =
                    new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                items[index].Resources["ButtonBorderBrushPointerOver"] =
                    new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                items[index].Resources["ButtonBorderBrushPressed"] =
                    new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ApplyItemForeground(items[index], dark);
            }
        }

        private static void ApplyItemForeground(Microsoft.UI.Xaml.Controls.Button button, bool dark)
        {
            // Resolve against this menu's actual theme, not Application.Resources:
            // that dictionary can still contain the startup theme's disabled brush.
            var normal = new SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(255, 243, 243, 243)
                : Windows.UI.Color.FromArgb(255, 27, 27, 27));
            var disabled = new SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(255, 156, 156, 156)
                : Windows.UI.Color.FromArgb(255, 105, 105, 105));
            button.Resources["ButtonForeground"] = normal;
            button.Resources["ButtonForegroundPointerOver"] = normal;
            button.Resources["ButtonForegroundPressed"] = normal;
            button.Resources["ButtonForegroundDisabled"] = disabled;
            button.Foreground = button.IsEnabled ? normal : disabled;
            if (button.Content is Grid content)
                foreach (var child in content.Children)
                {
                    if (child is TextBlock label) label.Foreground = button.Foreground;
                    else if (child is FontIcon icon) icon.Foreground = button.Foreground;
                }
        }

        private void TraySurface_Loaded(object sender, RoutedEventArgs args)
        {
            if (_menuOpen)
            {
                int serial = _animationSerial;
                _surface.DispatcherQueue.TryEnqueue(delegate
                {
                    PlayOpenAnimation(serial);
                });
            }
        }

        private void PlayOpenAnimation(int serial)
        {
            if (!_menuOpen || serial != _animationSerial || serial == _openAnimationSerial
                || _surface.XamlRoot == null)
            {
                return;
            }

            _openAnimationSerial = serial;
            Visual visual = ElementCompositionPreview.GetElementVisual(_surface);
            visual.StopAnimation("Offset");
            visual.StopAnimation("Opacity");
            _surface.Opacity = 1;

            try
            {
                Vector3 end = Vector3.Zero;
                Vector3 start = new Vector3(0, AnimationOffset, 0);
                visual.Offset = start;
                visual.Opacity = 0;

                Compositor compositor = visual.Compositor;
                using CubicBezierEasingFunction easing = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.16f, 1.0f),
                    new Vector2(0.30f, 1.0f));

                using Vector3KeyFrameAnimation slide = compositor.CreateVector3KeyFrameAnimation();
                slide.InsertKeyFrame(0, start);
                slide.InsertKeyFrame(1, end, easing);
                slide.Duration = TimeSpan.FromMilliseconds(AnimationMilliseconds);

                using ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0, 0);
                fade.InsertKeyFrame(1, 1, easing);
                fade.Duration = TimeSpan.FromMilliseconds(AnimationMilliseconds - 20);

                visual.StartAnimation("Offset", slide);
                visual.StartAnimation("Opacity", fade);
            }
            catch
            {
                visual.StopAnimation("Offset");
                visual.StopAnimation("Opacity");
                visual.Offset = Vector3.Zero;
                visual.Opacity = 1;
            }
        }

        private void SetSurfaceHidden()
        {
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_surface);
                visual.StopAnimation("Offset");
                visual.StopAnimation("Opacity");
                visual.Offset = Vector3.Zero;
                visual.Opacity = 0;
                _surface.Opacity = 0;
            }
            catch
            {
            }
        }

        private static void ConfigureNativeWindow(IntPtr hostHandle)
        {
            long windowStyle = NativeMethods.GetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_STYLE).ToInt64();
            windowStyle &= ~(
                NativeMethods.WS_CAPTION
                | NativeMethods.WS_BORDER
                | NativeMethods.WS_DLGFRAME
                | NativeMethods.WS_THICKFRAME
                | NativeMethods.WS_SYSMENU);
            windowStyle |= NativeMethods.WS_POPUP;
            NativeMethods.SetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_STYLE,
                new IntPtr(windowStyle));
            NativeMethods.SetWindowPos(
                hostHandle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE
                    | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOZORDER
                    | NativeMethods.SWP_NOACTIVATE
                    | NativeMethods.SWP_FRAMECHANGED);

            long extendedStyle = NativeMethods.GetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE,
                new IntPtr(
                    extendedStyle
                    | NativeMethods.WS_EX_TOOLWINDOW
                    | NativeMethods.WS_EX_NOACTIVATE));

            int cornerPreference = NativeMethods.DWMWCP_ROUND;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref cornerPreference,
                Marshal.SizeOf(typeof(int)));
            int borderColor = NativeMethods.DWMWA_COLOR_NONE;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_BORDER_COLOR,
                ref borderColor,
                Marshal.SizeOf(typeof(int)));

            // DWM transitions are disabled so the only entrance animation is the
            // WinUI composition animation below.
            int transitionsDisabled = 1;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
                ref transitionsDisabled,
                Marshal.SizeOf(typeof(int)));
        }

        private void OnForegroundChanged(
            IntPtr hook,
            uint eventType,
            IntPtr windowHandle,
            int objectId,
            int childId,
            uint eventThread,
            uint eventTime)
        {
            if (!_menuOpen || windowHandle == IntPtr.Zero || windowHandle == _hostHandle)
            {
                return;
            }

            uint processId;
            NativeMethods.GetWindowThreadProcessId(windowHandle, out processId);
            if (processId == (uint)Environment.ProcessId)
            {
                return;
            }

            DispatcherQueue dispatcher = _surface.DispatcherQueue;
            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(delegate
                {
                    if (_menuOpen)
                    {
                        Close();
                    }
                });
            }
        }

        private IntPtr OnLowLevelMouse(int code, IntPtr message, IntPtr dataPointer)
        {
            if (code >= 0 && _menuOpen && dataPointer != IntPtr.Zero)
            {
                long mouseMessage = message.ToInt64();
                bool buttonDown = mouseMessage == NativeMethods.WM_LBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_RBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_MBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_XBUTTONDOWN;
                if (buttonDown)
                {
                    NativeMethods.MSLLHOOKSTRUCT data =
                        Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(dataPointer);
                    IntPtr target = NativeMethods.WindowFromPoint(data.Point);
                    uint processId;
                    NativeMethods.GetWindowThreadProcessId(target, out processId);
                    if (processId != (uint)Environment.ProcessId)
                    {
                        DispatcherQueue dispatcher = _surface.DispatcherQueue;
                        if (dispatcher != null)
                        {
                            dispatcher.TryEnqueue(delegate
                            {
                                if (_menuOpen)
                                {
                                    Close();
                                }
                            });
                        }
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_mouseHook, code, message, dataPointer);
        }

        private void StartInteractionHooks()
        {
            StopInteractionHooks();
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundChanged,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL,
                _lowLevelMouse,
                NativeMethods.GetModuleHandle(null),
                0);
        }

        private void StopInteractionHooks()
        {
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }

            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }

        private static Microsoft.UI.Xaml.Controls.Button CreateItem(
            string text,
            string glyph,
            bool emphasized)
        {
            TextBlock label = new TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (emphasized)
            {
                label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            }

            Grid content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            content.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });

            FontIcon icon = new FontIcon
            {
                FontFamily = IconFont.Family,
                Glyph = glyph,
                FontSize = 15,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            content.Children.Add(icon);
            Grid.SetColumn(label, 1);
            content.Children.Add(label);

            Microsoft.UI.Xaml.Controls.Button button =
                new Microsoft.UI.Xaml.Controls.Button
            {
                Content = content,
                Tag = label,
                Height = 38,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = CornerRadiusHelper.ControlRadius,
                IsTabStop = false,
                UseSystemFocusVisuals = false,
                FocusVisualPrimaryThickness = new Thickness(0),
                FocusVisualSecondaryThickness = new Thickness(0)
            };
            button.Resources["ButtonBackgroundDisabled"] =
                new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Resources["ButtonBorderBrushDisabled"] =
                new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Control.IsEnabledProperty, (sender, property) =>
            {
                var item = (Microsoft.UI.Xaml.Controls.Button)sender;
                ApplyItemForeground(item, item.ActualTheme == ElementTheme.Dark);
            });
            ApplyItemForeground(button, button.ActualTheme == ElementTheme.Dark);
            return button;
        }

        private static Border CreateSeparator()
        {
            return new Border
            {
                Height = 1,
                Margin = new Thickness(8, 2, 8, 2),
                Background = GetThemeBrush(
                    "DividerStrokeColorDefaultBrush",
                    Windows.UI.Color.FromArgb(255, 104, 112, 128))
            };
        }

        private static Microsoft.UI.Xaml.Media.Brush GetThemeBrush(
            string key,
            Windows.UI.Color fallback)
        {
            try
            {
                object value = Microsoft.UI.Xaml.Application.Current.Resources[key];
                Microsoft.UI.Xaml.Media.Brush brush =
                    value as Microsoft.UI.Xaml.Media.Brush;
                if (brush != null)
                {
                    return brush;
                }
            }
            catch
            {
            }

            return new SolidColorBrush(fallback);
        }
    }

    internal sealed class LegacyWinUIMicaTrayMenu
    {
        private const int MenuWidth = 260;
        private const int MenuHeight = 248;
        private const int AnimationMilliseconds = 190;

        private readonly WinUIWindow _window;
        private readonly Border _surface;
        private readonly Microsoft.UI.Xaml.Controls.Button _balanceItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _openItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _restartItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _forceStopItem;
        private readonly Microsoft.UI.Xaml.Controls.Button _exitItem;
        private readonly NativeMethods.WinEventDelegate _foregroundChanged;
        private readonly NativeMethods.LowLevelMouseProc _lowLevelMouse;
        private IntPtr _foregroundHook;
        private IntPtr _mouseHook;
        private bool _menuOpen;

        public LegacyWinUIMicaTrayMenu()
        {
            _foregroundChanged = OnForegroundChanged;
            _lowLevelMouse = OnLowLevelMouse;
            _window = new WinUIWindow();
            _window.Title = Constants.Title;
            _window.ExtendsContentIntoTitleBar = true;
            _window.AppWindow.IsShownInSwitchers = false;

            IntPtr hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            int extendedStyle = unchecked((int)NativeMethods.GetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE).ToInt64());
            NativeMethods.SetWindowLongPtr(
                hostHandle,
                NativeMethods.GWL_EXSTYLE,
                new IntPtr(extendedStyle | NativeMethods.WS_EX_TOOLWINDOW));

            int cornerPreference = NativeMethods.DWMWCP_ROUND;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref cornerPreference,
                Marshal.SizeOf(typeof(int)));
            int borderColor = NativeMethods.DWMWA_COLOR_NONE;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_BORDER_COLOR,
                ref borderColor,
                Marshal.SizeOf(typeof(int)));
            int transitionsDisabled = 1;
            NativeMethods.DwmSetWindowAttribute(
                hostHandle,
                NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
                ref transitionsDisabled,
                Marshal.SizeOf(typeof(int)));

            OverlappedPresenter presenter = _window.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            try
            {
                _window.SystemBackdrop = new MicaBackdrop
                {
                    Kind = MicaKind.BaseAlt
                };
            }
            catch
            {
            }

            _balanceItem = CreateItem("余额：正在查询...", "\uE8C7", false);
            _balanceItem.Click += delegate { BalanceClicked(); };
            _openItem = CreateItem("打开页面", "\uE8A7", true);
            _openItem.Click += delegate { OpenClicked(); };
            _restartItem = CreateItem("重启 DSH 服务", "\uE72C", false);
            _restartItem.Click += delegate { RestartClicked(); };
            _forceStopItem = CreateItem("强行终止", "\uE71A", false);
            _forceStopItem.Click += delegate { ForceStopClicked(); };
            _exitItem = CreateItem("退出", "\uE7E8", false);
            _exitItem.Click += delegate { ExitClicked(); };

            StackPanel items = new StackPanel
            {
                Spacing = 2
            };
            items.Children.Add(_balanceItem);
            items.Children.Add(CreateSeparator());
            items.Children.Add(_openItem);
            items.Children.Add(_restartItem);
            items.Children.Add(CreateSeparator());
            items.Children.Add(_forceStopItem);
            items.Children.Add(_exitItem);

            _surface = new Border
            {
                Width = MenuWidth,
                Padding = new Thickness(5),
                CornerRadius = CornerRadiusHelper.SurfaceRadius,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = items
            };
            _window.Content = _surface;
            _window.AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 1, 1));
            _window.Activate();
            _window.AppWindow.Hide();
        }

        public event Action BalanceClicked = delegate { };
        public event Action OpenClicked = delegate { };
        public event Action RestartClicked = delegate { };
        public event Action ForceStopClicked = delegate { };
        public event Action ExitClicked = delegate { };

        public void ShowAtCursor()
        {
            NativeMethods.POINT cursor;
            NativeMethods.GetCursorPos(out cursor);
            IntPtr hostHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            uint dpi = NativeMethods.GetDpiForWindow(hostHandle);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int windowWidth = (int)Math.Round(MenuWidth * scale);
            int windowHeight = (int)Math.Round(MenuHeight * scale);
            Screen screen = Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y));
            System.Drawing.Rectangle workArea = screen.WorkingArea;
            int x = Math.Max(
                workArea.Left + 8,
                Math.Min(cursor.X - 12, workArea.Right - windowWidth - 8));
            int y = cursor.Y + 8;
            if (y + windowHeight > workArea.Bottom - 8)
            {
                y = cursor.Y - windowHeight - 8;
            }

            y = Math.Max(workArea.Top + 8, y);
            _menuOpen = true;
            _window.AppWindow.Hide();
            _window.AppWindow.MoveAndResize(new RectInt32(
                x,
                y,
                windowWidth,
                windowHeight));
            StartInteractionHooks();
            PlayNativeAnimation(hostHandle);
        }

        public void SetBalance(string text, string tooltip)
        {
            if (!String.IsNullOrEmpty(text))
            {
                TextBlock label = _balanceItem.Tag as TextBlock;
                if (label != null)
                {
                    label.Text = text;
                }
            }

            ToolTipService.SetToolTip(
                _balanceItem,
                String.IsNullOrEmpty(tooltip) ? "点击修改 API 设置。" : tooltip);
        }

        public void SetRunning(bool running)
        {
            _openItem.IsEnabled = running;
            _restartItem.IsEnabled = true;
            _forceStopItem.IsEnabled = running;
        }

        public void Close()
        {
            _menuOpen = false;
            StopInteractionHooks();
            try
            {
                _window.AppWindow.Hide();
            }
            catch
            {
            }
        }

        private void PlayNativeAnimation(IntPtr windowHandle)
        {
            bool animated = NativeMethods.AnimateWindow(
                windowHandle,
                AnimationMilliseconds,
                NativeMethods.AW_SLIDE
                    | NativeMethods.AW_VER_NEGATIVE
                    | NativeMethods.AW_ACTIVATE);
            if (!animated)
            {
                _window.Activate();
            }
        }

        private void OnForegroundChanged(
            IntPtr hook,
            uint eventType,
            IntPtr windowHandle,
            int objectId,
            int childId,
            uint eventThread,
            uint eventTime)
        {
            if (!_menuOpen || windowHandle == IntPtr.Zero)
            {
                return;
            }

            uint processId;
            NativeMethods.GetWindowThreadProcessId(windowHandle, out processId);
            if (processId == (uint)Environment.ProcessId)
            {
                return;
            }

            DispatcherQueue dispatcher = _surface.DispatcherQueue;
            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(delegate
                {
                    if (_menuOpen)
                    {
                        Close();
                    }
                });
            }
        }

        private IntPtr OnLowLevelMouse(int code, IntPtr message, IntPtr dataPointer)
        {
            if (code >= 0 && _menuOpen && dataPointer != IntPtr.Zero)
            {
                long mouseMessage = message.ToInt64();
                bool buttonDown = mouseMessage == NativeMethods.WM_LBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_RBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_MBUTTONDOWN
                    || mouseMessage == NativeMethods.WM_XBUTTONDOWN;
                if (buttonDown)
                {
                    NativeMethods.MSLLHOOKSTRUCT data =
                        Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(dataPointer);
                    IntPtr target = NativeMethods.WindowFromPoint(data.Point);
                    uint processId;
                    NativeMethods.GetWindowThreadProcessId(target, out processId);
                    if (processId != (uint)Environment.ProcessId)
                    {
                        DispatcherQueue dispatcher = _surface.DispatcherQueue;
                        if (dispatcher != null)
                        {
                            dispatcher.TryEnqueue(delegate
                            {
                                if (_menuOpen)
                                {
                                    Close();
                                }
                            });
                        }
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_mouseHook, code, message, dataPointer);
        }

        private void StartInteractionHooks()
        {
            StopInteractionHooks();
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundChanged,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL,
                _lowLevelMouse,
                NativeMethods.GetModuleHandle(null),
                0);
        }

        private void StopInteractionHooks()
        {
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }

            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }

        private static Microsoft.UI.Xaml.Controls.Button CreateItem(
            string text,
            string glyph,
            bool emphasized)
        {
            TextBlock label = new TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (emphasized)
            {
                label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            }

            Grid content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            content.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            FontIcon icon = new FontIcon
            {
                FontFamily = IconFont.Family,
                Glyph = glyph,
                FontSize = 15,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            content.Children.Add(icon);
            Grid.SetColumn(label, 1);
            content.Children.Add(label);

            Microsoft.UI.Xaml.Controls.Button button =
                new Microsoft.UI.Xaml.Controls.Button
                {
                    Content = content,
                    Tag = label,
                    Height = 38,
                    Padding = new Thickness(10, 0, 10, 0),
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = CornerRadiusHelper.ControlRadius
                };
            return button;
        }

        private static Border CreateSeparator()
        {
            return new Border
            {
                Height = 1,
                Margin = new Thickness(8, 2, 8, 2),
                Background = GetThemeBrush(
                    "DividerStrokeColorDefaultBrush",
                    Windows.UI.Color.FromArgb(255, 104, 112, 128))
            };
        }

        private static Microsoft.UI.Xaml.Media.Brush GetThemeBrush(
            string key,
            Windows.UI.Color fallback)
        {
            try
            {
                object value = Microsoft.UI.Xaml.Application.Current.Resources[key];
                Microsoft.UI.Xaml.Media.Brush brush =
                    value as Microsoft.UI.Xaml.Media.Brush;
                if (brush != null)
                {
                    return brush;
                }
            }
            catch
            {
            }

            return new SolidColorBrush(fallback);
        }
    }

    internal sealed class Win32TrayMenu
    {
        private const uint MfString = 0x00000000;
        private const uint MfGrayed = 0x00000001;
        private const uint MfSeparator = 0x00000800;
        private const uint TpmRightButton = 0x00000002;
        private const uint TpmNoNotify = 0x00000080;
        private const uint TpmReturnCmd = 0x00000100;
        private const uint BalanceCommand = 100;
        private const uint OpenCommand = 101;
        private const uint RestartCommand = 102;
        private const uint ForceStopCommand = 103;
        private const uint ExitCommand = 104;

        private readonly IntPtr _ownerWindow;
        private string _balanceText = "余额：正在查询...";
        private bool _running;

        public Win32TrayMenu(IntPtr ownerWindow)
        {
            _ownerWindow = ownerWindow;
        }

        public event Action BalanceClicked = delegate { };
        public event Action OpenClicked = delegate { };
        public event Action RestartClicked = delegate { };
        public event Action ForceStopClicked = delegate { };
        public event Action ExitClicked = delegate { };

        public void ShowAtCursor()
        {
            NativeMethods.POINT cursor;
            NativeMethods.GetCursorPos(out cursor);
            IntPtr menu = NativeMethods.CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return;
            }

            try
            {
                NativeMethods.AppendMenu(menu, MfString, new UIntPtr(BalanceCommand), _balanceText);
                NativeMethods.AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
                NativeMethods.AppendMenu(
                    menu,
                    MfString | (_running ? 0 : MfGrayed),
                    new UIntPtr(OpenCommand),
                    "打开页面");
                NativeMethods.AppendMenu(
                    menu,
                    MfString,
                    new UIntPtr(RestartCommand),
                    _running ? "重启 DSH 服务" : "启动 DSH 服务");
                NativeMethods.AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
                NativeMethods.AppendMenu(
                    menu,
                    MfString | (_running ? 0 : MfGrayed),
                    new UIntPtr(ForceStopCommand),
                    "强行终止");
                NativeMethods.AppendMenu(
                    menu,
                    MfString,
                    new UIntPtr(ExitCommand),
                    "退出");

                NativeMethods.SetForegroundWindow(_ownerWindow);
                uint command = NativeMethods.TrackPopupMenuEx(
                    menu,
                    TpmRightButton | TpmNoNotify | TpmReturnCmd,
                    cursor.X,
                    cursor.Y,
                    _ownerWindow,
                    IntPtr.Zero);
                NativeMethods.PostMessage(
                    _ownerWindow,
                    NativeMethods.WM_NULL,
                    IntPtr.Zero,
                    IntPtr.Zero);

                switch (command)
                {
                    case BalanceCommand:
                        BalanceClicked();
                        break;
                    case OpenCommand:
                        OpenClicked();
                        break;
                    case RestartCommand:
                        RestartClicked();
                        break;
                    case ForceStopCommand:
                        ForceStopClicked();
                        break;
                    case ExitCommand:
                        ExitClicked();
                        break;
                }
            }
            finally
            {
                NativeMethods.DestroyMenu(menu);
            }
        }

        public void SetBalance(string text, string tooltip)
        {
            if (!String.IsNullOrEmpty(text))
            {
                _balanceText = text;
            }
        }

        public void SetRunning(bool running)
        {
            _running = running;
        }

        public void Close()
        {
        }
    }

    internal sealed class NativeTrayIcon : IDisposable
    {
        private const int WM_APP = 0x8000;
        private const int TrayCallbackMessage = WM_APP + 1;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_CONTEXTMENU = 0x007B;
        private const int NIM_ADD = 0x00000000;
        private const int NIM_MODIFY = 0x00000001;
        private const int NIM_DELETE = 0x00000002;
        private const int NIM_SETVERSION = 0x00000004;
        private const int NIF_MESSAGE = 0x00000001;
        private const int NIF_ICON = 0x00000002;
        private const int NIF_TIP = 0x00000004;
        private const int NIF_INFO = 0x00000010;
        private const int NIF_SHOWTIP = 0x00000080;
        private const int NOTIFYICON_VERSION_4 = 4;
        private const int NIIF_INFO = 0x00000001;
        private const int NIIF_WARNING = 0x00000002;
        private const int NIIF_USER = 0x00000004;
        private const int NIIF_LARGE_ICON = 0x00000020;
        private const uint WM_TIMER = 0x0113;
        private static readonly UIntPtr RestoreTimerId = new UIntPtr(0xD501);

        private readonly int _id;
        private readonly NativeMethods.WndProcDelegate _windowProc;
        private readonly string _className;
        private readonly IntPtr _instance;
        private readonly IntPtr _windowHandle;
        private readonly IntPtr _iconHandle;
        private readonly bool _ownsIcon;
        private readonly uint _taskbarCreatedMessage;
        private string _tooltip;
        private bool _restorePending;
        private int _restoreAttempts;
        private bool _disposed;

        public NativeTrayIcon(int id, string tooltip, Icon appIcon)
        {
            _id = id;
            _tooltip = TrimTooltip(tooltip);
            _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");
            _windowProc = WindowProc;
            _className = "DeepSeekHarnessTray." + Guid.NewGuid().ToString("N");
            _instance = NativeMethods.GetModuleHandle(null);

            NativeMethods.WNDCLASSEX windowClass = new NativeMethods.WNDCLASSEX();
            windowClass.cbSize = Marshal.SizeOf(typeof(NativeMethods.WNDCLASSEX));
            windowClass.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_windowProc);
            windowClass.hInstance = _instance;
            windowClass.lpszClassName = _className;
            if (NativeMethods.RegisterClassEx(ref windowClass) == 0)
            {
                throw new InvalidOperationException(
                    "创建托盘消息窗口失败：" + Marshal.GetLastWin32Error().ToString());
            }

            _windowHandle = NativeMethods.CreateWindowEx(
                0,
                _className,
                Constants.Title,
                0,
                0,
                0,
                0,
                0,
                IntPtr.Zero,
                IntPtr.Zero,
                _instance,
                IntPtr.Zero);
            if (_windowHandle == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    "创建托盘隐藏窗口失败：" + Marshal.GetLastWin32Error().ToString());
            }

            _iconHandle = LoadTrayIcon(appIcon, out _ownsIcon);
            // Explorer normally runs below this administrator launcher. Allow only
            // its registered taskbar-recreated message through the window's UIPI filter.
            if (_taskbarCreatedMessage != 0)
                NativeMethods.ChangeWindowMessageFilterEx(_windowHandle, _taskbarCreatedMessage, 1, IntPtr.Zero);
            if (!AddIcon(false))
            {
                throw new InvalidOperationException(
                    "添加系统托盘图标失败：" + Marshal.GetLastWin32Error().ToString());
            }

        }

        private bool AddIcon(bool allowExisting)
        {
            NativeMethods.NOTIFYICONDATA data = CreateData();
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
            data.uCallbackMessage = TrayCallbackMessage;
            data.hIcon = _iconHandle;
            data.szTip = _tooltip;
            if (!NativeMethods.Shell_NotifyIcon(NIM_ADD, ref data)
                && (!allowExisting || !NativeMethods.Shell_NotifyIcon(NIM_MODIFY, ref data))) return false;
            data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
            NativeMethods.Shell_NotifyIcon(NIM_SETVERSION, ref data);
            return true;
        }

        private void RestoreIcon()
        {
            if (_disposed) return;
            _restoreAttempts++;
            if (AddIcon(true) || _restoreAttempts >= 30)
            {
                _restorePending = false;
                NativeMethods.KillTimer(_windowHandle, RestoreTimerId);
                return;
            }
            _restorePending = true;
            NativeMethods.SetTimer(_windowHandle, RestoreTimerId, 1000, IntPtr.Zero);
        }

        public event Action ContextMenuRequested = delegate { };
        public event Action DoubleClick = delegate { };

        public IntPtr WindowHandle
        {
            get { return _windowHandle; }
        }

        public void UpdateTip(string tooltip)
        {
            if (_disposed)
            {
                return;
            }

            NativeMethods.NOTIFYICONDATA data = CreateData();
            data.uFlags = NIF_TIP | NIF_SHOWTIP;
            _tooltip = TrimTooltip(tooltip);
            data.szTip = _tooltip;
            if (!NativeMethods.Shell_NotifyIcon(NIM_MODIFY, ref data) && !_restorePending)
            {
                _restoreAttempts = 0;
                RestoreIcon();
            }
        }

        public bool ShowBalloon(string message, bool critical)
        {
            if (_disposed)
            {
                return false;
            }

            string title = Constants.Title;
            string body = message.Length > 255 ? message.Substring(0, 255) : message;

            NativeMethods.NOTIFYICONDATA data = CreateData();
            data.uFlags = NIF_INFO;
            data.szInfoTitle = title;
            data.szInfo = body;
            data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON;
            data.hBalloonIcon = _iconHandle;
            if (NativeMethods.Shell_NotifyIcon(NIM_MODIFY, ref data))
            {
                return true;
            }

            data = CreateData();
            data.uFlags = NIF_INFO;
            data.szInfoTitle = title;
            data.szInfo = body;
            data.dwInfoFlags = NIIF_USER;
            data.hBalloonIcon = _iconHandle;
            if (NativeMethods.Shell_NotifyIcon(NIM_MODIFY, ref data))
            {
                return true;
            }

            data = CreateData();
            data.uFlags = NIF_INFO;
            data.szInfoTitle = title;
            data.szInfo = body;
            data.dwInfoFlags = critical ? NIIF_WARNING : NIIF_INFO;
            return NativeMethods.Shell_NotifyIcon(NIM_MODIFY, ref data);
        }

        private IntPtr WindowProc(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (!_disposed && _taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
            {
                _restoreAttempts = 0;
                RestoreIcon();
                return IntPtr.Zero;
            }
            if (message == WM_TIMER && unchecked((ulong)wParam.ToInt64()) == RestoreTimerId.ToUInt64())
            {
                if (_restorePending && !_disposed) RestoreIcon();
                return IntPtr.Zero;
            }
            if (message == TrayCallbackMessage)
            {
                int trayMessage = (int)((long)lParam & 0xFFFF);
                if (trayMessage == WM_CONTEXTMENU || trayMessage == WM_RBUTTONUP)
                {
                    ContextMenuRequested();
                }
                else if (trayMessage == WM_LBUTTONDBLCLK)
                {
                    DoubleClick();
                }
            }

            return NativeMethods.DefWindowProc(windowHandle, message, wParam, lParam);
        }

        private NativeMethods.NOTIFYICONDATA CreateData()
        {
            NativeMethods.NOTIFYICONDATA data = new NativeMethods.NOTIFYICONDATA();
            data.cbSize = Marshal.SizeOf(typeof(NativeMethods.NOTIFYICONDATA));
            data.hWnd = _windowHandle;
            data.uID = _id;
            return data;
        }

        private static string TrimTooltip(string value)
        {
            if (String.IsNullOrEmpty(value))
            {
                return Constants.Title;
            }

            return value.Length > 127 ? value.Substring(0, 127) : value;
        }

        private static IntPtr LoadTrayIcon(Icon appIcon, out bool ownsIcon)
        {
            ownsIcon = false;
            try
            {
                string executablePath = Environment.ProcessPath;
                if (!String.IsNullOrEmpty(executablePath))
                {
                    IntPtr large;
                    IntPtr small;
                    if (NativeMethods.ExtractIconEx(executablePath, 0, out large, out small, 1) > 0)
                    {
                        if (small != IntPtr.Zero)
                        {
                            NativeMethods.DestroyIcon(large);
                            ownsIcon = true;
                            return small;
                        }

                        if (large != IntPtr.Zero)
                        {
                            ownsIcon = true;
                            return large;
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                if (appIcon != null)
                {
                    return appIcon.Handle;
                }
            }
            catch
            {
            }

            return NativeMethods.LoadIcon(IntPtr.Zero, new IntPtr(32512));
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _restorePending = false;
            NativeMethods.KillTimer(_windowHandle, RestoreTimerId);
            NativeMethods.NOTIFYICONDATA data = CreateData();
            NativeMethods.Shell_NotifyIcon(NIM_DELETE, ref data);
            if (_windowHandle != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_windowHandle);
            }

            if (!String.IsNullOrEmpty(_className))
            {
                NativeMethods.UnregisterClass(_className, _instance);
            }

            if (_ownsIcon && _iconHandle != IntPtr.Zero)
            {
                NativeMethods.DestroyIcon(_iconHandle);
            }
        }
    }

    internal static class NativeMethods
    {
        internal const int GWL_STYLE = -16;
        internal const int GWL_EXSTYLE = -20;
        internal const long WS_CAPTION = 0x00C00000L;
        internal const long WS_BORDER = 0x00800000L;
        internal const long WS_DLGFRAME = 0x00400000L;
        internal const long WS_THICKFRAME = 0x00040000L;
        internal const long WS_SYSMENU = 0x00080000L;
        internal const long WS_POPUP = unchecked((int)0x80000000);
        internal const int WS_EX_LAYERED = 0x00080000;
        internal const int WS_EX_TOOLWINDOW = 0x00000080;
        internal const int WS_EX_APPWINDOW = 0x00040000;
        internal const int WS_EX_NOACTIVATE = 0x08000000;
        internal const int LWA_ALPHA = 0x00000002;
        internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        internal const int DWMWCP_ROUND = 2;
        internal const int DWMWA_BORDER_COLOR = 34;
        internal const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        internal const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        internal const uint AW_SLIDE = 0x00040000;
        internal const uint AW_VER_NEGATIVE = 0x00000008;
        internal const uint AW_ACTIVATE = 0x00020000;
        internal const uint EVENT_SYSTEM_FOREGROUND = 0x00000003;
        internal const uint WINEVENT_OUTOFCONTEXT = 0x00000000;
        internal const int WH_MOUSE_LL = 14;
        internal const int WM_LBUTTONDOWN = 0x0201;
        internal const int WM_RBUTTONDOWN = 0x0204;
        internal const int WM_MBUTTONDOWN = 0x0207;
        internal const int WM_XBUTTONDOWN = 0x020B;
        internal const uint WM_NULL = 0x0000;
        internal const uint SWP_NOSIZE = 0x0001;
        internal const uint SWP_NOMOVE = 0x0002;
        internal const uint SWP_NOZORDER = 0x0004;
        internal const uint SWP_NOACTIVATE = 0x0010;
        internal const uint SWP_FRAMECHANGED = 0x0020;
        internal const uint SWP_SHOWWINDOW = 0x0040;
        internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSLLHOOKSTRUCT
        {
            public POINT Point;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public int uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WNDCLASSEX
        {
            public int cbSize;
            public int style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate void WinEventDelegate(
            IntPtr hook,
            uint eventType,
            IntPtr windowHandle,
            int objectId,
            int childId,
            uint eventThread,
            uint eventTime);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr dataPointer);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint RegisterWindowMessage(string message);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr changeFilter);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern UIntPtr SetTimer(IntPtr window, UIntPtr id, uint milliseconds, IntPtr callback);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool KillTimer(IntPtr window, UIntPtr id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool UnregisterClass(string className, IntPtr instance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowEx(
            int extendedStyle,
            string className,
            string windowName,
            int style,
            int x,
            int y,
            int width,
            int height,
            IntPtr parent,
            IntPtr menu,
            IntPtr instance,
            IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint ExtractIconEx(
            string file,
            int iconIndex,
            out IntPtr largeIcon,
            out IntPtr smallIcon,
            uint iconCount);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

        [DllImport("user32.dll")]
        internal static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        internal static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        internal static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetLayeredWindowAttributes(
            IntPtr hWnd,
            uint colorKey,
            byte alpha,
            uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr module,
            WinEventDelegate callback,
            uint processId,
            uint threadId,
            uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UnhookWinEvent(IntPtr hook);

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(
            int hookId,
            LowLevelMouseProc callback,
            IntPtr module,
            uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(
            IntPtr hook,
            int code,
            IntPtr message,
            IntPtr dataPointer);

        [DllImport("user32.dll")]
        internal static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmSetWindowAttribute(
            IntPtr window,
            int attribute,
            ref int value,
            int valueSize);

        [DllImport("user32.dll")]
        internal static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AppendMenu(
            IntPtr menu,
            uint flags,
            UIntPtr itemId,
            string itemText);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint TrackPopupMenuEx(
            IntPtr menu,
            uint flags,
            int x,
            int y,
            IntPtr owner,
            IntPtr parameters);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostMessage(
            IntPtr window,
            uint message,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AnimateWindow(
            IntPtr window,
            uint duration,
            uint flags);
    }
}
