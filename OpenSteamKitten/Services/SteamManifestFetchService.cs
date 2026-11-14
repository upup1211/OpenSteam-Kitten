using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSteamKitten.Services;

/// <summary>Fluent-Steam-Lua 风格：PICS 最新 GID -> 分支文件 -> Tag 旧版，并写入 depotcache。</summary>
public sealed class SteamManifestFetchService
{
    private const string Owner = "P-ToyStore";
    private const string Repo = "SteamManifestCache_Pro";
    private const string GitHubMirrorBaseUrl = "https://gh-proxy.com/";
    // Fluent-Steam-Lua 使用的 mani R2 公共地址。R2 中的对象按
    // depotId_gid.manifest 放在桶根目录，一个桶即可服务所有游戏。
    private const string BuiltInR2BaseUrl = "https://pub-d8032e86a2df4deeb8fa90fa5999e3e5.r2.dev";
    private const string BuiltInR2IndexUrl = BuiltInR2BaseUrl + "/manifest-index.json";
    private const string BuiltInR2VersionUrl = BuiltInR2BaseUrl + "/manifest-version.json";
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex DepotLine = new(@"(?i)\baddappid\s*\(\s*(\d+)\s*(?:,|\))", RegexOptions.Compiled);
    private static readonly Regex ManifestPinLine = new(@"(?i)\bsetmanifestid\s*\(\s*(\d+)\s*,\s*[""'](\d+)[""']", RegexOptions.Compiled);
    private static readonly Regex ManifestFile = new(@"^(\d+)_(\d+)\.manifest$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly SteamPathService _steamPathService;
    private static readonly object R2IndexCacheLock = new();
    private static Dictionary<int, string> _cachedR2Manifests = new();
    private static string _cachedR2Version = string.Empty;

    public SteamManifestFetchService(SteamPathService steamPathService) => _steamPathService = steamPathService;

    public async Task<ManifestFetchResult> FetchAsync(
        IProgress<(int done, int total, string text)>? progress = null,
        CancellationToken cancellationToken = default,
        bool quickR2Only = false)
    {
        string? steamPath = _steamPathService.GetSteamPath();
        if (string.IsNullOrWhiteSpace(steamPath)) return ManifestFetchResult.Failed("未检测到 Steam 安装目录。");
        string luaDir = Path.Combine(steamPath, "config", "lua");
        if (!Directory.Exists(luaDir)) return ManifestFetchResult.Failed("Steam/config/lua 目录不存在，请先导入 Lua 清单。");
        var targets = ReadTargets(luaDir);
        if (targets.Count == 0) return ManifestFetchResult.Failed("没有找到可获取的 depot。请先导入包含 addappid 或 setManifestid 的 Lua 清单。");
        string cacheDir = _steamPathService.GetDepotCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        var localManifests = BuildLocalManifestIndex(cacheDir);
        var r2Index = await GetR2ManifestIndexAsync(cancellationToken);
        var r2Manifests = r2Index.Manifests;
        int total = targets.Sum(t => t.DepotIds.Count), done = 0, downloaded = 0, skipped = 0;
        var missing = new List<int>();
        var errors = new List<string>();
        var warnings = new List<string>();
        if (r2Index.Status == R2IndexStatus.NotFound)
        {
            // R2 的公开地址不能列出桶内对象；没有索引时只能使用 Lua/PICS 中已有的 GID。
            // 这正是“R2 有文件但程序找不到”的典型原因，必须让用户看到可操作的提示。
            warnings.Add("R2 的 manifest-index.json 未找到。R2 中只有 depot ID、没有 Lua GID 的清单不会被发现；请运行 tools/Upload-ManifestsToR2.ps1 重新生成并上传索引。");
            progress?.Report((0, total, "R2 清单索引不存在，无法发现只有 depot ID 的清单；请重新运行 R2 上传脚本生成 manifest-index.json…"));
        }
        else if (r2Index.Status == R2IndexStatus.Unavailable)
        {
            warnings.Add("R2 清单索引暂时无法访问，已继续尝试 Steam/PICS 和备用仓库。");
            progress?.Report((0, total, "R2 清单索引暂时无法访问，将继续尝试 Steam/PICS 和备用仓库…"));
        }
        using var fetchGate = new SemaphoreSlim(5, 5);
        // R2 索引已经明确给出 GID 时，先走快速通道，不等待 PICS/GitHub 元数据。
        // 后面的完整查询仍会执行，用于校验 Steam 当前 GID 并补齐 R2 未收录的 depot。
        if (r2Manifests.Count > 0)
        {
            progress?.Report((0, total, "检测到 R2 清单索引，正在立即更新本地 Manifest…"));
            using var r2Gate = new SemaphoreSlim(5, 5);
            var r2Tasks = targets.SelectMany(target => target.DepotIds.Select(async depotId =>
            {
                if (!r2Manifests.TryGetValue(depotId, out string? r2Gid)) return;
                lock (localManifests)
                {
                    if (localManifests.TryGetValue(depotId, out var existing) && existing.Contains(r2Gid))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }
                }

                await r2Gate.WaitAsync(cancellationToken);
                try
                {
                    string name = $"{depotId}_{r2Gid}.manifest";
                    string destination = Path.Combine(cacheDir, name);
                    // R2 命中时必须直接从 R2 下载；索引只负责发现 GID，不能
                    // 再把请求绕回 GitHub，否则自有 Manifest 库不会生效。
                    if (await TryDownloadR2ManifestAsync(depotId, r2Gid, destination, cancellationToken) ||
                        await TryDownloadManifestAsync(
                            $"https://raw.githubusercontent.com/{Owner}/{Repo}/{target.AppId}/{name}",
                            destination,
                            cancellationToken))
                    {
                        lock (localManifests)
                        {
                            if (!localManifests.TryGetValue(depotId, out var existing))
                                localManifests[depotId] = existing = new HashSet<string>(StringComparer.Ordinal);
                            existing.Add(r2Gid);
                        }
                        Interlocked.Increment(ref downloaded);
                    }
                }
                finally
                {
                    r2Gate.Release();
                }
            })).ToArray();
            await Task.WhenAll(r2Tasks);
            // 后台模式只负责检查 R2。不能因为 R2 暂时没有某个 depot 就继续
            // 查询 PICS/GitHub，否则一个缺失条目会把整轮检查拖慢几十秒。
            if (quickR2Only)
                return new ManifestFetchResult(downloaded > 0 || skipped > 0, downloaded, skipped,
                    Array.Empty<int>(), Array.Empty<string>(), cacheDir) { Warnings = warnings };
        }

        int depotStageStarted = 0;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
                if (Volatile.Read(ref depotStageStarted) == 0)
                    progress?.Report((0, total, "等待 20 秒仍未开始获取，网络可能受限，可尝试开启 VPN 或配置代理…"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }, CancellationToken.None);

        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (target, targetCt) =>
        {
            targetCt.ThrowIfCancellationRequested();
            Dictionary<int, string> pics = new();
            try
            {
                pics = await GetPicsDepotGidsAsync(target.AppId, targetCt);
                // DLC depots are often returned only by the DLC app's PICS record,
                // not by the base game. Query the related app IDs from the same Lua
                // file so quick background checks can resolve R2 filenames without
                // requiring manifest-index.json.
                if (quickR2Only && target.RelatedAppIds.Count > 0)
                {
                    var unresolved = new HashSet<int>(target.DepotIds.Where(id => !pics.ContainsKey(id)));
                    foreach (int relatedAppId in target.RelatedAppIds)
                    {
                        if (unresolved.Count == 0) break;
                        if (relatedAppId == target.AppId) continue;
                        try
                        {
                            var relatedPics = await GetPicsDepotGidsAsync(relatedAppId, targetCt);
                            foreach (var pair in relatedPics)
                            {
                                if (!target.DepotIds.Contains(pair.Key)) continue;
                                pics[pair.Key] = pair.Value;
                                unresolved.Remove(pair.Key);
                            }
                        }
                        catch (OperationCanceledException) when (targetCt.IsCancellationRequested) { throw; }
                        catch (Exception ex) { lock (errors) errors.Add($"AppID {relatedAppId} 查询最新 GID 失败: {ex.Message}"); }
                    }
                }
            }
            catch (OperationCanceledException) when (targetCt.IsCancellationRequested) { throw; }
            catch (Exception ex) { lock (errors) errors.Add($"AppID {target.AppId} 查询最新 GID 失败: {ex.Message}"); }
            // 后台轮询只需要 PICS GID + R2 对象，不访问 GitHub API（避免限流拖慢或阻断自动更新）。
            Dictionary<int, string>? branch = quickR2Only ? new Dictionary<int, string>() : null;
            if (!quickR2Only)
            {
                try { branch = await GetBranchFilesAsync(target.AppId, targetCt); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { lock (errors) errors.Add($"AppID {target.AppId} 在仓库中没有分支"); branch = null; }
                catch (OperationCanceledException) when (targetCt.IsCancellationRequested) { throw; }
                catch (Exception ex) { lock (errors) errors.Add($"AppID {target.AppId} 查询仓库分支失败: {ex.Message}"); branch = new(); }
            }

            var depotTasks = target.DepotIds.Select(async depotId =>
            {
                await fetchGate.WaitAsync(targetCt);
                try
                {
                    Interlocked.Exchange(ref depotStageStarted, 1);
                    bool saved = false;
                    var gids = new List<string>();
                    pics.TryGetValue(depotId, out string? latest);
                    string? branchGid = null;
                    if (branch != null) branch.TryGetValue(depotId, out branchGid);
                    target.KnownGids.TryGetValue(depotId, out string? pinnedGid);
                    r2Manifests.TryGetValue(depotId, out string? r2Gid);
                    if (latest != null) gids.Add(latest);
                    if (branchGid != null) gids.Add(branchGid);
                    if (pinnedGid != null) gids.Add(pinnedGid);
                    if (r2Gid != null) gids.Add(r2Gid);
                    // GID 不是递增版本号，不能用数值大小判断新旧。
                    // PICS 是 Steam 当前版本的权威来源；PICS 不可用时再使用 R2 索引、Lua 固定值或仓库值。
                    string? expectedGid = latest ?? r2Gid ?? pinnedGid ?? branchGid;
                    if (expectedGid != null && localManifests.TryGetValue(depotId, out var localGids) && localGids.Contains(expectedGid))
                    {
                        Interlocked.Increment(ref skipped);
                        int current = Interlocked.Increment(ref done);
                        progress?.Report((current, total, $"depot {depotId} 已是最新，跳过"));
                        return;
                    }
                    foreach (string gid in OrderGids(latest, r2Gid, pinnedGid, branchGid))
                    {
                        string name = $"{depotId}_{gid}.manifest";
                        string destination = Path.Combine(cacheDir, name);
                        bool savedFromR2 = r2Gid == gid && await TryDownloadR2ManifestAsync(
                            depotId, gid, destination, targetCt);
                        if (savedFromR2 || await TryDownloadManifestAsync(
                            $"https://raw.githubusercontent.com/{Owner}/{Repo}/{target.AppId}/{name}", destination, targetCt))
                        { saved = true; Interlocked.Increment(ref downloaded); break; }
                    }
                    if (!saved && !quickR2Only)
                    {
                        saved = await TryFetchFromTagsAsync(depotId, cacheDir, targetCt);
                        if (saved) Interlocked.Increment(ref downloaded);
                    }
                    if (!saved) lock (missing) missing.Add(depotId);
                    int completed = Interlocked.Increment(ref done);
                    progress?.Report((completed, total, saved ? $"depot {depotId} 已获取" : $"depot {depotId} 未找到可用 manifest"));
                }
                finally
                {
                    fetchGate.Release();
                }
            }).ToArray();
            await Task.WhenAll(depotTasks);
        });
        return new ManifestFetchResult(downloaded > 0 || skipped > 0, downloaded, skipped, missing.Distinct().OrderBy(id => id).ToList(), errors, cacheDir)
        { Warnings = warnings };
    }

