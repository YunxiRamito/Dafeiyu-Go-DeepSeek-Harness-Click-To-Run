using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarnessLauncher.Backup;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Documents;
using Windows.ApplicationModel.DataTransfer;

namespace DeepSeekHarnessLauncher
{
    internal sealed partial class SettingsWindow
    {
        private MigrationView _finalMigration;

        private MigrationView _migrationPageView;
        // The welcome window and the normal settings window have different lifetimes.
        private static string _selectedOfficialFolder;

        private void FinalMigrationOpen_Click(object sender, RoutedEventArgs args) => SelectPage("Migration");

        private void UpdateMigrationPage(bool active)
        {
            if (!active)
            {
                if (_migrationPageView == null || _migrationPageView.Busy) return;
                _migrationPageView.Release();
                _migrationPageView = null;
                MigrationPageHost.Content = null;
                return;
            }
            if (_migrationPageView != null) return;
            _migrationPageView = new MigrationView(this, inline: true);
            _migrationPageView.Attach();
        }

        internal async Task<bool> ShowFinalMigrationAsync()
        {
            if (_migrationPageView?.Busy == true)
            {
                SelectPage("Migration");
                return false;
            }
            if (_finalMigration != null || _settingsClosed || _backupBusy || _dshDataBusy) return false;
            try
            {
                _finalMigration = new MigrationView(this);
                return await _finalMigration.ShowAsync();
            }
            finally { _finalMigration = null; }
        }

        private sealed class MigrationView
        {
            private const string DownloadUrl = "https://www.deepseek.com/download/";
            private readonly SettingsWindow window;
            private readonly ContentDialog dialog;
            private readonly ContentControl page = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ContentTransitions = new TransitionCollection { new ContentThemeTransition() }
            };
            private readonly ScrollViewer scroll;
            private readonly InfoBar message = new InfoBar { IsClosable = false };
            private readonly TextBlock plugins = Count("MigrationPluginCount");
            private readonly TextBlock skills = Count("MigrationSkillCount");
            private readonly TextBlock sessions = Count("MigrationSessionCount");
            private readonly TextBlock hint = Label("正在帮您清点过去的点滴…");
            private readonly TextBox folder = new TextBox
            {
                PlaceholderText = "请选择官方 DeepSeek Harness 安装目录",
                IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
            };
            private readonly StackPanel actions = new StackPanel { Spacing = 6 };
            private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
            private CancellationTokenSource operation;
            private FinalMigrationPlan plan;
            private string root, source, target, backup, official, verifiedArchive;
            private StackPanel welcome;
            private int scanVersion, pathVersion;
            private bool done, scanning, validating, needsStop;
            private bool Ready => !done && operation == null && !scanning && !validating;
            private SettingsWindowHost Host => window._host;

            private readonly Button start, download, cancel;
            private readonly TextBlock heading;
            internal bool Busy => operation != null;

            private bool CanStart
            {
                set
                {
                    if (dialog != null) dialog.IsPrimaryButtonEnabled = value;
                    else start.IsEnabled = value;
                }
            }

