using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TubaWinUi3.Models;

namespace TubaWinUi3.Services;

public static class UpdateService
{
    private const string Owner = "luolangaga";
    private const string Repo = "tubatool";
    private const string HubBase = "https://hub.tubawinui3.cn";
    private const string HubReleaseApi = $"{HubBase}/api/repos/{Owner}/{Repo}/releases/latest";
    private const string ReleaseApi = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";

    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private static string? _cachedEtag;
    private static string? _cachedJson;
    private static DateTime _lastCheckTime = DateTime.MinValue;

    private static readonly string[] ProxyList =
    [
        "https://ghfast.top",
        "https://gh-proxy.com",
        "https://ghproxy.net",
        "https://ghps.cc",
        "https://gh.idayer.com",
        "https://ghproxy.click",
        "https://mirror.ghproxy.com"
    ];

    public static string CurrentArchitecture { get; } = RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        _ => "x64"
    };

    static UpdateService()
    {
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "TubaWinUi3-UpdateChecker");
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is not null ? new Version(v.Major, v.Minor, v.Build) : new Version(1, 0, 0);
        }
    }

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        if (_cachedJson is not null && DateTime.Now - _lastCheckTime < TimeSpan.FromMinutes(10))
            return await ParseUpdateJsonAsync(_cachedJson, ct);

        var json = await FetchReleaseJsonAsync(ct);
        if (json is null) return null;

        _cachedJson = json;
        _lastCheckTime = DateTime.Now;

        return await ParseUpdateJsonAsync(json, ct);
    }

    private static async Task<string?> FetchReleaseJsonAsync(CancellationToken ct)
    {
        try
        {
            using var hubClient = CreateHttpClient(TimeSpan.FromSeconds(15));
            var hubResponse = await hubClient.GetAsync(HubReleaseApi, ct);
            if (hubResponse.IsSuccessStatusCode)
                return await hubResponse.Content.ReadAsStringAsync(ct);
        }
        catch { }

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
            if (_cachedEtag is not null)
                request.Headers.Add("If-None-Match", _cachedEtag);

            var response = await _httpClient.SendAsync(request, ct);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
                return _cachedJson;

            if (response.IsSuccessStatusCode)
            {
                _cachedEtag = response.Headers.ETag?.Tag;
                return await response.Content.ReadAsStringAsync(ct);
            }
        }
        catch { }

        foreach (var proxy in ProxyList)
        {
            try
            {
                using var client = CreateHttpClient(TimeSpan.FromSeconds(15));
                var response = await client.GetAsync(BuildProxyUrl(proxy, ReleaseApi), ct);

                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadAsStringAsync(ct);
            }
            catch { }
        }

        return null;
    }

    private static async Task<UpdateInfo?> ParseUpdateJsonAsync(string json, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.GetProperty("tag_name").GetString() ?? "";
            var versionStr = tagName.TrimStart('v', 'V');

            if (!Version.TryParse(versionStr, out var remoteVersion))
                return null;

            if (remoteVersion <= CurrentVersion)
                return null;

            var assets = ReadReleaseAssets(root);
            var manifest = await TryFetchManifestAsync(assets, versionStr, ct);
            var plan = manifest is not null ? await CreateUpdatePlanAsync(manifest, assets, ct) : null;

            return new UpdateInfo
            {
                Version = versionStr,
                HtmlUrl = root.GetProperty("html_url").GetString() ?? "",
                Body = root.TryGetProperty("body", out var body) ? body.GetString() : null,
                PublishedAt = root.GetProperty("published_at").GetDateTimeOffset(),
                Assets = assets,
                IsPrerelease = root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean(),
                Manifest = manifest,
                Plan = plan
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<UpdateAsset> ReadReleaseAssets(JsonElement root)
    {
        var assets = new List<UpdateAsset>();
        if (!root.TryGetProperty("assets", out var assetsEl))
            return assets;

        foreach (var asset in assetsEl.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            var originalUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
            var url = RewriteGithubUrlToHub(originalUrl);
            var size = asset.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0;
            var contentType = asset.TryGetProperty("content_type", out var ctEl) ? ctEl.GetString() : null;

            if (IsSupportedAssetName(name))
            {
                assets.Add(new UpdateAsset
                {
                    Name = name,
                    BrowserDownloadUrl = url,
                    OriginalDownloadUrl = originalUrl,
                    Size = size,
                    ContentType = contentType
                });
            }
        }

        return assets;
    }

    private static bool IsSupportedAssetName(string name)
    {
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("_File_", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<UpdateManifest?> TryFetchManifestAsync(
        IReadOnlyList<UpdateAsset> assets,
        string version,
        CancellationToken ct)
    {
        var manifestAsset = assets.FirstOrDefault(a =>
            a.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            a.Name.Contains("UpdateManifest", StringComparison.OrdinalIgnoreCase) &&
            a.Name.Contains(CurrentArchitecture, StringComparison.OrdinalIgnoreCase));

        manifestAsset ??= assets.FirstOrDefault(a =>
            a.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            a.Name.Contains("UpdateManifest", StringComparison.OrdinalIgnoreCase));

        if (manifestAsset is null)
            return null;

        foreach (var url in BuildDownloadUrls(manifestAsset, null))
        {
            try
            {
                using var client = CreateHttpClient(TimeSpan.FromSeconds(20));
                var manifest = await client.GetFromJsonAsync<UpdateManifest>(url, JsonOptions, ct);
                if (manifest is not null &&
                    manifest.Version.Equals(version, StringComparison.OrdinalIgnoreCase) &&
                    manifest.Architecture.Equals(CurrentArchitecture, StringComparison.OrdinalIgnoreCase))
                {
                    return manifest;
                }
            }
            catch { }
        }

        return null;
    }

    private static async Task<UpdatePlan> CreateUpdatePlanAsync(
        UpdateManifest manifest,
        IReadOnlyList<UpdateAsset> assets,
        CancellationToken ct)
    {
        var appRoot = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var changes = new List<UpdateFileChange>();

        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryResolveTargetPath(appRoot, file.Path, out var targetPath))
                continue;

            var kind = await GetFileChangeKindAsync(targetPath, file.Sha256, ct);
            var downloadAsset = FindManifestFileAsset(assets, file);
            var downloadUrl = file.Url ?? downloadAsset?.BrowserDownloadUrl;
            var originalUrl = file.OriginalUrl ?? downloadAsset?.OriginalDownloadUrl ?? downloadUrl;

            changes.Add(new UpdateFileChange
            {
                Kind = kind,
                Path = NormalizeManifestPath(file.Path),
                TargetPath = targetPath,
                Sha256 = file.Sha256,
                Size = file.Size,
                AssetName = file.AssetName ?? downloadAsset?.Name,
                DownloadUrl = downloadUrl,
                OriginalDownloadUrl = originalUrl
            });
        }

        var deletes = new List<UpdateDeleteChange>();
        foreach (var path in manifest.Delete)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryResolveTargetPath(appRoot, path, out var targetPath))
                continue;

            deletes.Add(new UpdateDeleteChange
            {
                Path = NormalizeManifestPath(path),
                TargetPath = targetPath,
                ExistsLocally = File.Exists(targetPath) || Directory.Exists(targetPath)
            });
        }

        return new UpdatePlan
        {
            Version = manifest.Version,
            Architecture = manifest.Architecture,
            AppRoot = appRoot,
            Mode = UpdateMode.Incremental,
            Deletes = deletes.Where(d => d.ExistsLocally).ToList(),
            Changes = changes
                .OrderByDescending(c => c.RequiresDownload)
                .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    private static async Task<UpdateFileChangeKind> GetFileChangeKindAsync(
        string targetPath,
        string expectedSha256,
        CancellationToken ct)
    {
        if (!File.Exists(targetPath))
            return UpdateFileChangeKind.Added;

        var actualSha256 = await ComputeSha256Async(targetPath, ct);
        if (actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            return UpdateFileChangeKind.Unchanged;

        return UpdateFileChangeKind.Modified;
    }

    private static UpdateAsset? FindManifestFileAsset(IReadOnlyList<UpdateAsset> assets, UpdateManifestFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.AssetName))
        {
            var byName = assets.FirstOrDefault(a => a.Name.Equals(file.AssetName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }

        return assets.FirstOrDefault(a =>
            a.Name.Contains(file.Sha256, StringComparison.OrdinalIgnoreCase) ||
            a.Name.EndsWith($"_{file.Sha256[..Math.Min(16, file.Sha256.Length)]}.bin", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TryResolveTargetPath(string appRoot, string relativePath, out string targetPath)
    {
        targetPath = "";
        var normalized = NormalizeManifestPath(relativePath);
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(normalized))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(appRoot, normalized));
        var root = Path.GetFullPath(appRoot) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            !candidate.Equals(Path.GetFullPath(appRoot), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        targetPath = candidate;
        return true;
    }

    private static string NormalizeManifestPath(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    private static readonly string _skipVersionFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TubaWinUi3", "skipped_version.txt");

    public static string? GetSkippedVersion()
    {
        try
        {
            var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
            return settings.Values["SkippedUpdateVersion"] as string;
        }
        catch { }

        try
        {
            if (File.Exists(_skipVersionFilePath))
                return File.ReadAllText(_skipVersionFilePath).Trim();
        }
        catch { }

        return null;
    }

    public static void SetSkippedVersion(string version)
    {
        try
        {
            var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
            settings.Values["SkippedUpdateVersion"] = version;
            return;
        }
        catch { }

        try
        {
            var dir = Path.GetDirectoryName(_skipVersionFilePath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(_skipVersionFilePath, version);
        }
        catch { }
    }

    public static async Task<List<ProxySpeedResult>> TestProxySpeedsAsync(
        string originalUrl, IProgress<ProxySpeedResult>? progress = null, CancellationToken ct = default)
    {
        var results = new List<ProxySpeedResult>();

        try
        {
            using var hubClient = CreateHttpClient(TimeSpan.FromSeconds(8));
            var sw = Stopwatch.StartNew();
            using var hubResponse = await hubClient.GetAsync($"{HubBase}/favicon.ico", ct);
            sw.Stop();

            var result = new ProxySpeedResult
            {
                Name = "Hub 闀滃儚",
                BaseUrl = HubBase,
                LatencyMs = sw.Elapsed.TotalMilliseconds,
                SpeedMbps = 0,
                IsAvailable = hubResponse.IsSuccessStatusCode,
                Error = hubResponse.IsSuccessStatusCode ? null : $"HTTP {(int)hubResponse.StatusCode}"
            };
            results.Add(result);
            progress?.Report(result);
        }
        catch (Exception ex)
        {
            var result = new ProxySpeedResult
            {
                Name = "Hub 闀滃儚",
                BaseUrl = HubBase,
                LatencyMs = double.MaxValue,
                SpeedMbps = 0,
                IsAvailable = false,
                Error = ex.Message
            };
            results.Add(result);
            progress?.Report(result);
        }

        var probeUrl = "https://github.com/favicon.ico";
        var tasks = ProxyList.Select(proxy => TestSingleProxy(proxy, probeUrl, ct)).ToList();

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks);
            tasks.Remove(finished);

            try
            {
                var result = await finished;
                results.Add(result);
                progress?.Report(result);
            }
            catch { }
        }

        return results
            .Where(r => r.IsAvailable)
            .OrderBy(r => r.LatencyMs)
            .ToList();
    }

    private static async Task<ProxySpeedResult> TestSingleProxy(
        string proxyBase, string probeUrl, CancellationToken ct)
    {
        var proxyUrl = BuildProxyUrl(proxyBase, probeUrl);
        var name = new Uri(proxyBase).Host;

        try
        {
            using var client = CreateHttpClient(TimeSpan.FromSeconds(8));
            var sw = Stopwatch.StartNew();
            using var response = await client.GetAsync(proxyUrl, ct);
            sw.Stop();

            return new ProxySpeedResult
            {
                Name = name,
                BaseUrl = proxyBase,
                LatencyMs = response.IsSuccessStatusCode ? sw.Elapsed.TotalMilliseconds : double.MaxValue,
                SpeedMbps = 0,
                IsAvailable = response.IsSuccessStatusCode,
                Error = response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}"
            };
        }
        catch (Exception ex)
        {
            return new ProxySpeedResult
            {
                Name = name,
                BaseUrl = proxyBase,
                LatencyMs = double.MaxValue,
                SpeedMbps = 0,
                IsAvailable = false,
                Error = ex.Message
            };
        }
    }

    public static async Task<UpdateDownloadResult> DownloadIncrementalUpdateAsync(
        UpdatePlan plan,
        string? proxyBaseUrl,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct = default)
    {
        var changes = plan.Changes.Where(c => c.RequiresDownload).ToList();
        if (changes.Count == 0 && plan.Deletes.Count == 0)
            throw new InvalidOperationException("本地文件已经和更新清单一致，无需下载。");

        var tempRoot = Path.Combine(Path.GetTempPath(), "TubaWinUi3_Update", plan.Version, plan.Architecture);
        var payloadRoot = Path.Combine(tempRoot, "payload");
        if (Directory.Exists(tempRoot))
            Directory.Delete(tempRoot, true);
        Directory.CreateDirectory(payloadRoot);

        var totalBytes = Math.Max(plan.DownloadBytes, 1);
        long completedBytes = 0;
        var sw = Stopwatch.StartNew();
        var progressState = new DownloadProgressState(sw.Elapsed, 0);

        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(change.DownloadUrl))
                throw new InvalidOperationException($"更新清单缺少文件下载地址: {change.Path}");

            var relativePath = change.Path.Replace('/', Path.DirectorySeparatorChar);
            var outputPath = Path.Combine(payloadRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            await DownloadFileToPathAsync(
                change.DownloadUrl,
                change.OriginalDownloadUrl,
                proxyBaseUrl,
                outputPath,
                change.Size,
                progress,
                ct,
                change.Path,
                () => completedBytes,
                totalBytes,
                sw,
                progressState);

            var actualHash = await ComputeSha256Async(outputPath, ct);
            if (!actualHash.Equals(change.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"文件校验失败: {change.Path}");

            completedBytes += change.Size;
        }

        var scriptPath = WriteApplyScript(tempRoot, payloadRoot, plan);
        progress?.Report(new DownloadProgress
        {
            BytesReceived = totalBytes,
            TotalBytes = totalBytes,
            Percentage = 100,
            SpeedMbps = 0,
            Elapsed = sw.Elapsed,
            EstimatedRemaining = TimeSpan.Zero,
            CurrentFile = "准备替换"
        });

        return new UpdateDownloadResult
        {
            Mode = UpdateMode.Incremental,
            Path = scriptPath,
            Version = plan.Version,
            ChangedFiles = changes.Count + plan.Deletes.Count,
            DownloadedBytes = plan.DownloadBytes
        };
    }
    public static async Task<UpdateDownloadResult> DownloadUpdateAsync(
        UpdateAsset asset,
        string? proxyBaseUrl,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "TubaWinUi3_Update");
        Directory.CreateDirectory(tempDir);

        var filePath = Path.Combine(tempDir, asset.Name);
        if (File.Exists(filePath))
            File.Delete(filePath);

        var sw = Stopwatch.StartNew();
        var progressState = new DownloadProgressState(sw.Elapsed, 0);

        await DownloadFileToPathAsync(
            asset.BrowserDownloadUrl,
            asset.OriginalDownloadUrl,
            proxyBaseUrl,
            filePath,
            asset.Size,
            progress,
            ct,
            asset.Name,
            () => 0,
            asset.Size,
            sw,
            progressState);

        return new UpdateDownloadResult
        {
            Mode = UpdateMode.FullPackage,
            Path = filePath,
            Version = "",
            ChangedFiles = 0,
            DownloadedBytes = new FileInfo(filePath).Length
        };
    }

    private static async Task DownloadFileToPathAsync(
        string downloadUrl,
        string? originalUrl,
        string? proxyBaseUrl,
        string filePath,
        long expectedBytes,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct,
        string currentFile,
        Func<long> completedBytesProvider,
        long totalBytes,
        Stopwatch sw,
        DownloadProgressState progressState)
    {
        Exception? lastError = null;
        foreach (var url in BuildDownloadUrls(downloadUrl, originalUrl, proxyBaseUrl))
        {
            try
            {
                using var client = CreateHttpClient(TimeSpan.FromMinutes(30));
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                var contentBytes = response.Content.Headers.ContentLength ?? expectedBytes;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                await using var fs = File.Create(filePath);

                var buffer = new byte[81920];
                long fileBytesRead = 0;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    var read = await stream.ReadAsync(buffer, ct);
                    if (read == 0) break;

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    fileBytesRead += read;

                    ReportProgressIfNeeded(
                        progress,
                        completedBytesProvider() + fileBytesRead,
                        Math.Max(totalBytes, contentBytes),
                        sw,
                        progressState,
                        currentFile);
                }

                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                TryDelete(filePath);
            }
        }

        throw lastError ?? new InvalidOperationException("下载失败。");
    }

    private static void ReportProgressIfNeeded(
        IProgress<DownloadProgress>? progress,
        long bytesRead,
        long totalBytes,
        Stopwatch sw,
        DownloadProgressState progressState,
        string currentFile)
    {
        var now = sw.Elapsed;
        if (now - progressState.LastReport <= TimeSpan.FromMilliseconds(300) && bytesRead < totalBytes)
            return;

        var chunkBytes = bytesRead - progressState.LastBytes;
        var chunkTime = (now - progressState.LastReport).TotalSeconds;
        var speedMbps = chunkBytes / Math.Max(chunkTime, 0.001) * 8 / 1_000_000;
        var percentage = totalBytes > 0 ? (double)bytesRead / totalBytes * 100 : 0;
        var remaining = totalBytes > 0 && speedMbps > 0
            ? TimeSpan.FromSeconds((totalBytes - bytesRead) / Math.Max(speedMbps * 1_000_000 / 8, 1))
            : (TimeSpan?)null;

        progress?.Report(new DownloadProgress
        {
            BytesReceived = Math.Min(bytesRead, totalBytes),
            TotalBytes = totalBytes,
            Percentage = Math.Min(percentage, 100),
            SpeedMbps = speedMbps,
            Elapsed = now,
            EstimatedRemaining = remaining,
            CurrentFile = currentFile
        });

        progressState.LastReport = now;
        progressState.LastBytes = bytesRead;
    }

    private sealed class DownloadProgressState(TimeSpan lastReport, long lastBytes)
    {
        public TimeSpan LastReport { get; set; } = lastReport;
        public long LastBytes { get; set; } = lastBytes;
    }

    private static string WriteApplyScript(string tempRoot, string payloadRoot, UpdatePlan plan)
    {
        var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(plan.AppRoot, "TubaWinUi3.exe");
        var scriptPath = Path.Combine(tempRoot, "apply-update.ps1");
        var filesJsonPath = Path.Combine(tempRoot, "files.json");
        var deletesJsonPath = Path.Combine(tempRoot, "deletes.json");

        var files = plan.Changes
            .Where(c => c.RequiresDownload)
            .Select(c => new ApplyFile(c.Path, c.TargetPath))
            .ToList();
        var deletes = plan.Deletes.Select(d => new ApplyFile(d.Path, d.TargetPath)).ToList();

        File.WriteAllText(filesJsonPath, JsonSerializer.Serialize(files, JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(deletesJsonPath, JsonSerializer.Serialize(deletes, JsonOptions), new UTF8Encoding(false));

        var script = $$"""
$ErrorActionPreference = 'Stop'
$pidToWait = {{Environment.ProcessId}}
$payloadRoot = {{ToPowerShellString(payloadRoot)}}
$filesJson = {{ToPowerShellString(filesJsonPath)}}
$deletesJson = {{ToPowerShellString(deletesJsonPath)}}
$appExe = {{ToPowerShellString(exePath)}}

try {
    Wait-Process -Id $pidToWait -Timeout 60 -ErrorAction SilentlyContinue
} catch {
}

$deletes = Get-Content -LiteralPath $deletesJson -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($file in $deletes) {
    $target = $file.TargetPath
    if (Test-Path -LiteralPath $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}

$files = Get-Content -LiteralPath $filesJson -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($file in $files) {
    $source = Join-Path $payloadRoot ($file.Path -replace '/', [System.IO.Path]::DirectorySeparatorChar)
    $target = $file.TargetPath
    $targetDir = Split-Path -LiteralPath $target -Parent
    if (-not (Test-Path -LiteralPath $targetDir)) {
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }
    Copy-Item -LiteralPath $source -Destination $target -Force
}

Start-Process -FilePath $appExe -WorkingDirectory (Split-Path -LiteralPath $appExe -Parent)
""";

        File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
        return scriptPath;
    }

    private sealed record ApplyFile(string Path, string TargetPath);

    private static string ToPowerShellString(string value)
    {
        return "'" + value.Replace("'", "''") + "'";
    }

    private static IEnumerable<string> BuildDownloadUrls(UpdateAsset asset, string? proxyBaseUrl)
    {
        return BuildDownloadUrls(asset.BrowserDownloadUrl, asset.OriginalDownloadUrl, proxyBaseUrl);
    }

    private static IEnumerable<string> BuildDownloadUrls(string browserUrl, string? originalUrl, string? proxyBaseUrl)
    {
        var urls = new List<string> { browserUrl };
        originalUrl ??= browserUrl;

        var isHubSelected = proxyBaseUrl is not null &&
                            proxyBaseUrl.Equals(HubBase, StringComparison.OrdinalIgnoreCase);

        if (isHubSelected)
        {
            if (!originalUrl.Equals(browserUrl, StringComparison.OrdinalIgnoreCase))
                urls.Add(originalUrl);
        }
        else
        {
            if (!originalUrl.Equals(browserUrl, StringComparison.OrdinalIgnoreCase))
            {
                if (proxyBaseUrl is not null)
                    urls.Add(BuildProxyUrl(proxyBaseUrl, originalUrl));
                urls.Add(originalUrl);
            }
            else if (proxyBaseUrl is not null && IsGithubUrl(browserUrl))
            {
                urls.Add(BuildProxyUrl(proxyBaseUrl, browserUrl));
            }
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.Add("User-Agent", "TubaWinUi3-UpdateChecker");
        return client;
    }

    public static string BuildProxyUrl(string proxyBase, string originalUrl)
    {
        proxyBase = proxyBase.TrimEnd('/');
        return $"{proxyBase}/{originalUrl}";
    }

    private static string RewriteGithubUrlToHub(string originalUrl)
    {
        return originalUrl.Replace("https://github.com", HubBase, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGithubUrl(string url)
    {
        return url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{(double)bytes / (1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{(double)bytes / (1L << 20):F1} MB";
        if (bytes >= 1L << 10) return $"{(double)bytes / (1L << 10):F1} KB";
        return $"{bytes} B";
    }

    public static string FormatSpeed(double mbps)
    {
        if (mbps >= 1000) return $"{mbps / 1000:F2} Gbps";
        if (mbps >= 1) return $"{mbps:F2} Mbps";
        return $"{mbps * 1000:F0} Kbps";
    }

    public static string FormatTime(TimeSpan? time)
    {
        if (time is null || time.Value.TotalSeconds <= 0) return "--";
        var t = time.Value;
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds}s";
        return $"{t.Seconds}s";
    }

    public static UpdateAsset? FindBestAsset(List<UpdateAsset> assets)
    {
        var arch = CurrentArchitecture;

        var match = assets.FirstOrDefault(a =>
            a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

        if (match is not null) return match;

        match = assets.FirstOrDefault(a =>
            a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
            (a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
             a.Name.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
             a.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)));

        if (match is not null) return match;

        return assets.FirstOrDefault(a =>
            a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
            !a.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            !a.Name.Contains("_File_", StringComparison.OrdinalIgnoreCase));
    }
}