    private static async Task<R2IndexFetchResult> GetR2ManifestIndexAsync(CancellationToken ct)
    {
        try
        {
            string version = string.Empty;
            using (var versionRequest = new HttpRequestMessage(HttpMethod.Get, BuiltInR2VersionUrl))
            {
                versionRequest.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                using var versionResponse = await Http.SendAsync(versionRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                if (versionResponse.IsSuccessStatusCode)
                {
                    using var versionDoc = JsonDocument.Parse(await versionResponse.Content.ReadAsStringAsync(ct));
                    if (versionDoc.RootElement.TryGetProperty("generated_at", out var generated))
                        version = generated.ToString();
                }
            }
            lock (R2IndexCacheLock)
            {
                if (version.Length > 0 && version == _cachedR2Version && _cachedR2Manifests.Count > 0)
                    return new R2IndexFetchResult(new Dictionary<int, string>(_cachedR2Manifests), R2IndexStatus.Available);
            }
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var indexRequest = new HttpRequestMessage(HttpMethod.Get, BuiltInR2IndexUrl);
            indexRequest.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await Http.SendAsync(indexRequest, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new R2IndexFetchResult(new Dictionary<int, string>(), R2IndexStatus.NotFound);
            if (!response.IsSuccessStatusCode)
                return new R2IndexFetchResult(new Dictionary<int, string>(), R2IndexStatus.Unavailable);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(attemptCts.Token));
            var result = new Dictionary<int, string>();
            JsonElement entries = doc.RootElement;
            if (entries.ValueKind == JsonValueKind.Object && entries.TryGetProperty("manifests", out var manifests))
                entries = manifests;

            if (entries.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in entries.EnumerateObject())
                {
                    if (TryParseManifestName(property.Name, out int depotId, out string gid))
                    {
                        AddManifestGid(result, depotId, gid);
                    }
                    else if (int.TryParse(property.Name, out depotId) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        string? value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value) && ulong.TryParse(value, out _))
                            AddManifestGid(result, depotId, value);
                    }
                }
            }
            else if (entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in entries.EnumerateArray())
                {
                    string? name = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var nameElement)
                            ? nameElement.GetString()
                            : null;
                    if (TryParseManifestName(name, out int depotId, out string gid))
                        AddManifestGid(result, depotId, gid);
                }
            }
            lock (R2IndexCacheLock)
            {
                _cachedR2Manifests = new Dictionary<int, string>(result);
                if (version.Length > 0) _cachedR2Version = version;
            }
            return new R2IndexFetchResult(result, R2IndexStatus.Available);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // 索引是增强能力；暂时不可用时继续使用 PICS/Lua/GitHub 链路。
            return new R2IndexFetchResult(new Dictionary<int, string>(), R2IndexStatus.Unavailable);
        }
    }

    private static bool TryParseManifestName(string? value, out int depotId, out string gid)
    {
        depotId = 0;
        gid = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        Match match = ManifestFile.Match(Path.GetFileName(value));
        return match.Success
            && int.TryParse(match.Groups[1].Value, out depotId)
            && ulong.TryParse(match.Groups[2].Value, out _)
            && (gid = match.Groups[2].Value).Length > 0;
    }

    private static void AddManifestGid(Dictionary<int, string> result, int depotId, string gid)
    {
        if (!result.TryGetValue(depotId, out string? current) || CompareGid(gid, current) > 0)
            result[depotId] = gid;
    }

    private static List<AppTarget> ReadTargets(string luaDir)
    {
        var result = new List<AppTarget>();
        foreach (string path in Directory.EnumerateFiles(luaDir, "*.lua"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out int appId)) continue;
            var ids = new HashSet<int>();
            var relatedAppIds = new HashSet<int> { appId };
            var knownGids = new Dictionary<int, string>();
            foreach (string line in File.ReadLines(path))
            {
                if (line.TrimStart().StartsWith("--", StringComparison.Ordinal)) continue;
                foreach (Match m in DepotLine.Matches(line))
                    if (int.TryParse(m.Groups[1].Value, out int id))
                    {
                        relatedAppIds.Add(id);
                        if (id != appId) ids.Add(id);
                    }
                foreach (Match m in ManifestPinLine.Matches(line))
                {
                    if (!int.TryParse(m.Groups[1].Value, out int id) || id == appId) continue;
                    string gid = m.Groups[2].Value;
                    ids.Add(id);
                    if (!knownGids.TryGetValue(id, out string? current) || CompareGid(gid, current) > 0)
                        knownGids[id] = gid;
                }
            }
            if (ids.Count > 0)
                result.Add(new AppTarget(appId, ids.OrderBy(id => id).ToList(), knownGids,
                    relatedAppIds.OrderBy(id => id).ToList()));
        }
        return result;
    }

    private static async Task<Dictionary<int, string>> GetPicsDepotGidsAsync(int appId, CancellationToken ct)
    {
        using var response = await GetWithFallbackAsync($"https://api.steamcmd.net/v1/info/{appId}", ct, TimeSpan.FromSeconds(12));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var result = new Dictionary<int, string>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty(appId.ToString(), out var app) || !app.TryGetProperty("depots", out var depots)) return result;
        foreach (var p in depots.EnumerateObject())
        {
            if (!int.TryParse(p.Name, out int depotId) || !p.Value.TryGetProperty("manifests", out var manifests)) continue;
            if (manifests.TryGetProperty("public", out var pub) && pub.TryGetProperty("gid", out var gid) && !string.IsNullOrWhiteSpace(gid.GetString())) result[depotId] = gid.GetString()!;
        }
        return result;
    }

    private static async Task<Dictionary<int, string>?> GetBranchFilesAsync(int appId, CancellationToken ct)
    {
        using var response = await GetWithFallbackAsync($"https://api.github.com/repos/{Owner}/{Repo}/contents/?ref={appId}", ct, TimeSpan.FromSeconds(12));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var result = new Dictionary<int, string>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            Match m = ManifestFile.Match(item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int depotId)) continue;
            if (!result.TryGetValue(depotId, out string? current) || CompareGid(m.Groups[2].Value, current) > 0) result[depotId] = m.Groups[2].Value;
        }
        return result;
    }

    private static async Task<bool> TryFetchFromTagsAsync(int depotId, string cacheDir, CancellationToken ct)
    {
        try
        {
            using var response = await GetWithFallbackAsync($"https://api.github.com/repos/{Owner}/{Repo}/git/matching-refs/tags/{depotId}_", ct, TimeSpan.FromSeconds(12));
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            string? best = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string tag = item.TryGetProperty("ref", out var r) ? (r.GetString() ?? "").Split('/').Last() : "";
                Match m = ManifestFile.Match(tag);
                if (m.Success && m.Groups[1].Value == depotId.ToString() && (best == null || CompareGid(m.Groups[2].Value, best) > 0)) best = m.Groups[2].Value;
            }
            if (best == null) return false;
            string name = $"{depotId}_{best}.manifest";
            return await TryDownloadManifestAsync($"https://raw.githubusercontent.com/{Owner}/{Repo}/refs/tags/{name}/{name}", Path.Combine(cacheDir, name), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static async Task<bool> TryDownloadManifestAsync(string url, string destination, CancellationToken ct)
    {
        foreach (string candidate in BuildManifestUrls(url))
        {
            string? temp = null;
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // Keep a stalled mirror from blocking the remaining sources.
                // A failed route should fall through quickly to R2/GitHub/mirror.
                attemptCts.CancelAfter(TimeSpan.FromSeconds(20));
                using var response = await Http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                if (!response.IsSuccessStatusCode) continue;
                byte[] raw = await response.Content.ReadAsByteArrayAsync(attemptCts.Token);
                if (raw.Length < 16) continue;
                byte[] bytes = TryPrepareManifestBytes(raw);
                temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes, ct);
                File.Move(temp, destination, true);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                if (temp != null) try { File.Delete(temp); } catch { }
            }
        }
        return false;
    }

    private static Task<bool> TryDownloadR2ManifestAsync(int depotId, string gid, string destination, CancellationToken ct)
    {
        string name = $"{depotId}_{gid}.manifest";
        // Root objects are the canonical format. The /m/ form is retained for
        // manifests written by the first ManifestDonor plugin build.
        return TryDownloadManifestCandidatesAsync(
            new[] { $"{BuiltInR2BaseUrl}/{name}", $"{BuiltInR2BaseUrl}/m/{depotId}/{gid}" },
            destination,
            ct);
    }

    private static async Task<bool> TryDownloadManifestCandidatesAsync(IEnumerable<string> urls, string destination, CancellationToken ct)
    {
        foreach (string url in urls)
            if (await TryDownloadManifestAsync(url, destination, ct)) return true;
        return false;
    }

    private static IEnumerable<string> BuildManifestUrls(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(fileName) && fileName.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase))
            {
                // 先查用户维护的 R2 mani 库。只要对象名与 Steam/PICS 的
                // depot + GID 一致，手动上传后后台任务即可自动命中。
                yield return $"{BuiltInR2BaseUrl}/{fileName}";
            }

            // GitHub 镜像和原地址作为最终兜底，避免 R2 短暂不可用时影响下载。
            yield return GitHubMirrorBaseUrl + url;
            yield return url;
            yield break;
        }

        yield return url;
    }

    private static async Task<HttpResponseMessage> GetWithFallbackAsync(string url, CancellationToken ct, TimeSpan attemptTimeout)
    {
        Exception? lastError = null;
        HttpStatusCode? lastStatus = null;
        foreach (string candidate in BuildApiUrls(url))
        {
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(attemptTimeout);
                var response = await Http.GetAsync(candidate, attemptCts.Token);
                if (response.IsSuccessStatusCode)
                    return response;
                lastStatus = response.StatusCode;
                response.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex; }
        }

        if (lastStatus.HasValue)
            throw new HttpRequestException($"Manifest metadata request failed ({(int)lastStatus.Value})", null, lastStatus.Value);
        throw lastError ?? new HttpRequestException("Manifest metadata request failed");
    }

    private static IEnumerable<string> BuildApiUrls(string url)
    {
        yield return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            yield return GitHubMirrorBaseUrl + url;
    }

    private static byte[] TryPrepareManifestBytes(byte[] raw)
    {
        foreach (int offset in new[] { 10, 2, 0 })
        {
            try
            {
                using var input = new MemoryStream(raw, offset, raw.Length - offset);
                using var stream = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream(); stream.CopyTo(output);
                if (output.Length > 16) return output.ToArray();
            }
            catch { }
        }
        return raw;
    }

    private static int CompareGid(string a, string b)
    {
        a = a.TrimStart('0'); b = b.TrimStart('0');
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
    }

    private static IEnumerable<string> OrderGids(params string?[] values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in values)
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                yield return value;
    }

    private static Dictionary<int, HashSet<string>> BuildLocalManifestIndex(string cacheDir)
    {
        var result = new Dictionary<int, HashSet<string>>();
        try
        {
            foreach (string path in Directory.EnumerateFiles(cacheDir, "*.manifest", SearchOption.TopDirectoryOnly))
            {
                Match match = ManifestFile.Match(Path.GetFileName(path));
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int depotId)) continue;
                string gid = match.Groups[2].Value;
                if (!result.TryGetValue(depotId, out var gids))
                    result[depotId] = gids = new HashSet<string>(StringComparer.Ordinal);
                gids.Add(gid);
            }
        }
        catch
        {
            // 无法读取缓存时继续网络获取；不要让单个文件系统问题中断整个任务。
        }
        return result;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("YutuSteamTools", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private sealed record AppTarget(
        int AppId,
        IReadOnlyList<int> DepotIds,
        IReadOnlyDictionary<int, string> KnownGids,
        IReadOnlyList<int> RelatedAppIds);

    private enum R2IndexStatus
    {
        Available,
        NotFound,
        Unavailable
    }

    private sealed record R2IndexFetchResult(
        Dictionary<int, string> Manifests,
        R2IndexStatus Status);
}

public sealed record ManifestFetchResult(bool Success, int Downloaded, int Skipped, IReadOnlyList<int> MissingDepotIds, IReadOnlyList<string> Errors, string? DepotCacheDirectory)
{
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public static ManifestFetchResult Failed(string error) => new(false, 0, 0, Array.Empty<int>(), new[] { error }, null);
}