            private void SetRunning(bool running)
            {
                CanStart = !running && official != null;
                if (dialog != null)
                {
                    dialog.IsSecondaryButtonEnabled = !running;
                    dialog.CloseButtonText = running ? "取消迁移" : "之后再迁移";
                }
                else
                {
                    download.IsEnabled = !running;
                    cancel.Content = "取消迁移";
                    cancel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            internal MigrationView(SettingsWindow owner, bool inline = false)
            {
                window = owner;
                root = owner._settings.DshRoot;
                if (!String.IsNullOrWhiteSpace(root))
                {
                    try { source = DshPluginCliService.ResolveDshHome(root); }
                    catch (Exception) { source = null; }
                }
                try { target = FinalMigrationService.DefaultTargetHome(); }
                catch (Exception) { target = null; }
                if (!String.IsNullOrEmpty(target))
                    backup = Path.Combine(Path.GetDirectoryName(target), "Dafeiyu-Go 迁移备份");
                AutomationProperties.SetAutomationId(folder, "MigrationOfficialFolder");
                AutomationProperties.SetName(folder, "官方 DeepSeek Harness 安装目录");
                AutomationProperties.SetAutomationId(hint, "FinalMigrationStatus");
                AutomationProperties.SetLiveSetting(hint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
                folder.TextChanged += (_, _) => ValidateFolderAsync();
                Welcome();
                if (inline)
                {
                    scroll = owner.SettingsScroller;
                    heading = Label("最后一程");
                    heading.FontSize = 20;
                    heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    start = ButtonFor("开始迁移", "MigrationStart", PrimaryAction);
                    start.Style = Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"] as Style;
                    start.IsEnabled = false;
                    download = ButtonFor("下载官方版", "MigrationDownload", SecondaryAction);
                    cancel = new Button { Content = "取消迁移", Visibility = Visibility.Collapsed };
                    cancel.Click += (_, _) => Cancel();
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
                        Children = { start, download, cancel } };
                    owner.MigrationPageHost.Content = new StackPanel
                    {
                        Spacing = 16, Children = { heading, page, message, buttons }
                    };
                    return;
                }
                scroll = new ScrollViewer
                {
                    MaxHeight = Math.Clamp(owner.SettingsRoot.ActualHeight - 210, 235, 440),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new StackPanel { Spacing = 8, Children = { page, message } }
                };
                dialog = new ContentDialog
                {
                    XamlRoot = owner.SettingsRoot.XamlRoot, Title = "最后一程", Content = scroll,
                    PrimaryButtonText = "开始迁移", IsPrimaryButtonEnabled = false,
                    SecondaryButtonText = "下载官方版", CloseButtonText = "之后再迁移",
                    DefaultButton = ContentDialogButton.None
                };
                AutomationProperties.SetAutomationId(dialog, "FinalMigrationDialog");
                dialog.PrimaryButtonClick += (_, args) => { args.Cancel = true; PrimaryAction(); };
                dialog.SecondaryButtonClick += (_, args) => { args.Cancel = true; SecondaryAction(); };
                dialog.Closing += (_, args) =>
                {
                    if (operation != null) { args.Cancel = true; Cancel(); }
                };
                dialog.Opened += (_, _) => Attach();
            }

            internal void Attach()
            {
                ScanAsync();
                if (!String.IsNullOrEmpty(_selectedOfficialFolder))
                {
                    folder.Text = _selectedOfficialFolder;
                    // A TextBox populated before Loaded can skip the first TextChanged.
                    ValidateFolderAsync();
                }
            }

            private async void PrimaryAction()
            {
                if (operation != null) return;
                if (done)
                {
                    if (!File.Exists(verifiedArchive)) { Warn("找不到刚才的备份了，请先保留大肥鱼。"); return; }
                    if (Host.IsPreview) return;
                    try { Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true }); }
                    catch { Warn("请打开 Windows 设置，在「已安装的应用」里选择 Dafeiyu-Go。"); }
                    return;
                }
                if (!Ready || window._backupBusy || window._dshDataBusy)
                {
                    if (Ready) Warn("请等手上的备份或导入完成，再开始迁移。");
                    return;
                }
                try { await TransferAsync(); }
                catch (Exception ex) { Warn("这次没能完成迁移。原来的数据还在。", ex.Message); }
            }

            private void SecondaryAction()
            {
                if (operation != null) return;
                if (done)
                {
                    done = false;
                    verifiedArchive = official = null;
                    message.IsOpen = false;
                    page.Content = welcome;
                    if (dialog != null)
                    {
                        dialog.Title = "最后一程";
                        dialog.PrimaryButtonText = "开始迁移";
                        dialog.SecondaryButtonText = "下载官方版";
                        dialog.DefaultButton = ContentDialogButton.None;
                    }
                    else
                    {
                        heading.Text = "最后一程";
                        start.Content = "开始迁移";
                        download.Content = "下载官方版";
                        start.Visibility = Visibility.Visible;
                        AutomationProperties.SetAutomationId(start, "MigrationStart");
                        AutomationProperties.SetAutomationId(download, "MigrationDownload");
                    }
                    SetRunning(false);
                    Attach();
                    scroll.ChangeView(null, 0, null, true);
                    return;
                }
                if (!UrlLauncher.TryOpen(DownloadUrl, out _))
                    Warn("没能打开浏览器，请复制这个地址下载官方版。", DownloadUrl);
            }

