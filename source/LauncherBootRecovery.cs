using System;
using System.IO;
using System.Windows.Forms;

namespace DeepSeekHarnessLauncher
{
    internal static class LauncherBootRecovery
    {
        internal enum Choice { Retry, Migrate, Close }

        internal static string MissingRuntime(string root, string node)
        {
            if (String.IsNullOrWhiteSpace(root)) return "没有找到 DeepSeek Harness 本体。";
            if (String.IsNullOrWhiteSpace(node)) return "没有找到 Node.js。";
            return null;
        }

        internal static bool ValidRoot(string path)
            => !String.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
                && File.Exists(Path.Combine(path, @"node_modules\@deepseek-ai\dsh\lib\bin.js"));

        internal static Choice Ask(string problem, bool missingRoot, out string selectedRoot)
        {
            selectedRoot = null;
            var choose = new TaskDialogButton("选择 DSH 目录");
            var retry = new TaskDialogButton("重新检测");
            var migrate = new TaskDialogButton("直接迁移数据");
            var page = new TaskDialogPage
            {
                Caption = "Dafeiyu-Go",
                Heading = problem,
                Text = (missingRoot
                    ? "请选择原来的 DSH 安装目录，或在修复安装后重新检测。"
                    : "请确认 Node.js 已安装并且路径有效，然后重新检测。")
                    + "\r\n\r\n如果只想带走历史会话，可以直接迁移，无需启动旧服务。",
                AllowCancel = true,
                Icon = TaskDialogIcon.Warning
            };
            if (missingRoot) page.Buttons.Add(choose);
            page.Buttons.Add(retry);
            page.Buttons.Add(migrate);
            page.Buttons.Add(TaskDialogButton.Close);
            while (true)
            {
                var answer = TaskDialog.ShowDialog(page);
                if (answer == migrate) return Choice.Migrate;
                if (answer == retry) return Choice.Retry;
                if (answer != choose) return Choice.Close;
                using var picker = new FolderBrowserDialog
                {
                    Description = "选择含有 node_modules 的原 DSH 安装目录",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false
                };
                if (picker.ShowDialog() != DialogResult.OK) continue;
                if (ValidRoot(picker.SelectedPath))
                {
                    selectedRoot = picker.SelectedPath;
                    return Choice.Retry;
                }
                page.Heading = "这个目录中没有找到 DSH 启动文件。";
                page.Text = @"请确认目录中有 node_modules\@deepseek-ai\dsh\lib\bin.js。只有 .dsh 数据目录时，请选择「直接迁移数据」。";
            }
        }
    }
}
