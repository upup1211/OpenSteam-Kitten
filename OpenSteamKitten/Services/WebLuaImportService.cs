using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace OpenSteamKitten.Services
{
    public sealed class WebLuaImportService
    {
        private const long MaxLuaBytes = 2 * 1024 * 1024;
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        private readonly LuaFileService _luaFileService;

        public WebLuaImportService(LuaFileService luaFileService)
        {
            _luaFileService = luaFileService;
        }

        public async Task<string> ImportFromOfficialUrlAsync(Uri downloadUri, string? appid, string? displayName = null)
        {
            if (!IsAllowedOfficialDownloadUri(downloadUri))
                throw new InvalidOperationException("只允许从 3ALua / WEsteam 官网短时导入链接安装 Lua。");

            string safeAppid = NormalizeAppid(appid);
            if (string.IsNullOrWhiteSpace(safeAppid))
                safeAppid = NormalizeAppid(GetQueryValue(downloadUri, "appid", "app_id", "appId"));
            if (string.IsNullOrWhiteSpace(safeAppid))
                throw new InvalidOperationException("导入链接缺少 AppID，无法生成 Steam 可识别的 Lua 文件名。");

            if (string.IsNullOrWhiteSpace(displayName))
                displayName = GetQueryValue(downloadUri, "name", "title", "game_name", "gameName");

            string tempDir = Path.Combine(Path.GetTempPath(), "YutuSteamTools", "Imports");
            Directory.CreateDirectory(tempDir);

            string fileName = safeAppid + ".lua";
            string tempPath = Path.Combine(tempDir, fileName);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
                request.Headers.UserAgent.ParseAdd("YutuSteamTools/1.5.12");

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    string errorText = await ReadSmallTextAsync(response.Content);
                    string message = string.IsNullOrWhiteSpace(errorText)
                        ? $"官网返回状态码 {(int)response.StatusCode}"
                        : errorText.Trim();
                    throw new InvalidOperationException(message);
                }

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > MaxLuaBytes)
                    throw new InvalidOperationException("Lua 文件过大，已取消导入。");

                await using (var input = await response.Content.ReadAsStreamAsync())
                await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await CopyToFileWithLimitAsync(input, output, MaxLuaBytes);
                }

                ValidateLuaPayload(tempPath);

                if (!await _luaFileService.AddLuaFileAsync(tempPath))
                    throw new InvalidOperationException("Lua 文件写入 Steam 目录失败。");

                _luaFileService.SaveLuaDisplayName(safeAppid, displayName);

                return _luaFileService.GetLuaDirectory();
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Temporary cleanup should not hide the import result.
                }
            }
        }

        private static bool IsAllowedOfficialDownloadUri(Uri uri)
        {
            if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            string[] allowedHosts =
            {
                "www.weyydsgame.com",
                "weyydsgame.com",
                "www.3alua.com",
                "3alua.com"
            };

            if (!allowedHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
                return false;

            string path = uri.AbsolutePath.TrimEnd('/');
            return path.EndsWith("/wp-json/steamtools/v1/download-client", StringComparison.OrdinalIgnoreCase)
                || string.Equals(GetQueryValue(uri, "rest_route"), "/steamtools/v1/download-client", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeAppid(string? appid)
        {
            string value = (appid ?? string.Empty).Trim();
            if (value.Length == 0)
                return string.Empty;

            foreach (char ch in value)
            {
                if (!char.IsDigit(ch))
                    return string.Empty;
            }

            return value;
        }

        private static string? GetQueryValue(Uri uri, params string[] names)
        {
            string raw = uri.Query.TrimStart('?');
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            foreach (string part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pair = part.Split('=', 2);
                string key = Uri.UnescapeDataString(pair[0].Replace("+", " "));
                foreach (string name in names)
                {
                    if (!key.Equals(name, StringComparison.OrdinalIgnoreCase))
                        continue;

                    return pair.Length > 1
                        ? Uri.UnescapeDataString(pair[1].Replace("+", " "))
                        : string.Empty;
                }
            }

            return null;
        }

        private static async Task CopyToFileWithLimitAsync(Stream input, Stream output, long maxBytes)
        {
            byte[] buffer = new byte[81920];
            long total = 0;

            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length));
                if (read <= 0)
                    break;

                total += read;
                if (total > maxBytes)
                    throw new InvalidOperationException("Lua 文件过大，已取消导入。");

                await output.WriteAsync(buffer.AsMemory(0, read));
            }
        }

        private static void ValidateLuaPayload(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
                throw new InvalidOperationException("官网下载的 Lua 文件为空。");

            byte[] prefix = File.ReadAllBytes(path);
            int take = Math.Min(prefix.Length, 512);
            string head = Encoding.UTF8.GetString(prefix, 0, take).TrimStart('\uFEFF', '\r', '\n', '\t', ' ');

            if (head.StartsWith("<", StringComparison.Ordinal) ||
                head.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                head.Contains("<!doctype", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("官网下载返回了网页内容，不是 Lua 文件。");
            }

            if (head.StartsWith("{", StringComparison.Ordinal) ||
                head.StartsWith("[", StringComparison.Ordinal) ||
                head.Contains("未购买", StringComparison.OrdinalIgnoreCase) ||
                head.Contains("未解锁", StringComparison.OrdinalIgnoreCase) ||
                head.Contains("not purchased", StringComparison.OrdinalIgnoreCase) ||
                head.Contains("not unlocked", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("官网下载返回了未授权或错误内容，不是 Lua 文件。");
            }
        }

        private static async Task<string> ReadSmallTextAsync(HttpContent content)
        {
            try
            {
                string text = await content.ReadAsStringAsync();
                return text.Length > 500 ? text.Substring(0, 500) : text;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