            internal void Release()
            {
                lifetime.Cancel();
                lifetime.Dispose();
            }

            internal async Task<bool> ShowAsync()
            {
                try { await dialog.ShowAsync(); return !done; }
                finally { Release(); }
            }

            internal void RequestClose()
            {
                if (operation == null) dialog?.Hide();
                else Cancel();
            }

            private void Cancel()
            {
                if (operation == null) return;
                operation.Cancel();
                if (dialog != null) dialog.CloseButtonText = "正在取消…";
                else cancel.Content = "正在取消…";
            }

            private static TextBlock Label(string text) => new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap
            };

            private static TextBlock Count(string id)
            {
                var value = new TextBlock
                {
                    Text = "…", FontSize = 25, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                AutomationProperties.SetAutomationId(value, id);
                return value;
            }

            private static void AddMetric(Grid grid, string name, TextBlock count)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                var label = Label(name);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.Opacity = 0.78;
                var group = new StackPanel { Spacing = 2, Children = { count, label } };
                Grid.SetColumn(group, grid.ColumnDefinitions.Count - 1);
                grid.Children.Add(group);
            }

            private void Warn(string title, string detail = null)
            {
                message.Severity = InfoBarSeverity.Warning;
                message.Title = title;
                message.Message = detail ?? "";
                message.IsOpen = true;
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!lifetime.IsCancellationRequested && (dialog != null || window.MigrationPage.Visibility == Visibility.Visible))
                        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                });
            }

            private Button ButtonFor(string text, string id, Action action)
            {
                var button = new Button { Content = text };
                AutomationProperties.SetAutomationId(button, id);
                button.Click += (_, _) =>
                {
                    if (operation != null) return;
                    try { action(); }
                    catch (Exception ex) { Warn("刚才没能打开，请再试一次。", ex.Message); }
                };
                return button;
            }

            private void Welcome()
            {
                var body = new StackPanel { Spacing = 12 };
                var farewell = Label("谢谢你陪 Dafeiyu-GO 走了这么久。这是最后一个版本，项目也要告一段落了。我们推荐你把珍贵的对话和技能带到官方 DeepSeek Harness。");
                farewell.LineHeight = 22;
                body.Children.Add(farewell);
                var thanks = Label("有你一路相伴，值了！");
                thanks.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                body.Children.Add(thanks);
                var metrics = new Grid { ColumnSpacing = 6 };
                AddMetric(metrics, "插件", plugins);
                AddMetric(metrics, "Skill", skills);
                AddMetric(metrics, "会话", sessions);
                body.Children.Add(new Border
                {
                    Style = window.SettingsRoot.Resources["SettingsCardStyle"] as Style,
                    Padding = new Thickness(8, 10, 8, 10), Child = metrics
                });
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var browse = ButtonFor("选择目录", "MigrationBrowse", () =>
                {
                    var path = Pick("选择官方 DeepSeek Harness 的安装目录");
                    if (!String.IsNullOrWhiteSpace(path)) folder.Text = path;
                });
                Grid.SetColumn(browse, 1);
                row.Children.Add(folder);
                row.Children.Add(browse);
                body.Children.Add(row);
                hint.FontSize = 13;
                hint.Opacity = 0.83;
                body.Children.Add(hint);
                body.Children.Add(actions);
                welcome = body;
                page.Content = body;
            }

            private string Pick(string title) => NativeFolderPicker.Pick(window._windowHandle, title);

            private async void ScanAsync()
            {
                if (lifetime.IsCancellationRequested || done || operation != null) return;
                var version = ++scanVersion;
                var token = lifetime.Token;
                var scanRoot = root;
                var scanHome = source;
                scanning = true;
                plan = null;
                plugins.Text = skills.Text = sessions.Text = "…";
                CanStart = false;
                message.IsOpen = false;
                hint.Text = "正在帮您清点过去的点滴…";
                actions.Children.Clear();
                try
                {
                    if (String.IsNullOrWhiteSpace(scanHome)) return;
                    var found = await Task.Run(() => FinalMigrationService.Preview(scanRoot, scanHome, token), token);
                    if (token.IsCancellationRequested || scanVersion != version) return;
                    plan = found;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Host.Log("迁移清点失败：" + ex.GetType().Name); }
                finally
                {
                    if (!token.IsCancellationRequested && scanVersion == version)
                    {
                        scanning = false;
                        plugins.Text = plan?.PluginCount.ToString("N0") ?? "—";
                        skills.Text = plan?.SkillCount.ToString("N0") ?? "—";
                        sessions.Text = plan?.SessionCount.ToString("N0") ?? "—";
                        needsStop = window.DshDataServiceIsActive();
                        RefreshActions();
                    }
                }
            }

            private async void ValidateFolderAsync()
            {
                if (lifetime.IsCancellationRequested || done || operation != null) return;
                int version = ++pathVersion;
                var token = lifetime.Token;
                var path = folder.Text.Trim().Trim('"');
                _selectedOfficialFolder = path;
                official = null;
                validating = true;
                message.IsOpen = false;
                CanStart = false;
                if (!scanning && !String.IsNullOrEmpty(path)) hint.Text = "正在检查官方版安装目录…";
                try
                {
                    if (String.IsNullOrEmpty(path)) return;
                    await Task.Delay(180, token);
                    if (version != pathVersion) return;
                    var valid = await Task.Run(() =>
                    {
                        var dir = DshInstaller.Shared.Backup.Official.Migration.DataPath(path);
                        return File.Exists(Path.Combine(dir, "DeepSeek Harness.exe"))
                            && DshPluginCliService.IsDesktopInstall(dir) ? dir : null;
                    }, token);
                    if (!token.IsCancellationRequested && pathVersion == version) official = valid;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Host.Log("官方版目录暂不可用：" + ex.GetType().Name); }
                finally
                {
                    if (!token.IsCancellationRequested && version == pathVersion)
                    {
                        validating = false;
                        RefreshActions();
                    }
                }
            }

            private void RefreshActions()
            {
                if (!Ready) return;
                CanStart = false;
                actions.Children.Clear();
                if (plan == null || (plan.SessionFiles == 0 && plan.SkillFiles == 0))
                {
                    hint.Text = "还没找到可迁移的会话或技能。可以帮我们指一下旧数据的位置吗？";
                    actions.Children.Add(ButtonFor("选择旧数据", "MigrationSource", () =>
                    {
                        var path = Pick("选择旧版的 .dsh 数据目录");
                        if (String.IsNullOrWhiteSpace(path)) return;
                        var nested = Path.Combine(path, ".dsh");
                        source = Directory.Exists(nested) ? nested : path;
                        root = source == nested && !String.Equals(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(path) != null ? path : null;
                        ScanAsync();
                    }));
                    return;
                }
                if (needsStop)
                {
                    hint.Text = "请先保存手上的工作，等旧服务停下来，我们再搬家。";
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    row.Children.Add(ButtonFor("停止旧服务", "MigrationStop", () => { Host.StopService(); WaitForStopAsync(); }));
                    row.Children.Add(ButtonFor("重新检查", "MigrationRescan", ScanAsync));
                    actions.Children.Add(row);
                    return;
                }
                if (String.IsNullOrEmpty(target) || String.IsNullOrEmpty(backup))
                {
                    hint.Text = "没能找到官方版的数据位置。请选择您使用的 DSH_HOME 文件夹。";
                    actions.Children.Add(ButtonFor("选择数据位置", "MigrationTarget", () =>
                    {
                        var path = Pick("选择官方版实际使用的数据目录");
                        if (String.IsNullOrWhiteSpace(path) || Path.GetDirectoryName(path) == null) return;
                        target = path;
                        backup = Path.Combine(Path.GetDirectoryName(path), "Dafeiyu-Go 迁移备份");
                        RefreshActions();
                    }));
                    return;
                }
                if (official == null)
                {
                    hint.Text = String.IsNullOrWhiteSpace(folder.Text)
                        ? "选好官方版的安装目录，我们就可以出发了。"
                        : "这里没找到官方桌面端，请选择包含 DeepSeek Harness.exe 和内置命令行工具的文件夹。";
                    return;
                }
                hint.Text = "已找到官方版。将先备份，再迁移会话、附件和个人技能。插件请在官方版重新安装。";
                CanStart = true;
            }

            private async void WaitForStopAsync()
            {
                int version = scanVersion;
                for (int i = 0; i < 15; ++i)
                {
                    await Task.Delay(650);
                    if (lifetime.IsCancellationRequested || done || operation != null || version != scanVersion) return;
                    if (!window.DshDataServiceIsActive()) { ScanAsync(); return; }
                }
                hint.Text = "旧服务还在运行，请退出正在使用它的应用，再点「重新检查」。";
            }

            private async Task TransferAsync()
            {
                if (plan == null || official == null || target == null || backup == null) return;
                if (Host.IsPreview)
                {
                    Warn("现在是预览模式，您的数据不会被改动。");
                    return;
                }
                if (window.DshDataServiceIsActive() || !Host.TryBeginDshDataTransfer())
                {
                    needsStop = true;
                    RefreshActions();
                    return;
                }
                var tokenSource = new CancellationTokenSource();
                operation = tokenSource;
                var previous = page.Content;
                try
                {
                    SetRunning(true);
                    message.IsOpen = false;
                    var progress = new ProgressBar { IsIndeterminate = true };
                    var status = Label("正在检查官方版和剩余空间…");
                    AutomationProperties.SetAutomationId(status, "MigrationProgress");
                    page.Content = new StackPanel { Spacing = 14, Children = { status, progress,
                        Label("我们会先备份，再把会话和个人技能带过去。原来的文件会完整保留。") } };
                    var report = window.BackupProgress((_, percent) =>
                    {
                        if (operation != tokenSource || tokenSource.IsCancellationRequested || !Double.IsFinite(percent)) return;
                        progress.IsIndeterminate = false;
                        progress.Value = Math.Clamp(percent, 0, 100);
                        status.Text = percent < 50 ? "正在为您保存一份本地备份…" :
                            percent < 85 ? "正在迁移会话、附件和个人技能…" : "就快好了，正在逐个核对文件…";
                    });
                    var result = await Task.Run(() => QuickMigration.Run(plan, true, true, official, target, backup, report, tokenSource.Token));
                    if (result.Ok || !String.IsNullOrWhiteSpace(result.ArchivePath))
                    {
                        done = true;
                        ShowResult(result);
                    }
                    else
                    {
                        page.Content = previous;
                        if (result.Canceled) Warn("已取消迁移，原来的数据都还在。");
                        else
                        {
                            Warn("暂时没能搬过去，原来的数据都还在。", result.Error);
                            actions.Children.Clear();
                            actions.Children.Add(ButtonFor("换个备份位置", "MigrationBackup", () =>
                            {
                                var path = Pick("选一个您自己使用的备份文件夹");
                                if (String.IsNullOrWhiteSpace(path)) return;
                                backup = path;
                                message.IsOpen = false;
                                RefreshActions();
                            }));
                        }
                    }
                }
                finally
                {
                    operation = null;
                    tokenSource.Dispose();
                    Host.EndDshDataTransfer();
                    if (!done)
                    {
                        if (!ReferenceEquals(page.Content, previous)) page.Content = previous;
                        SetRunning(false);
                    }
                }
            }

            private const string HelpPrompt =
                "我在 Windows 上用 Dafeiyu-GO 1.8.9 把数据迁移到了官方 DeepSeek Harness。"
                + "迁移助手已备份并逐一核对文件，但使用官方版时遇到了问题。请先问我具体症状和官方版版本，再带我一步一步排查。"
                + "先做只读检查，确认官方版使用的数据目录和 DSH_HOME，区分会话、附件、个人技能和需手动重装的插件。"
                + "请保留旧版、原始数据、官方版已有数据和迁移备份。不要直接卸载、删除或覆盖文件。"
                + "如需改动，请先说明风险、备份和恢复方法，等我确认。请勿索要密钥、令牌、完整日志、对话内容或备份文件。";

            private static TextBlock Link(string text, string id, Action action)
            {
                var paragraph = Label("");
                var link = new Hyperlink();
                link.Inlines.Add(new Run { Text = text });
                AutomationProperties.SetAutomationId(link, id);
                AutomationProperties.SetName(link, text);
                link.Click += (_, _) => action();
                paragraph.Inlines.Add(link);
                return paragraph;
            }

            private static void AddHelpLink(StackPanel body)
            {
                var feedback = Label("");
                feedback.IsTextSelectionEnabled = true;
                feedback.Visibility = Visibility.Collapsed;
                AutomationProperties.SetLiveSetting(feedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
                body.Children.Add(Link("出现问题？复制提示词让 DeepSeek 帮你", "MigrationHelp", () =>
                {
                    try
                    {
                        var package = new DataPackage();
                        package.SetText(HelpPrompt);
                        Clipboard.SetContent(package);
                        try { Clipboard.Flush(); } catch { }
                        feedback.Text = "已复制。粘贴到 DeepSeek，再告诉它你遇到了什么问题。";
                    }
                    catch
                    {
                        feedback.Text = "剪贴板暂时不可用，可以选中下面这段话手动复制。\n" + HelpPrompt;
                    }
                    feedback.Visibility = Visibility.Visible;
                }));
                body.Children.Add(feedback);
            }

            private void ShowResult(FinalMigrationResult result)
            {
                var body = new StackPanel { Spacing = 12 };
                bool verified = result.Ok && result.Verified && !result.Canceled && !result.BackupOnly
                    && plan.Warnings.Length == 0 && File.Exists(result.ArchivePath);
                var title = verified ? "都搬好了，谢谢您一路相伴！" :
                    result.BackupOnly ? "已经为您备份好了" : "先别急着告别";
                verifiedArchive = verified ? result.ArchivePath : null;
                if (dialog != null)
                {
                    dialog.Title = title;
                    dialog.PrimaryButtonText = verified ? "卸载" : "";
                    dialog.SecondaryButtonText = "重新迁移";
                    dialog.CloseButtonText = verified ? "" : "关闭";
                    dialog.IsPrimaryButtonEnabled = verified;
                    dialog.IsSecondaryButtonEnabled = true;
                    dialog.DefaultButton = ContentDialogButton.None;
                }
                else
                {
                    heading.Text = title;
                    cancel.Visibility = Visibility.Collapsed;
                    start.Visibility = verified ? Visibility.Visible : Visibility.Collapsed;
                    start.Content = "卸载";
                    start.IsEnabled = verified;
                    download.Content = "重新迁移";
                    download.IsEnabled = true;
                    if (verified) AutomationProperties.SetAutomationId(start, "MigrationUninstall");
                    AutomationProperties.SetAutomationId(download, "MigrationAgain");
                }
                if (verified)
                {
                    body.Children.Add(Label("会话、附件和个人技能已逐一核对。请打开官方版，看看熟悉的对话和附件是否都在。插件需要在官方版重新安装。"));
                    body.Children.Add(Label("如果一切都好，就可以和大肥鱼说再见了。点「卸载」后，请在 Windows 中选择 Dafeiyu-Go，保留官方版、用户数据和备份。"));
                }
                else if (result.BackupOnly)
                    body.Children.Add(Label("您和官方版用的是同一个数据目录，不用再搬一次。请保留原目录，直接到官方版看看吧。"));
                else
                {
                    body.Children.Add(Label("还有些文件没能核对完成。请先保留大肥鱼和备份，别急着卸载。"));
                    body.Children.Add(Label(result.Canceled ? "迁移已取消，写入的文件会保留。" :
                        !String.IsNullOrWhiteSpace(result.Summary) ? result.Summary : "请确认官方版已退出，检查剩余磁盘空间后重试。"));
                    if (!String.IsNullOrWhiteSpace(result.Error))
                        body.Children.Add(Label(result.Error.Split('\n')[0]));
                    foreach (var warning in plan.Warnings.Concat(result.Warnings).Take(3))
                        body.Children.Add(Label(warning));
                }
                if (!String.IsNullOrWhiteSpace(result.ArchivePath))
                {
                    var file = result.ArchivePath;
                    body.Children.Add(Link("查看我的备份", "MigrationViewBackup", () =>
                    {
                        if (!File.Exists(file)) { Warn("没找到备份文件，请先保留原来的数据。"); return; }
                        try { OpenDirectory(Path.GetDirectoryName(file)); }
                        catch { Warn("暂时没能打开备份目录。", Path.GetDirectoryName(file)); }
                    }));
                }
                if (verified) AddHelpLink(body);
                page.Content = body;
                if (dialog != null || window.MigrationPage.Visibility == Visibility.Visible)
                    scroll.ChangeView(null, 0, null, true);
            }
        }
    }
}
