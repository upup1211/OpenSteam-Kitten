using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace OpenSteamKitten.Services
{
    /// <summary>壳/内核两条线的检查结果（纯数据，不含 UI）。</summary>
    public sealed class UpdateCheckResult
    {
        public bool ShellUpdateAvailable { get; set; }
        public bool CoreUpdateAvailable { get; set; }
        public string CurrentShell { get; set; } = "";
        public string LatestShell { get; set; } = "";
        public string CurrentCore { get; set; } = "";
        public string LatestCore { get; set; } = "";
        public string? ZipDownloadUrl { get; set; }
        public string? PackageSha256 { get; set; }
        public string? RemoteManifestJson { get; set; }
        public string ReleaseHtmlUrl { get; set; } = "";
        public string ReleaseName { get; set; } = "";
        public string ReleaseNotes { get; set; } = "";
        public bool ShellContentChanged { get; set; }
        public bool CoreContentChanged { get; set; }
        /// <summary>非 null 表示检查本身失败（网络/解析），调用方自行决定是否提示。</summary>
        public string? ErrorMessage { get; set; }

        public bool AnyUpdateAvailable => ShellUpdateAvailable || CoreUpdateAvailable;
    }

    /// <summary>应用更新的结果。</summary>
    public sealed class UpdateApplyResult
    {
        public enum OutcomeKind
        {
            /// <summary>已原地完成（仅内核，免重启）。Message = 摘要。</summary>
            SuccessRestartFree,
            /// <summary>文件已就位，需要重启替换 exe。Message = update.bat 的绝对路径。</summary>
            SuccessRestartNeeded,
            /// <summary>应用失败。Message = 失败原因（应引导用户手动下载）。</summary>
            FailedNeedsManual
        }

        public OutcomeKind Outcome { get; set; }
        public string Message { get; set; } = "";
    }

    public class UpdateService
    {
        private readonly InstallService? _installService;

        // 官网只需要托管 version.json 和同目录 zip，即可作为自动更新源。
        private const string WEBSITE_UPDATE_BASE_URL = "https://www.weyydsgame.com/wp-content/yutu-steamtools/";
        private const string WEBSITE_MANIFEST_URL = WEBSITE_UPDATE_BASE_URL + "version.json";

        // GitHub Release 回退逻辑仍保留在代码中，但默认关闭；线上以官网清单为唯一权威源。
        private const string REPO_URL = "https://github.com/upup1211/OpenSteam-Kitten";
        private const string RELEASES_PAGE_URL = WEBSITE_UPDATE_BASE_URL;
        private const string ATOM_FEED_URL = REPO_URL + "/releases.atom";
        private static readonly bool EnableGithubReleaseFallback = false;
        private const string ZIP_NAME_PREFIX = "YutuSteamTools-";
        private const string ZIP_NAME_SUFFIX = "-Release.zip";
        private const string PRIMARY_EXE_NAME = "YutuSteamTools.exe";

        // 与 InstallService 保持一致的 3 个核心 DLL
        private static readonly string[] CoreDllNames = { "OpenSteamTool.dll", "dwmapi.dll", "xinput1_4.dll" };
        private const string CoreConfigFileName = "opensteamtool.toml";
        private const string CoreConfigRelativePath = "Resources/dlls/opensteamtool.toml";
        private const string CoreMetadataDirName = "opensteamtool";
        private const string CoreMetadataRelativeDir = "Resources/dlls/opensteamtool/";
        private const string CoreMaintenanceDirName = "maintenance";
        private const string CoreMaintenanceRelativeDir = "Resources/dlls/maintenance/";
        private sealed class UpdateManifest
        {
            public int Schema { get; set; }
            public string Shell { get; set; } = "";
            public string Core { get; set; } = "";
            public PackageDigest? Package { get; set; }
            public Dictionary<string, FileDigest> Files { get; set; } = new Dictionary<string, FileDigest>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class PackageDigest
        {
            public string Name { get; set; } = "";
            public string Url { get; set; } = "";
            public string Sha256 { get; set; } = "";
            public long Size { get; set; }
        }

        private sealed class FileDigest
        {
            public string Sha256 { get; set; } = "";
            public long Size { get; set; }
        }

        private static readonly JsonSerializerOptions ManifestJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        static UpdateService()
        {
            // GitHub API 要求 User-Agent
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "YutuSteamTools");
        }

        public UpdateService(InstallService? installService = null)
        {
            _installService = installService;
        }

        /// <summary>真实 exe 所在目录。单文件发布下比 AppDomain.BaseDirectory 更可靠。</summary>
        private static string AppDir =>
            Path.GetDirectoryName(Environment.ProcessPath) ?? AppDomain.CurrentDomain.BaseDirectory;

        private static string ShellVersionPath => Path.Combine(AppDir, "VERSION");
        private static string CoreVersionPath => Path.Combine(AppDir, "Resources", "dlls", "VERSION.txt");
        private static string ManifestPath => Path.Combine(AppDir, "version.json");
        private static string PendingMarkerPath => Path.Combine(AppDir, "update_pending.json");
        private static string CurrentExeName
        {
            get
            {
                string? name = Path.GetFileName(Environment.ProcessPath);
                return string.IsNullOrWhiteSpace(name) ? PRIMARY_EXE_NAME : name;
            }
        }
        private static string PendingPackagePath => Path.Combine(AppDir, "YutuSteamTools-update.zip");
        private static string UpdateLogPath => Path.Combine(AppDir, "update.log");
        private static string CoreDllDir => Path.Combine(AppDir, "Resources", "dlls");

        public string GetCurrentVersion()
        {
            try
            {
                if (File.Exists(ShellVersionPath))
                    return File.ReadAllText(ShellVersionPath).Trim();
            }
            catch { }
            return "1.1.0";
        }

        public string GetCoreVersion()
        {
            try
            {
                if (File.Exists(CoreVersionPath))
                    return File.ReadAllText(CoreVersionPath).Trim();
            }
            catch { }
            return "未知";
        }

        /// <summary>静默检查壳 + 内核两条线，返回纯数据；任何失败都写入 ErrorMessage，不弹窗。</summary>
        public async Task<UpdateCheckResult> CheckForUpdatesAsync()
        {
            UpdateCheckResult CreateBaseResult() => new UpdateCheckResult
            {
                CurrentShell = GetCurrentVersion(),
                CurrentCore = GetCoreVersion()
            };

            var result = CreateBaseResult();
            UpdateCheckResult? websiteResult = null;

            try
            {
                var websiteManifest = await TryFetchManifestFromUrl(WEBSITE_MANIFEST_URL);
                if (websiteManifest != null)
                {
                    websiteResult = CreateBaseResult();
                    ApplyManifestToResult(
                        websiteResult,
                        websiteManifest.Value.Manifest,
                        websiteManifest.Value.RawJson,
                        $"玉兔 SteamTools v{websiteManifest.Value.Manifest.Shell}",
                        RELEASES_PAGE_URL,
                        ResolvePackageDownloadUrl(websiteManifest.Value.Manifest.Package, websiteManifest.Value.Manifest.Shell));

                    return websiteResult;
                }

                if (!EnableGithubReleaseFallback)
                {
                    result.ErrorMessage =
                        "官网更新清单读取失败。\n\n" +
                        $"请确认已上传：{WEBSITE_MANIFEST_URL}\n" +
                        "同目录还需要放置 version.json 里 package.name 对应的 zip 安装包。";
                    return result;
                }

                result = CreateBaseResult();

                // 1) 拉 Atom feed（网页，不受 api.github.com 的 60/小时限流影响）
                string feedXml;
                using (var resp = await _httpClient.GetAsync(ATOM_FEED_URL))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (websiteResult != null)
                            return websiteResult;

                        result.ErrorMessage = resp.StatusCode == System.Net.HttpStatusCode.Forbidden
                            ? "GitHub 访问受限（可能是代理出口 IP 被限流），请稍后重试"
                            : $"获取发布信息失败 (HTTP {(int)resp.StatusCode})";
                        return result;
                    }
                    feedXml = await resp.Content.ReadAsStringAsync();
                }

                // 2) 解析最新 entry 的 tag + 标题
                if (!TryParseLatestRelease(feedXml, out string rawTag, out string title))
                {
                    if (websiteResult != null)
                        return websiteResult;

                    result.ErrorMessage = "无法解析发布信息（仓库可能还没有 release）";
                    return result;
                }

                result.ReleaseName = title;
                result.LatestShell = rawTag.TrimStart('v'); // 剥 v 前缀
                result.ReleaseHtmlUrl = $"{REPO_URL}/releases/tag/{rawTag}";

                // 3) 探测该 release 的真实资产列表（expanded_assets，网页端点，不受 API 限流）。
                //    历史命名不统一（-Release.zip / -final.zip / 无后缀都有），不硬编码文件名。
                var assets = await FetchAssetUrls(rawTag);

                // version.json（如果该 release 带）
                string? versionJsonUrl = null;
                foreach (var kv in assets)
                {
                    if (kv.Key.Equals("version.json", StringComparison.OrdinalIgnoreCase))
                    {
                        versionJsonUrl = kv.Value;
                        break;
                    }
                }
                var remoteManifest = versionJsonUrl != null ? await TryFetchManifestFromUrl(versionJsonUrl) : null;
                if (remoteManifest != null)
                {
                    result.RemoteManifestJson = remoteManifest.Value.RawJson;
                    result.PackageSha256 = remoteManifest.Value.Manifest.Package?.Sha256;
                }

                string? manifestShell = remoteManifest?.Manifest.Shell;
                string? manifestCore = remoteManifest?.Manifest.Core;
                result.LatestShell = !string.IsNullOrWhiteSpace(manifestShell)
                                    ? manifestShell.TrimStart('v')
                                    : result.LatestShell;
                result.LatestCore = !string.IsNullOrWhiteSpace(manifestCore)
                                    ? manifestCore.TrimStart('v')
                                    : ParseCoreFromReleaseName(title) ?? result.CurrentCore;

                // 4) zip 下载地址：从资产列表里挑真实的（优先 -Release.zip），都没有则回退构造命名
                result.ZipDownloadUrl = PickZipUrl(assets)
                                        ?? $"{REPO_URL}/releases/download/{rawTag}/{ZIP_NAME_PREFIX}{result.LatestShell}{ZIP_NAME_SUFFIX}";

                result.ShellUpdateAvailable = IsNewerVersion(result.CurrentShell, result.LatestShell);
                result.CoreUpdateAvailable = IsNewerVersion(result.CurrentCore, result.LatestCore);

                if (remoteManifest != null)
                {
                    var manifest = remoteManifest.Value.Manifest;
                    if (!result.ShellUpdateAvailable && IsSameVersion(result.CurrentShell, result.LatestShell) &&
                        HasManifestMismatch(manifest, IsShellFile))
                    {
                        result.ShellContentChanged = true;
                        result.ShellUpdateAvailable = true;
                    }

                    if (!result.CoreUpdateAvailable && IsSameVersion(result.CurrentCore, result.LatestCore) &&
                        HasManifestMismatch(manifest, IsCoreFile))
                    {
                        result.CoreContentChanged = true;
                        result.CoreUpdateAvailable = true;
                    }
                }
            }
            catch (Exception ex)
            {
                if (websiteResult != null)
                    return websiteResult;

                result.ErrorMessage = (ex is HttpRequestException || ex is TaskCanceledException)
                    ? "无法连接更新源（请检查网络/代理）"
                    : ex.Message;
            }

            return result;
        }

        /// <summary>
        /// 从 Atom feed 挑语义版本号最高的 release（GitHub 的 releases.atom 排序不可靠，
        /// 第一个 entry 未必是最新版，必须遍历后取最大版本）。
        /// </summary>
        private bool TryParseLatestRelease(string feedXml, out string rawTag, out string title)
        {
            rawTag = "";
            title = "";
            try
            {
                var doc = XDocument.Parse(feedXml);
                var atom = (XNamespace)"http://www.w3.org/2005/Atom";
                if (doc.Root == null) return false;

                foreach (var entry in doc.Root.Elements(atom + "entry"))
                {
                    // id 形如 "tag:github.com,2008:Repository/<repoid>/<TAG>"，最后一段就是 tag
                    string id = entry.Element(atom + "id")?.Value ?? "";
                    var parts = id.Split('/');
                    string tag = parts.Length > 0 ? parts[^1] : "";
                    if (string.IsNullOrEmpty(tag)) continue;

                    string shell = tag.TrimStart('v');
                    if (!IsParsableVersion(shell)) continue; // 跳过非数字版本（如 *-beta、latest）

                    // 比"当前已知最新"还新就更新
                    if (string.IsNullOrEmpty(rawTag) || IsNewerVersion(rawTag.TrimStart('v'), shell))
                    {
                        rawTag = tag;
                        title = entry.Element(atom + "title")?.Value ?? "";
                    }
                }
                return !string.IsNullOrEmpty(rawTag);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>判断字符串是否是纯数字版本号（x.y.z[...]）。用于过滤掉 -beta/latest 之类的 tag。</summary>
        private static bool IsParsableVersion(string v)
        {
            v = (v ?? "").TrimStart('v').Trim();
            if (string.IsNullOrEmpty(v)) return false;
            foreach (string part in v.Split('.'))
            {
                if (!int.TryParse(part, out _)) return false;
            }
            return true;
        }

        /// <summary>从 expanded_assets 端点读某 release 的真实资产列表（filename -> 绝对下载 URL）。</summary>
        private async Task<Dictionary<string, string>> FetchAssetUrls(string rawTag)
        {
            var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string url = $"{REPO_URL}/releases/expanded_assets/{rawTag}";
                string html = await _httpClient.GetStringAsync(url);
                foreach (Match m in Regex.Matches(html, @"/[^""\s]*?/releases/download/[^""\s]+"))
                {
                    string abs = "https://github.com" + m.Value;
                    int slash = abs.LastIndexOf('/');
                    string fileName = slash >= 0 ? abs.Substring(slash + 1) : abs;
                    if (!assets.ContainsKey(fileName))
                        assets[fileName] = abs;
                }
            }
            catch { }
            return assets;
        }

        /// <summary>从资产列表挑 zip：优先 *-Release.zip，其次不含 Debug 的 zip，最后任一 .zip。</summary>
        private static string? PickZipUrl(Dictionary<string, string> assets)
        {
            string? pick(Func<KeyValuePair<string, string>, bool> pred)
            {
                foreach (var kv in assets)
                    if (pred(kv)) return kv.Value;
                return null;
            }
            return pick(kv => kv.Key.EndsWith("-Release.zip", StringComparison.OrdinalIgnoreCase))
                ?? pick(kv => kv.Key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                              && !kv.Key.Contains("Debug", StringComparison.OrdinalIgnoreCase))
                ?? pick(kv => kv.Key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>从 version.json URL 读权威更新清单（CDN，不受 API 限流）。失败返回 null。</summary>
        private async Task<(UpdateManifest Manifest, string RawJson)?> TryFetchManifestFromUrl(string versionJsonUrl)
        {
            try
            {
                using var request = CreateNoCacheGetRequest(versionJsonUrl);
                using var resp = await _httpClient.SendAsync(request);
                if (!resp.IsSuccessStatusCode) return null;
                string body = await resp.Content.ReadAsStringAsync();
                var manifest = JsonSerializer.Deserialize<UpdateManifest>(body, ManifestJsonOptions);
                if (manifest == null) return null;

                manifest.Shell = (manifest.Shell ?? "").Trim().TrimStart('v');
                manifest.Core = (manifest.Core ?? "").Trim().TrimStart('v');
                manifest.Files = NormalizeManifestFiles(manifest.Files);

                if (string.IsNullOrEmpty(manifest.Shell) && string.IsNullOrEmpty(manifest.Core))
                    return null;

                return (manifest, body);
            }
            catch { }
            return null;
        }

        private static HttpRequestMessage CreateNoCacheGetRequest(string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, AddCacheBuster(url));
            request.Headers.CacheControl = new CacheControlHeaderValue
            {
                NoCache = true,
                NoStore = true
            };
            request.Headers.Pragma.ParseAdd("no-cache");
            return request;
        }

        private static string AddCacheBuster(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return url;

            var builder = new UriBuilder(uri);
            string query = builder.Query;
            string stamp = "_yutu_nocache=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            builder.Query = string.IsNullOrWhiteSpace(query)
                ? stamp
                : query.TrimStart('?') + "&" + stamp;
            return builder.Uri.ToString();
        }

        private void ApplyManifestToResult(
            UpdateCheckResult result,
            UpdateManifest manifest,
            string rawJson,
            string releaseName,
            string releaseHtmlUrl,
            string? zipDownloadUrl)
        {
            result.RemoteManifestJson = rawJson;
            result.PackageSha256 = manifest.Package?.Sha256;
            result.ReleaseName = releaseName;
            result.ReleaseHtmlUrl = releaseHtmlUrl;
            result.LatestShell = !string.IsNullOrWhiteSpace(manifest.Shell)
                ? manifest.Shell.TrimStart('v')
                : result.CurrentShell;
            result.LatestCore = !string.IsNullOrWhiteSpace(manifest.Core)
                ? manifest.Core.TrimStart('v')
                : result.CurrentCore;
            result.ZipDownloadUrl = zipDownloadUrl
                ?? ResolvePackageDownloadUrl(manifest.Package, result.LatestShell)
                ?? new Uri(new Uri(WEBSITE_UPDATE_BASE_URL), $"{ZIP_NAME_PREFIX}{result.LatestShell}{ZIP_NAME_SUFFIX}").ToString();

            result.ShellUpdateAvailable = IsNewerVersion(result.CurrentShell, result.LatestShell);
            result.CoreUpdateAvailable = IsNewerVersion(result.CurrentCore, result.LatestCore);

            if (!result.ShellUpdateAvailable && IsSameVersion(result.CurrentShell, result.LatestShell) &&
                HasManifestMismatch(manifest, IsShellFile))
            {
                result.ShellContentChanged = true;
                result.ShellUpdateAvailable = true;
            }

            if (!result.CoreUpdateAvailable && IsSameVersion(result.CurrentCore, result.LatestCore) &&
                HasManifestMismatch(manifest, IsCoreFile))
            {
                result.CoreContentChanged = true;
                result.CoreUpdateAvailable = true;
            }
        }

        private static string? ResolvePackageDownloadUrl(PackageDigest? package, string shellVersion)
        {
            string? candidate = package?.Url;
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = package?.Name;
            if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(shellVersion))
                candidate = $"{ZIP_NAME_PREFIX}{shellVersion.TrimStart('v')}{ZIP_NAME_SUFFIX}";
            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            return Uri.TryCreate(candidate, UriKind.Absolute, out var absolute)
                ? absolute.ToString()
                : new Uri(new Uri(WEBSITE_UPDATE_BASE_URL), candidate).ToString();
        }

        private static Dictionary<string, FileDigest> NormalizeManifestFiles(Dictionary<string, FileDigest>? files)
        {
            var normalized = new Dictionary<string, FileDigest>(StringComparer.OrdinalIgnoreCase);
            if (files == null) return normalized;

            foreach (var kv in files)
            {
                string key = NormalizeRelativePath(kv.Key);
                if (string.IsNullOrEmpty(key) || kv.Value == null) continue;
                normalized[key] = kv.Value;
            }
            return normalized;
        }

        private static bool IsShellFile(string relativePath)
        {
            string rel = NormalizeRelativePath(relativePath);
            return rel.Equals(PRIMARY_EXE_NAME, StringComparison.OrdinalIgnoreCase) ||
                   rel.Equals("VERSION", StringComparison.OrdinalIgnoreCase) ||
                   rel.Equals("version.json", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCoreFile(string relativePath)
        {
            string rel = NormalizeRelativePath(relativePath);
            if (!rel.StartsWith("Resources/dlls/", StringComparison.OrdinalIgnoreCase))
                return false;

            if (rel.StartsWith(CoreMetadataRelativeDir, StringComparison.OrdinalIgnoreCase))
                return true;
            if (rel.StartsWith(CoreMaintenanceRelativeDir, StringComparison.OrdinalIgnoreCase))
                return true;

            if (rel.Equals(CoreConfigRelativePath, StringComparison.OrdinalIgnoreCase))
                return true;

            string name = Path.GetFileName(rel);
            if (name.Equals("VERSION.txt", StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (string dll in CoreDllNames)
            {
                if (name.Equals(dll, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsSameVersion(string a, string b)
        {
            a = (a ?? "").Trim().TrimStart('v');
            b = (b ?? "").Trim().TrimStart('v');
            if (!IsParsableVersion(a) || !IsParsableVersion(b)) return false;

            string[] aParts = a.Split('.');
            string[] bParts = b.Split('.');
            int max = Math.Max(aParts.Length, bParts.Length);
            for (int i = 0; i < max; i++)
            {
                int ai = i < aParts.Length ? int.Parse(aParts[i]) : 0;
                int bi = i < bParts.Length ? int.Parse(bParts[i]) : 0;
                if (ai != bi) return false;
            }
            return true;
        }

        private static bool HasManifestMismatch(UpdateManifest manifest, Func<string, bool> includeFile)
        {
            foreach (var kv in manifest.Files)
            {
                string rel = NormalizeRelativePath(kv.Key);
                if (!includeFile(rel)) continue;
                if (!LocalFileMatches(rel, kv.Value))
                    return true;
            }
            return false;
        }

        public bool LocalFilesMatchManifest(string? manifestJson)
            => LocalFilesMatchManifest(manifestJson, "both");

        public bool LocalFilesMatchManifest(string? manifestJson, string updateKind)
        {
            var manifest = TryParseManifest(manifestJson);
            if (manifest == null) return true;

            bool includeShell = KindIncludesShell(updateKind);
            bool includeCore = KindIncludesCore(updateKind);
            if (!includeShell && !includeCore)
            {
                includeShell = true;
                includeCore = true;
            }

            return !HasManifestMismatch(manifest, rel =>
                (includeShell && IsShellFile(rel)) ||
                (includeCore && IsCoreFile(rel)));
        }

        public static bool KindIncludesShell(string updateKind)
            => updateKind.Equals("shell", StringComparison.OrdinalIgnoreCase) ||
               updateKind.Equals("both", StringComparison.OrdinalIgnoreCase);

        public static bool KindIncludesCore(string updateKind)
            => updateKind.Equals("core", StringComparison.OrdinalIgnoreCase) ||
               updateKind.Equals("both", StringComparison.OrdinalIgnoreCase);

        private static UpdateManifest? TryParseManifest(string? manifestJson)
        {
            if (string.IsNullOrWhiteSpace(manifestJson)) return null;
            try
            {
                var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestJson, ManifestJsonOptions);
                if (manifest == null) return null;
                manifest.Files = NormalizeManifestFiles(manifest.Files);
                manifest.Shell = (manifest.Shell ?? "").Trim().TrimStart('v');
                manifest.Core = (manifest.Core ?? "").Trim().TrimStart('v');
                return manifest;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>从 release 标题里解析内核版本号，如 "v1.1.1 - 内核更新 (OpenSteamTool 1.4.9)" → "1.4.9"。</summary>
        private static string? ParseCoreFromReleaseName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var m = Regex.Match(name, @"OpenSteamTool\s+v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>语义比较：latest 是否严格大于 current。解析失败一律返回 false（避免误报）。</summary>
        public bool IsNewerVersion(string currentVersion, string latestVersion)
        {
            currentVersion = (currentVersion ?? "").TrimStart('v');
            latestVersion = (latestVersion ?? "").TrimStart('v');

            try
            {
                var currentParts = currentVersion.Split('.');
                var latestParts = latestVersion.Split('.');

                for (int i = 0; i < Math.Max(currentParts.Length, latestParts.Length); i++)
                {
                    int currentPart = i < currentParts.Length ? int.Parse(currentParts[i]) : 0;
                    int latestPart = i < latestParts.Length ? int.Parse(latestParts[i]) : 0;

                    if (latestPart > currentPart) return true;
                    if (latestPart < currentPart) return false;
                }
                return false; // 版本相同
            }
            catch
            {
                // 解析失败：不当作"有更新"，避免用 Ordinal 字符串比较把 1.10.0 误判为低于 1.9.0
                return false;
            }
        }

        private static bool LocalFileMatches(string relativePath, FileDigest expected)
        {
            if (expected == null) return true;

            string localPath = Path.Combine(AppDir, NormalizeRelativePath(relativePath).Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(localPath)) return false;

            try
            {
                var info = new FileInfo(localPath);
                if (expected.Size > 0 && info.Length != expected.Size)
                    return false;

                if (!string.IsNullOrWhiteSpace(expected.Sha256))
                {
                    string actual = ComputeSha256(localPath);
                    return actual.Equals(expected.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
                }
                return true;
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

        private static string ComputeSha256(Stream stream)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream));
        }

        private static string NormalizeRelativePath(string relativePath)
            => (relativePath ?? "").Trim().Replace('\\', '/').TrimStart('/');

        /// <summary>
        /// 下载并应用更新。仅内核 → 原地覆盖 DLL（免重启）；壳有更新 → 保留 zip，退出后由脚本解压覆盖安装目录。
        /// </summary>
        public async Task<UpdateApplyResult> ApplyUpdateAsync(
            UpdateCheckResult info, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (info == null || string.IsNullOrEmpty(info.ZipDownloadUrl))
                return Failed("没有可用的下载地址。");

            var manifest = TryParseManifest(info.RemoteManifestJson);

            // 先写 pending marker，再开始应用（用于重启后校验是否成功）
            WritePendingMarker(info);

            string tempZip = Path.Combine(Path.GetTempPath(), $"YutuSteamTools-update-{Guid.NewGuid():N}.zip");
            string extractDir = Path.Combine(Path.GetTempPath(), $"YutuSteamTools-update-{Guid.NewGuid():N}");
            bool tempZipMovedToPendingPackage = false;

            try
            {
                // 1) 下载 zip（增量读，UI 不卡）
                await DownloadUpdatePackageAsync(info.ZipDownloadUrl, tempZip, progress, cancellationToken);

                try
                {
                    VerifyDownloadedPackage(tempZip, manifest, info.ShellUpdateAvailable);
                }
                catch (InvalidDataException)
                {
                    // 线上文件刚替换时，用户可能拿到新清单 + 旧 zip。带 no-cache 再拉一次可避开短暂缓存混包。
                    try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                    await Task.Delay(500, cancellationToken);
                    await DownloadUpdatePackageAsync(info.ZipDownloadUrl, tempZip, progress, cancellationToken);
                    VerifyDownloadedPackage(tempZip, manifest, info.ShellUpdateAvailable);
                }
                progress?.Report(0.9);

                if (!info.ShellUpdateAvailable)
                {
                    // 2a) 仅内核更新：先安装到真实 Steam 根目录，成功后再更新本地缓存，避免版本显示和 Steam 实际文件脱节。
                    if (_installService == null)
                        return Failed("缺少 Steam DLL 安装服务，无法自动应用内核更新。");

                    string coreExtractDir = Path.Combine(extractDir, "core");
                    await Task.Run(() => ExtractCoreFilesFromZip(tempZip, coreExtractDir), cancellationToken);
                    progress?.Report(0.94);

                    bool installedToSteam = await _installService.InstallDllsFromDirectoryAsync(
                        coreExtractDir,
                        confirmOverwrite: false,
                        showResult: false);
                    if (!installedToSteam || !_installService.InstalledDllsMatchSource(coreExtractDir))
                        return Failed("内核下载完成，但写入 Steam 目录失败。请关闭 Steam 后重试，或使用「修复内核 DLL」。");

                    await Task.Run(() => ApplyCoreFilesToLocalCache(coreExtractDir, info.LatestCore), cancellationToken);
                    WriteRemoteManifest(info.RemoteManifestJson);
                    progress?.Report(1.0);

                    string nowCore = GetCoreVersion();
                    string target = (info.LatestCore ?? "").TrimStart('v');
                    if (!string.IsNullOrEmpty(target) && nowCore.Trim() == target &&
                        LocalFilesMatchManifest(info.RemoteManifestJson, "core"))
                    {
                        DeletePendingMarker();
                        return new UpdateApplyResult
                        {
                            Outcome = UpdateApplyResult.OutcomeKind.SuccessRestartFree,
                            Message = $"内核已更新：{info.CurrentCore} → {nowCore}"
                        };
                    }
                    return Failed($"内核校验失败（当前 {nowCore}，目标 {target}）。");
                }
                else
                {
                    // 2b) 壳有更新：不要在当前进程里覆盖资源文件。保留 zip，等进程退出后再自解压覆盖。
                    await Task.Run(() =>
                    {
                        if (File.Exists(PendingPackagePath)) File.Delete(PendingPackagePath);
                        File.Copy(tempZip, PendingPackagePath, overwrite: true);
                        try { File.Delete(tempZip); } catch { }
                        tempZipMovedToPendingPackage = true;
                    }, cancellationToken);
                    progress?.Report(0.96);

                    string? batchPath = GenerateZipApplyScripts(PendingPackagePath);
                    if (batchPath == null)
                    {
                        try { if (File.Exists(PendingPackagePath)) File.Delete(PendingPackagePath); } catch { }
                        return Failed("无法生成更新脚本。");
                    }
                    progress?.Report(1.0);

                    return new UpdateApplyResult
                    {
                        Outcome = UpdateApplyResult.OutcomeKind.SuccessRestartNeeded,
                        Message = batchPath // 把 bat 路径塞进 Message，供调用方启动
                    };
                }
            }
            catch (OperationCanceledException)
            {
                return Failed("更新已取消。");
            }
            catch (Exception ex)
            {
                return Failed(ex.Message);
            }
            finally
            {
                try { if (!tempZipMovedToPendingPackage && File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
            }
        }

        /// <summary>仅内核：从 zip 里挑出 3 个 DLL + VERSION.txt + version.json，原地覆盖。</summary>
        private static void VerifyDownloadedPackage(string zipPath, UpdateManifest? manifest, bool shellUpdate)
        {
            if (manifest?.Package != null && !string.IsNullOrWhiteSpace(manifest.Package.Sha256))
            {
                string actualZipHash = ComputeSha256(zipPath);
                if (!actualZipHash.Equals(manifest.Package.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"下载包校验失败（SHA256 不匹配，清单 {manifest.Package.Sha256.Trim()}，实际 {actualZipHash}）。");
            }

            if (manifest == null || manifest.Files.Count == 0)
                return;

            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var kv in manifest.Files)
            {
                string rel = NormalizeRelativePath(kv.Key);
                bool shouldVerify = shellUpdate ? (IsShellFile(rel) || IsCoreFile(rel)) : IsCoreFile(rel);
                if (!shouldVerify) continue;

                var entry = FindEntry(archive, rel);
                if (entry == null)
                    throw new InvalidDataException($"下载包缺少文件：{rel}");

                if (kv.Value.Size > 0 && entry.Length != kv.Value.Size)
                    throw new InvalidDataException($"下载包文件大小不匹配：{rel}（清单 {kv.Value.Size} 字节，下载包 {entry.Length} 字节）");

                if (!string.IsNullOrWhiteSpace(kv.Value.Sha256))
                {
                    using var stream = entry.Open();
                    string actual = ComputeSha256(stream);
                    if (!actual.Equals(kv.Value.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"下载包文件校验失败：{rel}（清单 {kv.Value.Sha256.Trim()}，实际 {actual}）");
                }
            }
        }

        private static async Task DownloadUpdatePackageAsync(
            string url,
            string destinationPath,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            using var request = CreateNoCacheGetRequest(url);
            using var resp = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            resp.EnsureSuccessStatusCode();
            long? contentLength = resp.Content.Headers.ContentLength;
            if (contentLength.GetValueOrDefault() <= 0)
                progress?.Report(-1);

            using var input = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var fs = File.Create(destinationPath);
            var buffer = new byte[81920];
            long totalRead = 0;

            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0) break;

                await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                totalRead += read;

                long expectedLength = contentLength.GetValueOrDefault();
                if (expectedLength > 0)
                {
                    double downloadProgress = Math.Min(totalRead / (double)expectedLength, 1.0);
                    progress?.Report(downloadProgress * 0.85);
                }
            }
        }

        private static void WriteRemoteManifest(string? manifestJson)
        {
            if (string.IsNullOrWhiteSpace(manifestJson)) return;

            File.WriteAllText(ManifestPath, manifestJson, Encoding.UTF8);
        }

        /// <summary>仅内核：从 zip 里挑出 3 个 DLL 到临时目录，后续只从该目录安装白名单文件。</summary>
        private void ExtractCoreFilesFromZip(string zipPath, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            using var archive = ZipFile.OpenRead(zipPath);

            foreach (string dll in CoreDllNames)
            {
                var entry = FindEntry(archive, dll);
                if (entry == null)
                    throw new InvalidDataException($"下载包缺少内核文件：{dll}");

                entry.ExtractToFile(Path.Combine(targetDir, dll), overwrite: true);
            }

            var versionEntry = FindEntry(archive, "VERSION.txt");
            if (versionEntry != null)
                versionEntry.ExtractToFile(Path.Combine(targetDir, "VERSION.txt"), overwrite: true);

            var configEntry = FindEntry(archive, CoreConfigRelativePath);
            if (configEntry != null)
                configEntry.ExtractToFile(Path.Combine(targetDir, CoreConfigFileName), overwrite: true);

            ExtractMetadataFilesFromZip(archive, targetDir);
        }

        private static void ApplyCoreFilesToLocalCache(string sourceCoreDir, string targetCoreVersion)
        {
            Directory.CreateDirectory(CoreDllDir);

            foreach (string dll in CoreDllNames)
            {
                string source = Path.Combine(sourceCoreDir, dll);
                if (!File.Exists(source))
                    throw new FileNotFoundException($"缺少内核文件：{dll}", source);

                File.Copy(source, Path.Combine(CoreDllDir, dll), overwrite: true);
            }

            foreach (string dir in new[] { CoreMetadataDirName, CoreMaintenanceDirName })
            {
                string source = Path.Combine(sourceCoreDir, dir);
                if (Directory.Exists(source))
                    CopyDirectory(source, Path.Combine(CoreDllDir, dir));
            }

            string configSource = Path.Combine(sourceCoreDir, CoreConfigFileName);
            if (File.Exists(configSource))
                File.Copy(configSource, Path.Combine(CoreDllDir, CoreConfigFileName), overwrite: true);

            string versionSource = Path.Combine(sourceCoreDir, "VERSION.txt");
            if (File.Exists(versionSource))
            {
                File.Copy(versionSource, CoreVersionPath, overwrite: true);
                return;
            }

            string normalizedVersion = (targetCoreVersion ?? "").Trim().TrimStart('v');
            if (string.IsNullOrWhiteSpace(normalizedVersion))
                throw new InvalidDataException("缺少内核版本号，无法写入 VERSION.txt。");

            File.WriteAllText(CoreVersionPath, normalizedVersion, new UTF8Encoding(false));
        }

        private static void ExtractMetadataFilesFromZip(ZipArchive archive, string targetDir)
        {
            foreach (var entry in archive.Entries)
            {
                string rel = NormalizeRelativePath(entry.FullName);
                string metadataRel;
                string supportDir = CoreMetadataDirName;

                if (rel.StartsWith(CoreMetadataRelativeDir, StringComparison.OrdinalIgnoreCase))
                {
                    metadataRel = rel.Substring(CoreMetadataRelativeDir.Length);
                }
                else if (rel.StartsWith(CoreMetadataDirName + "/", StringComparison.OrdinalIgnoreCase))
                {
                    metadataRel = rel.Substring(CoreMetadataDirName.Length + 1);
                }
                else if (rel.StartsWith(CoreMaintenanceRelativeDir, StringComparison.OrdinalIgnoreCase))
                {
                    metadataRel = rel.Substring(CoreMaintenanceRelativeDir.Length);
                    supportDir = CoreMaintenanceDirName;
                }
                else if (rel.StartsWith(CoreMaintenanceDirName + "/", StringComparison.OrdinalIgnoreCase))
                {
                    metadataRel = rel.Substring(CoreMaintenanceDirName.Length + 1);
                    supportDir = CoreMaintenanceDirName;
                }
                else
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(metadataRel) || string.IsNullOrWhiteSpace(entry.Name))
                    continue;

                string metadataRoot = Path.GetFullPath(Path.Combine(targetDir, supportDir))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string targetFile = Path.GetFullPath(Path.Combine(metadataRoot, metadataRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!targetFile.StartsWith(metadataRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Invalid metadata path in update package: {entry.FullName}");

                string? parent = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                entry.ExtractToFile(targetFile, overwrite: true);
            }
        }

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);

            foreach (string sourceFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceDir, sourceFile);
                string targetFile = Path.Combine(targetDir, relative);
                string? parent = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                File.Copy(sourceFile, targetFile, overwrite: true);
            }
        }

        private static ZipArchiveEntry? FindEntry(ZipArchive archive, string fileName)
        {
            string normalized = NormalizeRelativePath(fileName);

            foreach (var e in archive.Entries)
            {
                if (string.Equals(NormalizeRelativePath(e.FullName), normalized, StringComparison.OrdinalIgnoreCase))
                    return e;
            }

            const string resourceDllPrefix = "Resources/dlls/";
            if (normalized.StartsWith(resourceDllPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string stripped = normalized.Substring(resourceDllPrefix.Length);
                foreach (var e in archive.Entries)
                {
                    if (string.Equals(NormalizeRelativePath(e.FullName), stripped, StringComparison.OrdinalIgnoreCase))
                        return e;
                }
            }

            if (!normalized.Contains('/'))
            {
                string requestedName = Path.GetFileName(normalized);
                foreach (var e in archive.Entries)
                {
                    if (string.Equals(e.Name, requestedName, StringComparison.OrdinalIgnoreCase))
                        return e;
                }
            }

            return null;
        }

        /// <summary>生成更新脚本：等本进程退出 → 解压 zip 覆盖当前安装目录 → 重启。</summary>
        private string? GenerateZipApplyScripts(string packagePath)
        {
            int pid = Environment.ProcessId;
            string appDir = AppDir;
            string currentExeName = CurrentExeName;
            string updaterDir = Path.Combine(Path.GetTempPath(), $"YutuSteamTools-updater-{Guid.NewGuid():N}");
            string ps1Path = Path.Combine(updaterDir, "apply-update.ps1");
            string batchPath = Path.Combine(updaterDir, "apply-update.bat");
            string logPath = UpdateLogPath;

            var ps = new StringBuilder();
            ps.AppendLine("$ErrorActionPreference = 'Stop'");
            ps.AppendLine($"$zip = {ToPowerShellLiteral(packagePath)}");
            ps.AppendLine($"$app = {ToPowerShellLiteral(appDir)}");
            ps.AppendLine($"$exe = {ToPowerShellLiteral(currentExeName)}");
            ps.AppendLine($"$log = {ToPowerShellLiteral(logPath)}");
            ps.AppendLine("$extract = Join-Path $env:TEMP ('YutuSteamTools-update-' + [Guid]::NewGuid().ToString('N'))");
            ps.AppendLine("function Write-UpdateLog([string]$message) {");
            ps.AppendLine("    $line = ('{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $message)");
            ps.AppendLine("    Add-Content -LiteralPath $log -Value $line -Encoding UTF8");
            ps.AppendLine("}");
            ps.AppendLine("function Copy-WithRetry([string]$source, [string]$destination) {");
            ps.AppendLine("    $lastError = ''");
            ps.AppendLine("    for ($i = 1; $i -le 30; $i++) {");
            ps.AppendLine("        try {");
            ps.AppendLine("            Copy-Item -LiteralPath $source -Destination $destination -Force");
            ps.AppendLine("            return");
            ps.AppendLine("        } catch {");
            ps.AppendLine("            $lastError = $_.Exception.Message");
            ps.AppendLine("            Start-Sleep -Milliseconds 500");
            ps.AppendLine("        }");
            ps.AppendLine("    }");
            ps.AppendLine("    throw ('Failed to copy file: {0}. Last error: {1}' -f $destination, $lastError)");
            ps.AppendLine("}");
            ps.AppendLine("Set-Content -LiteralPath $log -Value ('{0:yyyy-MM-dd HH:mm:ss} Applying update.' -f (Get-Date)) -Encoding UTF8");
            ps.AppendLine("New-Item -ItemType Directory -Path $extract -Force | Out-Null");
            ps.AppendLine("try {");
            ps.AppendLine("    Write-UpdateLog ('Install dir: ' + $app)");
            ps.AppendLine("    Write-UpdateLog ('Update package: ' + $zip)");
            ps.AppendLine("    if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw ('Update package does not exist: ' + $zip) }");
            ps.AppendLine("    Add-Type -AssemblyName System.IO.Compression.FileSystem");
            ps.AppendLine("    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $extract)");
            ps.AppendLine("    $root = (Get-Item -LiteralPath $extract).FullName.TrimEnd([System.IO.Path]::DirectorySeparatorChar)");
            ps.AppendLine("    Get-ChildItem -LiteralPath $extract -Recurse -File -Force | ForEach-Object {");
            ps.AppendLine("        $relative = $_.FullName.Substring($root.Length).TrimStart(@([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar))");
            ps.AppendLine("        $target = Join-Path $app $relative");
            ps.AppendLine("        $targetDir = Split-Path -Parent $target");
            ps.AppendLine("        if ($targetDir) { New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }");
            ps.AppendLine("        Copy-WithRetry $_.FullName $target");
            ps.AppendLine("    }");
            ps.AppendLine("    Write-UpdateLog 'Update files copied.'");
            ps.AppendLine("    Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue");
            ps.AppendLine("    Write-UpdateLog 'Starting new version.'");
            ps.AppendLine("    Start-Process -FilePath (Join-Path $app $exe) -WorkingDirectory $app");
            ps.AppendLine("} catch {");
            ps.AppendLine("    try { Write-UpdateLog ('Update failed: ' + $_.Exception.Message) } catch { }");
            ps.AppendLine("    try { Start-Process -FilePath (Join-Path $app $exe) -WorkingDirectory $app } catch { }");
            ps.AppendLine("    exit 1");
            ps.AppendLine("}");
            ps.AppendLine("finally {");
            ps.AppendLine("    Remove-Item -LiteralPath $extract -Recurse -Force -ErrorAction SilentlyContinue");
            ps.AppendLine("    Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue");
            ps.AppendLine("}");

            var bat = new StringBuilder();
            bat.AppendLine("@echo off");
            bat.AppendLine("setlocal");
            bat.AppendLine($"set \"PS1={ps1Path}\"");
            bat.AppendLine("set \"BAT=%~f0\"");
            bat.AppendLine($"set \"PID={pid}\"");
            bat.AppendLine($"set \"APP={appDir}\"");
            bat.AppendLine($"set \"EXE={currentExeName}\"");
            bat.AppendLine();
            bat.AppendLine($"rem 等待 PID {pid} 退出（最多 ~60s）");
            bat.AppendLine("for /l %%i in (1,1,60) do (");
            bat.AppendLine("  tasklist /fi \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
            bat.AppendLine("  if errorlevel 1 goto :apply");
            bat.AppendLine("  ping -n 2 127.0.0.1 >nul");
            bat.AppendLine(")");
            bat.AppendLine("goto :apply");
            bat.AppendLine();
            bat.AppendLine(":apply");
            bat.AppendLine("powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%PS1%\"");
            bat.AppendLine("set \"RESULT=%ERRORLEVEL%\"");
            bat.AppendLine("if not \"%RESULT%\"==\"0\" start \"\" /d \"%APP%\" \"%APP%\\%EXE%\"");
            bat.AppendLine("del /f /q \"%BAT%\" 2>nul");
            bat.AppendLine("exit /b %RESULT%");

            try
            {
                Directory.CreateDirectory(updaterDir);
                // Windows PowerShell 5.1 reads BOM-less UTF-8 scripts as ANSI on many systems.
                File.WriteAllText(ps1Path, ps.ToString(), new UTF8Encoding(true));
                File.WriteAllText(batchPath, bat.ToString(), Encoding.Default);
                return batchPath;
            }
            catch
            {
                return null;
            }
        }

        private static string ToPowerShellLiteral(string value)
            => "'" + (value ?? "").Replace("'", "''") + "'";

        // ---------- pending marker（重启后校验） ----------

        private void WritePendingMarker(UpdateCheckResult info)
        {
            try
            {
                string kind = info.ShellUpdateAvailable
                    ? (info.CoreUpdateAvailable ? "both" : "shell")
                    : "core";
                var obj = new
                {
                    targetShell = info.LatestShell ?? "",
                    targetCore = (info.LatestCore ?? "").TrimStart('v'),
                    kind,
                    manifestJson = info.RemoteManifestJson ?? "",
                    logPath = UpdateLogPath,
                    timestamp = DateTimeOffset.UtcNow.ToString("o")
                };
                File.WriteAllText(PendingMarkerPath, JsonSerializer.Serialize(obj));
            }
            catch { }
        }

        public void DeletePendingMarker()
        {
            try { if (File.Exists(PendingMarkerPath)) File.Delete(PendingMarkerPath); }
            catch { }
        }

        /// <summary>读取 pending marker 的目标版本/清单；不存在或解析失败返回 null。</summary>
        public (string TargetShell, string TargetCore, string Kind, string? ManifestJson, string LogPath)? ReadPendingMarker()
        {
            try
            {
                if (!File.Exists(PendingMarkerPath)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(PendingMarkerPath));
                var root = doc.RootElement;
                string ts = root.TryGetProperty("targetShell", out var tsEl) ? (tsEl.GetString() ?? "") : "";
                string tc = root.TryGetProperty("targetCore", out var tcEl) ? (tcEl.GetString() ?? "") : "";
                string kind = root.TryGetProperty("kind", out var kindEl) ? (kindEl.GetString() ?? "") : "";
                string? manifestJson = root.TryGetProperty("manifestJson", out var manifestEl) ? manifestEl.GetString() : null;
                string logPath = root.TryGetProperty("logPath", out var logEl) ? (logEl.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(logPath) && File.Exists(UpdateLogPath))
                    logPath = UpdateLogPath;
                return (ts, tc, kind, manifestJson, logPath);
            }
            catch { return null; }
        }

        public void OpenReleasesPage(string? url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = string.IsNullOrEmpty(url) ? RELEASES_PAGE_URL : url,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        public string ReleasesPageUrl => RELEASES_PAGE_URL;

        private static UpdateApplyResult Failed(string msg) => new UpdateApplyResult
        {
            Outcome = UpdateApplyResult.OutcomeKind.FailedNeedsManual,
            Message = msg
        };
    }
}
