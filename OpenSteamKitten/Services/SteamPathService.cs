using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Forms = System.Windows.Forms;

namespace OpenSteamKitten.Services
{
    public class SteamPathService
    {
        private const string SteamRegistryKeyPath = @"Software\Valve\Steam";
        private const string SettingsKeyPath = @"Software\YutuSteamTools";
        private const string ManualSteamPathValueName = "SteamPath";

        private string? _cachedSteamPath;

        public string? GetSteamPath()
        {
            if (ValidateSteamPath(_cachedSteamPath))
                return _cachedSteamPath;

            foreach (string candidate in GetCandidateSteamPaths())
            {
                string? normalized = NormalizeSteamPath(candidate);
                if (!ValidateSteamPath(normalized))
                    continue;

                _cachedSteamPath = normalized;
                return normalized;
            }

            return null;
        }

        public bool ValidateSteamPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            return File.Exists(Path.Combine(path, "steam.exe"));
        }

        public string? PromptForSteamPath()
        {
            string? current = GetSteamPath();

            using var dialog = new Forms.FolderBrowserDialog
            {
                Description = "请选择 Steam 安装目录（包含 steam.exe 的目录）",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false
            };

            if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
                dialog.SelectedPath = current;

            if (dialog.ShowDialog() != Forms.DialogResult.OK)
                return null;

            string? selected = NormalizeSteamPath(dialog.SelectedPath);
            if (!ValidateSteamPath(selected))
                return null;

            SaveSteamPath(selected!);
            _cachedSteamPath = selected;
            return selected;
        }

        public void SaveSteamPath(string path)
        {
            string? normalized = NormalizeSteamPath(path);
            if (!ValidateSteamPath(normalized))
                throw new ArgumentException("Steam path must contain steam.exe.", nameof(path));

            using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
            key?.SetValue(ManualSteamPathValueName, normalized!, RegistryValueKind.String);
            _cachedSteamPath = normalized;
        }

        private static IEnumerable<string> GetCandidateSteamPaths()
        {
            string? savedPath = ReadRegistryValue(SettingsKeyPath, ManualSteamPathValueName);
            if (!string.IsNullOrWhiteSpace(savedPath))
                yield return savedPath;

            string? registryPath = ReadRegistryValue(SteamRegistryKeyPath, "SteamPath");
            if (!string.IsNullOrWhiteSpace(registryPath))
                yield return registryPath;

            foreach (string processPath in GetSteamProcessPaths())
                yield return processPath;

            foreach (string commonPath in GetCommonSteamPaths())
                yield return commonPath;
        }

        private static string? ReadRegistryValue(string keyPath, string valueName)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(keyPath);
                return key?.GetValue(valueName)?.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<string> GetSteamProcessPaths()
        {
            var paths = new List<string>();
            Process[] processes;
            try { processes = Process.GetProcessesByName("steam"); }
            catch { return paths; }

            foreach (var process in processes)
            {
                try
                {
                    string? fileName = process.MainModule?.FileName;
                    string? dir = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetDirectoryName(fileName);
                    if (!string.IsNullOrWhiteSpace(dir))
                        paths.Add(dir);
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }

            return paths;
        }

        private static IEnumerable<string> GetCommonSteamPaths()
        {
            var candidates = new List<string?>();

            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFilesX86))
                candidates.Add(Path.Combine(programFilesX86, "Steam"));
            if (!string.IsNullOrWhiteSpace(programFiles))
                candidates.Add(Path.Combine(programFiles, "Steam"));

            try
            {
                foreach (string drive in Directory.GetLogicalDrives())
                {
                    candidates.Add(Path.Combine(drive, "Steam"));
                    candidates.Add(Path.Combine(drive, "Program Files", "Steam"));
                    candidates.Add(Path.Combine(drive, "Program Files (x86)", "Steam"));
                }
            }
            catch
            {
            }

            foreach (string path in candidates.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase)!)
                yield return path;
        }

        private static string? NormalizeSteamPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            try
            {
                return Path.GetFullPath(path.Replace('/', '\\')).TrimEnd('\\');
            }
            catch
            {
                return path.Replace('/', '\\').TrimEnd('\\');
            }
        }

        public string GetLuaDirectory()
        {
            var steamPath = GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
                throw new InvalidOperationException("未找到 Steam 安装路径");

            return Path.Combine(steamPath, "config", "lua");
        }

        public string GetDepotCacheDirectory()
        {
            var steamPath = GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
                throw new InvalidOperationException("未找到 Steam 安装路径");

            // Steam 近期将 depot manifest 缓存移到安装根目录。
            return Path.Combine(steamPath, "depotcache");
        }
    }
}
