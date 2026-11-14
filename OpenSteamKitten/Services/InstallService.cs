using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using OpenSteamKitten.Utils;
using MessageBox = OpenSteamKitten.YutuMessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace OpenSteamKitten.Services
{
    public class InstallService
    {
        private readonly SteamPathService _steamPathService;

        private enum RootConfigAction
        {
            None,
            Created,
            Updated
        }

        public InstallService(SteamPathService steamPathService)
        {
            _steamPathService = steamPathService;
        }

        public async Task<bool> InstallDllsAsync(bool confirmOverwrite = true, bool showResult = true)
        {
            string sourceDllDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "dlls");
            return await InstallDllsFromDirectoryAsync(sourceDllDir, confirmOverwrite, showResult);
        }

        public async Task<bool> InstallDllsFromDirectoryAsync(
            string sourceDllDir,
            bool confirmOverwrite = true,
            bool showResult = true)
        {
            string? steamPath = ResolveSteamPathForInstall();
            if (string.IsNullOrEmpty(steamPath))
            {
                MessageBox.Show("未找到 Steam 安装路径！\n请手动选择 Steam 安装目录，目录内必须包含 steam.exe。",
                    "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            try
            {
                // 预先检查所有文件状态
                var lockedFiles = new List<string>();
                var existingFiles = new List<string>();
                var missingSourceFiles = new List<string>();

                foreach (var dllName in OpenSteamToolFiles.KernelDlls)
                {
                    string source = Path.Combine(sourceDllDir, dllName);
                    string dest = Path.Combine(steamPath, dllName);

                    if (!File.Exists(source))
                    {
                        missingSourceFiles.Add(dllName);
                        continue;
                    }

                    if (File.Exists(dest))
                    {
                        existingFiles.Add(dllName);
                        if (!FilesEqual(source, dest) && SteamProcessHelper.IsFileLocked(dest))
                        {
                            lockedFiles.Add(dllName);
                        }
                    }
                }

                // 检查是否有缺失的源文件
                if (missingSourceFiles.Count > 0)
                {
                    MessageBox.Show($"找不到以下源文件:\n{string.Join("\n", missingSourceFiles)}\n\n" +
                        $"BaseDirectory: {AppDomain.CurrentDomain.BaseDirectory}\n" +
                        $"请确保程序文件完整。",
                        "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }

                // 如果有文件被占用，询问是否关闭 Steam
                if (lockedFiles.Count > 0)
                {
                    var lockedResult = MessageBox.Show(
                        $"以下文件正在被占用(可能 Steam 正在运行):\n{string.Join("\n", lockedFiles)}\n\n是否尝试关闭 Steam 进程后继续安装？",
                        "文件被占用",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (lockedResult == MessageBoxResult.Yes)
                    {
                        if (!SteamProcessHelper.TerminateSteamProcesses())
                        {
                            MessageBox.Show("无法关闭 Steam 进程。\n请手动关闭 Steam 后重试。",
                                "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        }
                        else
                        {
                            // 等待进程完全退出
                            await Task.Delay(1000);
                        }
                    }
                }

                // 如果有文件已存在，统一询问是否覆盖
                if (confirmOverwrite && existingFiles.Count > 0)
                {
                    var result = MessageBox.Show(
                        $"以下文件已存在于 Steam 目录:\n{string.Join("\n", existingFiles)}\n\n是否覆盖？",
                        "确认覆盖",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.No)
                    {
                        MessageBox.Show("已取消安装。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                        return false;
                    }
                }

                // 执行安装
                var installedFiles = new List<string>();
                var failedFiles = new List<string>();
                int installedDllCount = 0;

                foreach (var dllName in OpenSteamToolFiles.KernelDlls)
                {
                    try
                    {
                        string source = Path.Combine(sourceDllDir, dllName);
                        string dest = Path.Combine(steamPath, dllName);

                        if (!FilesEqual(source, dest))
                        {
                            await Task.Run(() => File.Copy(source, dest, overwrite: true));
                            installedFiles.Add(dllName);
                        }
                        installedDllCount++;
                    }
                    catch (Exception ex)
                    {
                        failedFiles.Add($"{dllName} ({ex.Message})");
                    }
                }

                // 显示安装结果
                foreach (string supportDir in OpenSteamToolFiles.SupportDirectories)
                {
                    try
                    {
                        string source = Path.Combine(sourceDllDir, supportDir);
                        if (Directory.Exists(source))
                        {
                            int copied = await Task.Run(() => CopyDirectory(source, Path.Combine(steamPath, supportDir)));
                            if (copied > 0)
                                installedFiles.Add($"{supportDir}\\* ({copied})");
                        }
                    }
                    catch (Exception ex)
                    {
                        failedFiles.Add($"{supportDir} ({ex.Message})");
                    }
                }

                try
                {
                    string configSource = Path.Combine(sourceDllDir, OpenSteamToolFiles.RootConfigFileName);
                    if (File.Exists(configSource))
                    {
                        string configDest = Path.Combine(steamPath, OpenSteamToolFiles.RootConfigFileName);
                        RootConfigAction action = await Task.Run(() => EnsureRootConfig(configSource, configDest));
                        if (action != RootConfigAction.None)
                            installedFiles.Add(OpenSteamToolFiles.RootConfigFileName);
                    }
                }
                catch (Exception ex)
                {
                    failedFiles.Add($"{OpenSteamToolFiles.RootConfigFileName} ({ex.Message})");
                }

                if (installedFiles.Count > 0)
                {
                    string message = $"成功安装 {installedFiles.Count} 个文件:\n{string.Join("\n", installedFiles)}";

                    if (failedFiles.Count > 0)
                    {
                        message += $"\n\n安装失败 {failedFiles.Count} 个文件:\n{string.Join("\n", failedFiles)}";
                    }

                    message += "\n\n请重启 Steam 以使更改生效。";

                    if (showResult)
                    {
                        MessageBox.Show(message, "安装完成", MessageBoxButton.OK,
                            failedFiles.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
                    }
                    return failedFiles.Count == 0 && installedDllCount == OpenSteamToolFiles.KernelDlls.Length;
                }
                else
                {
                    if (showResult)
                    {
                        MessageBox.Show($"安装失败:\n{string.Join("\n", failedFiles)}",
                            "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    return false;
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                MessageBox.Show($"安装失败: 权限不足\n{ex.Message}\n\n请尝试以管理员身份运行本程序。",
                    "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            catch (IOException ex)
            {
                MessageBox.Show($"安装失败: {ex.Message}\n\n文件可能正在被占用，请关闭 Steam 后重试。",
                    "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"安装失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private string? ResolveSteamPathForInstall()
        {
            string? steamPath = _steamPathService.GetSteamPath();
            if (!string.IsNullOrEmpty(steamPath))
                return steamPath;

            return _steamPathService.PromptForSteamPath();
        }

        private static int CopyDirectory(string sourceDir, string targetDir)
        {
            int copied = 0;
            Directory.CreateDirectory(targetDir);

            foreach (string sourceFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceDir, sourceFile);
                string targetFile = Path.Combine(targetDir, relative);
                string? parent = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                File.Copy(sourceFile, targetFile, overwrite: true);
                copied++;
            }

            return copied;
        }

        private static RootConfigAction EnsureRootConfig(string source, string target)
        {
            if (!File.Exists(source))
                return RootConfigAction.None;

            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            if (!File.Exists(target))
            {
                File.Copy(source, target, overwrite: false);
                return RootConfigAction.Created;
            }

            string text = File.ReadAllText(target);
            string updated = ForceManifestUrlManifestDeX(text);
            if (updated == text)
                return RootConfigAction.None;

            File.WriteAllText(target, updated, new UTF8Encoding(false));
            return RootConfigAction.Updated;
        }

        public bool InstalledDllsMatchSource(string sourceDllDir)
        {
            string? steamPath = _steamPathService.GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
                return false;

            foreach (var dllName in OpenSteamToolFiles.KernelDlls)
            {
                string source = Path.Combine(sourceDllDir, dllName);
                string dest = Path.Combine(steamPath, dllName);
                if (!FilesEqual(source, dest))
                    return false;
            }

            if (!RootConfigUsesManifestDeXIfBundled(sourceDllDir, steamPath))
                return false;

            return MetadataFilesMatchSource(sourceDllDir, steamPath);
        }

        private static bool RootConfigUsesManifestDeXIfBundled(string sourceDllDir, string steamPath)
        {
            string source = Path.Combine(sourceDllDir, OpenSteamToolFiles.RootConfigFileName);
            if (!File.Exists(source))
                return true;

            string dest = Path.Combine(steamPath, OpenSteamToolFiles.RootConfigFileName);
            try
            {
                return File.Exists(dest) && ManifestUrlIsManifestDeX(File.ReadAllText(dest));
            }
            catch
            {
                return false;
            }
        }

        private static bool MetadataFilesMatchSource(string sourceDllDir, string steamPath)
        {
            foreach (string supportDir in OpenSteamToolFiles.SupportDirectories)
            {
                string source = Path.Combine(sourceDllDir, supportDir);
                if (!Directory.Exists(source)) continue;
                foreach (string sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(source, sourceFile);
                    if (!FilesEqual(sourceFile, Path.Combine(steamPath, supportDir, relative)))
                        return false;
                }
            }

            return true;
        }

        private static bool FilesEqual(string left, string right)
        {
            try
            {
                if (!File.Exists(left) || !File.Exists(right))
                    return false;

                var leftInfo = new FileInfo(left);
                var rightInfo = new FileInfo(right);
                if (leftInfo.Length != rightInfo.Length)
                    return false;

                return ComputeSha256(left).Equals(ComputeSha256(right), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream));
        }

        private static string ForceManifestUrlManifestDeX(string text)
        {
            string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = new List<string>(normalized.Split('\n'));

            bool inManifest = false;
            int manifestHeaderIndex = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Trim();
                if (IsTomlHeader(trimmed))
                {
                    if (inManifest)
                    {
                        lines.Insert(i, "url = \"manifestdex\"");
                        return string.Join(newline, lines);
                    }

                    inManifest = trimmed.Equals("[manifest]", StringComparison.OrdinalIgnoreCase);
                    if (inManifest)
                        manifestHeaderIndex = i;
                    continue;
                }

                if (inManifest && IsTomlKey(lines[i], "url"))
                {
                    string replacement = GetIndent(lines[i]) + "url = \"manifestdex\"";
                    lines[i] = replacement;
                    return string.Join(newline, lines);
                }
            }

            if (manifestHeaderIndex >= 0)
            {
                lines.Insert(manifestHeaderIndex + 1, "url = \"manifestdex\"");
            }
            else
            {
                if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                    lines.Add("");
                lines.Add("[manifest]");
                lines.Add("url = \"manifestdex\"");
            }

            return string.Join(newline, lines);
        }

        private static bool ManifestUrlIsManifestDeX(string text)
        {
            bool inManifest = false;
            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string trimmed = line.Trim();
                if (IsTomlHeader(trimmed))
                {
                    inManifest = trimmed.Equals("[manifest]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inManifest || !IsTomlKey(line, "url"))
                    continue;

                int equals = line.IndexOf('=');
                if (equals < 0)
                    return false;

                string value = line[(equals + 1)..].Split('#')[0].Trim().Trim('"', '\'');
                return value.Equals("manifestdex", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool IsTomlHeader(string trimmed)
            => trimmed.StartsWith("[", StringComparison.Ordinal) &&
               trimmed.EndsWith("]", StringComparison.Ordinal);

        private static bool IsTomlKey(string line, string key)
        {
            int equals = line.IndexOf('=');
            if (equals < 0)
                return false;

            string candidate = line[..equals].Trim();
            return candidate.Equals(key, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetIndent(string line)
        {
            int i = 0;
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
            return line[..i];
        }

        public bool IsInstalled()
        {
            string? steamPath = _steamPathService.GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
                return false;

            return File.Exists(Path.Combine(steamPath, "OpenSteamTool.dll"));
        }

        public string GetInstallStatus()
        {
            if (!IsInstalled())
                return "未安装";

            string sourceDllDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "dlls");
            return InstalledDllsMatchSource(sourceDllDir) ? "已安装" : "需修复";
        }
    }
}
