using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MessageBox = OpenSteamKitten.YutuMessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace OpenSteamKitten.Services
{
    public sealed class LuaEntry
    {
        public string DisplayName { get; init; } = string.Empty;
        public string AppId { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public DateTime LastWriteTime { get; init; }
        public long Size { get; init; }
        public bool IsInstalledInSteam { get; init; }
    }

    public class LuaFileService
    {
        private readonly SteamPathService _steamPathService;
        private static readonly HttpClient SteamHttp = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        private static readonly Regex LuaAppIdPattern = new Regex(
            @"(?:appid|app_id|AppId|AppID)\D{0,24}(\d{3,12})",
            RegexOptions.Compiled);
        private static readonly Regex LuaNamePattern = new Regex(
            @"(?:\bname\b|\btitle\b|\bgame_name\b|\bgamename\b)\D{0,32}[""']([^""'\r\n]{2,120})[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AcfValuePattern = new Regex(
            @"""(?<key>[^""]+)""\s+""(?<value>[^""]*)""",
            RegexOptions.Compiled);
        private static readonly Regex LibraryPathPattern = new Regex(
            @"""path""\s+""(?<path>[^""]+)""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public LuaFileService(SteamPathService steamPathService)
        {
            _steamPathService = steamPathService;
        }

        public event EventHandler? LuaFileAdded;

        public string GetLuaDirectory()
        {
            return _steamPathService.GetLuaDirectory();
        }

        public string GetDepotCacheDirectory()
        {
            return _steamPathService.GetDepotCacheDirectory();
        }

        public void EnsureLuaDirectoryExists()
        {
            string luaDir = GetLuaDirectory();
            if (!Directory.Exists(luaDir))
            {
                Directory.CreateDirectory(luaDir);
            }
        }

        public void EnsureDepotCacheDirectoryExists()
        {
            string depotCacheDir = GetDepotCacheDirectory();
            if (!Directory.Exists(depotCacheDir))
            {
                Directory.CreateDirectory(depotCacheDir);
            }
        }

        public IReadOnlyList<LuaEntry> ListLuaEntries()
        {
            string luaDir = GetLuaDirectory();
            if (!Directory.Exists(luaDir))
                return Array.Empty<LuaEntry>();

            var nameCache = ReadNameCache();
            var steamApps = ReadSteamApps();
            var entries = new List<LuaEntry>();
            foreach (string path in Directory.EnumerateFiles(luaDir, "*.lua", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    entries.Add(CreateLuaEntry(path, nameCache, steamApps));
                }
                catch
                {
                    // 文件可能正被 Steam 或外部工具改动，刷新列表时跳过即可。
                }
            }

            return entries
                .OrderBy(entry => long.TryParse(entry.AppId, out long appId) ? appId : long.MaxValue)
                .ThenBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public bool DeleteLuaEntry(LuaEntry entry)
        {
            bool deleted = DeleteLuaEntry(entry, out string? errorMessage);
            if (!deleted && !string.IsNullOrWhiteSpace(errorMessage))
                MessageBox.Show($"删除入库清单失败: {errorMessage}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return deleted;
        }

        public bool DeleteLuaEntry(LuaEntry entry, out string? errorMessage)
        {
            if (string.IsNullOrWhiteSpace(entry.FullPath))
            {
                errorMessage = "文件路径无效";
                return false;
            }

            try
            {
                errorMessage = null;
                string luaDir = Path.GetFullPath(GetLuaDirectory());
                string fullPath = Path.GetFullPath(entry.FullPath);
                string luaDirWithSeparator = luaDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(luaDirWithSeparator, StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = "文件不在 Steam Lua 目录内";
                    return false;
                }

                if (!fullPath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = "不是 Lua 文件";
                    return false;
                }

                if (!File.Exists(fullPath))
                {
                    errorMessage = "文件不存在";
                    return false;
                }

                File.Delete(fullPath);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        public void SaveLuaDisplayName(string appId, string? displayName)
        {
            string safeAppId = NormalizeAppId(appId);
            string safeName = CleanDisplayName(displayName);
            if (string.IsNullOrWhiteSpace(safeAppId) || string.IsNullOrWhiteSpace(safeName))
                return;

            try
            {
                var cache = ReadNameCache();
                cache[safeAppId] = safeName;

                string cachePath = GetNameCachePath();
                string? dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(cachePath, json);
            }
            catch
            {
                // 名称缓存只是辅助显示，写入失败不影响导入本身。
            }
        }

        public async Task<string> ResolveDisplayNameFromSteamAsync(string? appId, CancellationToken cancellationToken = default)
        {
            string safeAppId = NormalizeAppId(appId);
            if (string.IsNullOrWhiteSpace(safeAppId))
                return string.Empty;

            var cache = ReadNameCache();
            if (cache.TryGetValue(safeAppId, out string? cachedName))
                return cachedName;

            try
            {
                var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={safeAppId}&filters=basic&l=schinese");
                using var response = await SteamHttp.GetAsync(uri, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return string.Empty;

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!document.RootElement.TryGetProperty(safeAppId, out var appElement))
                    return string.Empty;

                if (!appElement.TryGetProperty("success", out var successElement) ||
                    successElement.ValueKind != JsonValueKind.True)
                {
                    return string.Empty;
                }

                if (!appElement.TryGetProperty("data", out var dataElement) ||
                    !dataElement.TryGetProperty("name", out var nameElement))
                {
                    return string.Empty;
                }

                string name = CleanDisplayName(nameElement.GetString());
                if (string.IsNullOrWhiteSpace(name))
                    return string.Empty;

                SaveLuaDisplayName(safeAppId, name);
                return name;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return string.Empty;
            }
        }

        public async Task<bool> AddLuaFileAsync(string filePath)
        {
            try
            {
                string extension = Path.GetExtension(filePath).ToLowerInvariant();

                if (extension == ".lua")
                {
                    if (!File.Exists(filePath))
                    {
                        MessageBox.Show($"文件不存在: {filePath}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        return false;
                    }

                    EnsureLuaDirectoryExists();

                    string fileName = Path.GetFileName(filePath);
                    string destPath = Path.Combine(GetLuaDirectory(), fileName);

                    await Task.Run(() => File.Copy(filePath, destPath, overwrite: true));
                    LuaFileAdded?.Invoke(this, EventArgs.Empty);

                    return true;
                }
                else if (extension == ".manifest")
                {
                    if (!File.Exists(filePath))
                    {
                        MessageBox.Show($"文件不存在: {filePath}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        return false;
                    }

                    EnsureDepotCacheDirectoryExists();

                    string fileName = Path.GetFileName(filePath);
                    string destPath = Path.Combine(GetDepotCacheDirectory(), fileName);

                    await Task.Run(() => File.Copy(filePath, destPath, overwrite: true));

                    return true;
                }
                else
                {
                    MessageBox.Show("只支持 .lua 和 .manifest 文件！", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"添加文件失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        public bool RemoveLuaFile(string fileName)
        {
            try
            {
                string extension = Path.GetExtension(fileName).ToLowerInvariant();
                string filePath;

                if (extension == ".lua")
                {
                    filePath = Path.Combine(GetLuaDirectory(), fileName);
                }
                else if (extension == ".manifest")
                {
                    filePath = Path.Combine(GetDepotCacheDirectory(), fileName);
                }
                else
                {
                    return false;
                }

                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"删除文件失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        public bool LuaDirectoryExists()
        {
            return Directory.Exists(GetLuaDirectory());
        }

        private static LuaEntry CreateLuaEntry(
            string path,
            IReadOnlyDictionary<string, string> nameCache,
            SteamAppIndex steamApps)
        {
            var fileInfo = new FileInfo(path);
            string appId = GetAppIdFromFile(fileInfo);
            string displayName = GetDisplayName(fileInfo, appId, nameCache, steamApps.Names);
            bool isInstalledInSteam = !string.IsNullOrWhiteSpace(appId) && steamApps.InstalledAppIds.Contains(appId);

            return new LuaEntry
            {
                DisplayName = displayName,
                AppId = appId,
                FileName = fileInfo.Name,
                FullPath = fileInfo.FullName,
                LastWriteTime = fileInfo.LastWriteTime,
                Size = fileInfo.Length,
                IsInstalledInSteam = isInstalledInSteam
            };
        }

        private static string GetDisplayName(
            FileInfo fileInfo,
            string appId,
            IReadOnlyDictionary<string, string> nameCache,
            IReadOnlyDictionary<string, string> steamNames)
        {
            if (!string.IsNullOrWhiteSpace(appId))
            {
                if (nameCache.TryGetValue(appId, out string? cachedName))
                    return cachedName;

                if (steamNames.TryGetValue(appId, out string? steamName))
                    return steamName;
            }

            string luaName = GetNameFromLuaFile(fileInfo);
            if (!string.IsNullOrWhiteSpace(luaName))
                return luaName;

            return string.Empty;
        }

        private static string GetAppIdFromFile(FileInfo fileInfo)
        {
            string stem = Path.GetFileNameWithoutExtension(fileInfo.Name);
            if (stem.All(char.IsDigit))
                return stem;

            try
            {
                using var stream = fileInfo.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                char[] buffer = new char[Math.Min(64 * 1024, (int)Math.Min(fileInfo.Length, int.MaxValue))];
                int read = reader.Read(buffer, 0, buffer.Length);
                string preview = new string(buffer, 0, read);
                Match match = LuaAppIdPattern.Match(preview);
                return match.Success ? match.Groups[1].Value : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetNameFromLuaFile(FileInfo fileInfo)
        {
            try
            {
                string preview = ReadFilePreview(fileInfo);
                Match match = LuaNamePattern.Match(preview);
                return match.Success ? CleanDisplayName(match.Groups[1].Value) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static Dictionary<string, string> ReadNameCache()
        {
            try
            {
                string cachePath = GetNameCachePath();
                if (!File.Exists(cachePath))
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                string json = File.ReadAllText(cachePath);
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                    ?? new Dictionary<string, string>();

                return data
                    .Where(pair => !string.IsNullOrWhiteSpace(NormalizeAppId(pair.Key))
                        && !string.IsNullOrWhiteSpace(CleanDisplayName(pair.Value)))
                    .ToDictionary(
                        pair => NormalizeAppId(pair.Key),
                        pair => CleanDisplayName(pair.Value),
                        StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private SteamAppIndex ReadSteamApps()
        {
            var result = new SteamAppIndex();
            string? steamPath = _steamPathService.GetSteamPath();
            if (string.IsNullOrWhiteSpace(steamPath))
                return result;

            foreach (string steamAppsDir in GetSteamAppsDirectories(steamPath))
            {
                if (!Directory.Exists(steamAppsDir))
                    continue;

                IEnumerable<string> manifestFiles;
                try
                {
                    manifestFiles = Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf", SearchOption.TopDirectoryOnly)
                        .ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (string manifestPath in manifestFiles)
                {
                    try
                    {
                        string text = File.ReadAllText(manifestPath);
                        string appId = string.Empty;
                        string name = string.Empty;

                        foreach (Match match in AcfValuePattern.Matches(text))
                        {
                            string key = match.Groups["key"].Value;
                            string value = match.Groups["value"].Value;

                            if (key.Equals("appid", StringComparison.OrdinalIgnoreCase))
                                appId = NormalizeAppId(value);
                            else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
                                name = CleanDisplayName(value);

                            if (!string.IsNullOrWhiteSpace(appId) && !string.IsNullOrWhiteSpace(name))
                                break;
                        }

                        if (!string.IsNullOrWhiteSpace(appId))
                        {
                            result.InstalledAppIds.Add(appId);

                            if (!string.IsNullOrWhiteSpace(name))
                                result.Names[appId] = name;
                        }
                    }
                    catch
                    {
                        // 单个 manifest 读取失败不影响其它条目。
                    }
                }
            }

            return result;
        }

        private static IEnumerable<string> GetSteamAppsDirectories(string steamPath)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(steamPath, "steamapps")
            };

            string libraryFoldersPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(libraryFoldersPath))
            {
                try
                {
                    string text = File.ReadAllText(libraryFoldersPath);
                    foreach (Match match in LibraryPathPattern.Matches(text))
                    {
                        string libraryPath = match.Groups["path"].Value.Replace(@"\\", @"\");
                        if (!string.IsNullOrWhiteSpace(libraryPath))
                            dirs.Add(Path.Combine(libraryPath, "steamapps"));
                    }
                }
                catch
                {
                    // 读不到库目录时保留默认 Steam 库即可。
                }
            }

            return dirs;
        }

        private static string ReadFilePreview(FileInfo fileInfo)
        {
            using var stream = fileInfo.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            char[] buffer = new char[Math.Min(64 * 1024, (int)Math.Min(fileInfo.Length, int.MaxValue))];
            int read = reader.Read(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }

        private static string GetNameCachePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();

            return Path.Combine(localAppData, "YutuSteamTools", "lua-entry-names.json");
        }

        private static string NormalizeAppId(string? appId)
        {
            string value = (appId ?? string.Empty).Trim();
            return value.Length > 0 && value.All(char.IsDigit) ? value : string.Empty;
        }

        private static string CleanDisplayName(string? name)
        {
            string value = Regex.Replace(name ?? string.Empty, @"\s+", " ").Trim();
            if (value.Length > 120)
                value = value.Substring(0, 120).Trim();
            return value;
        }

        private sealed class SteamAppIndex
        {
            public Dictionary<string, string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> InstalledAppIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}
