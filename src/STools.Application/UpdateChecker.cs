using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using STools.Contracts;

namespace STools.Application;

public sealed record UpdateReleaseInfo(
    Version Version,
    string Tag,
    string ReleasePageUrl,
    string? InstallerFileName,
    string? InstallerUrl,
    string? ChecksumsUrl)
{
    public bool CanDownloadInApp =>
        !string.IsNullOrEmpty(InstallerFileName) &&
        !string.IsNullOrEmpty(InstallerUrl) &&
        !string.IsNullOrEmpty(ChecksumsUrl);
}

public sealed record UpdateCheckResult(bool HasUpdate, string Message, UpdateReleaseInfo? Release);

public readonly record struct UpdateDownloadProgress(long DownloadedBytes, long? TotalBytes, string StatusText);

public static class UpdateChecker
{
    public const string RepoUrl = "https://github.com/SinEAI/STools-For-Win";
    public const string ReleasesUrl = RepoUrl + "/releases";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/SinEAI/STools-For-Win/releases/latest";
    private const long MaxChecksumsBytes = 64 * 1024;
    private const long MaxInstallerBytes = 64 * 1024 * 1024;
    private const int MaxRedirects = 5;

    private static readonly string[] AllowedHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    private static readonly Version CurrentVersion = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0);
    public static string CurrentVersionText => CurrentVersion.ToString(3);

    private static readonly HttpClient SharedClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static readonly AsyncLocal<HttpClient?> TestClient = new();

    private static volatile UpdateReleaseInfo? _latestAvailable;
    public static UpdateReleaseInfo? LatestAvailable => _latestAvailable;

    private static HttpClient Client => TestClient.Value ?? SharedClient;

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        using var response = await SendAllowlistedGetAsync(LatestReleaseApiUrl, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _latestAvailable = null;
            return new UpdateCheckResult(false, "仓库暂未发布正式版本，可在项目主页查看更新。", null);
        }
        response.EnsureSuccessStatusCode();

        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        string json = await HttpResponseBody.ReadTextAsync(response.Content, 1024 * 1024, readTimeout.Token).ConfigureAwait(false);
        var result = ParseReleaseCheck(json, CurrentVersion);
        _latestAvailable = result.HasUpdate ? result.Release : null;
        return result;
    }

    internal static UpdateCheckResult ParseReleaseCheck(string json, Version currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "").Trim() : "";
        string versionText = tag.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var remoteVersion))
            return new UpdateCheckResult(false, $"当前已是最新版本（{currentVersion.ToString(3)}）。", null);

        Version normalizedCurrent = Normalize3(currentVersion);
        Version normalizedRemote = Normalize3(remoteVersion);
        if (normalizedRemote <= normalizedCurrent)
            return new UpdateCheckResult(false, $"当前已是最新版本（{normalizedCurrent.ToString(3)}）。", null);

        string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? "").Trim() : "";
        if (!IsAllowedDownloadUrl(htmlUrl)) htmlUrl = ReleasesUrl;

        string expectedExe = $"STools-{normalizedRemote.ToString(3)}-Setup-win-x64.exe";
        string expectedSums = $"STools-{normalizedRemote.ToString(3)}-SHA256SUMS.txt";
        string? exeUrl = null;
        string? sumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "").Trim() : "";
                string dl = asset.TryGetProperty("browser_download_url", out var dlEl) ? (dlEl.GetString() ?? "").Trim() : "";
                if (!IsAllowedDownloadUrl(dl)) continue;

                if (name.Equals(expectedExe, StringComparison.OrdinalIgnoreCase))
                    exeUrl = dl;
                else if (name.Equals(expectedSums, StringComparison.OrdinalIgnoreCase))
                    sumsUrl = dl;
            }
        }

        var info = new UpdateReleaseInfo(
            normalizedRemote,
            string.IsNullOrEmpty(tag) ? "v" + normalizedRemote.ToString(3) : tag,
            htmlUrl,
            exeUrl != null ? expectedExe : null,
            exeUrl,
            sumsUrl);

        string msg = info.CanDownloadInApp
            ? $"发现新版本 {info.Tag}，可在「设置 → 常规」点击更新。"
            : $"发现新版本 {info.Tag}，请在项目主页查看。";
        return new UpdateCheckResult(true, msg, info);
    }

    internal static bool IsAllowedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string host in AllowedHosts)
        {
            if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool TryParseChecksumForFile(string checksumsText, string expectedFileName, out string sha256Lower)
    {
        sha256Lower = "";
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(expectedFileName))
            return false;

        foreach (string rawLine in checksumsText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 66) continue;
            int split = line.IndexOfAny([' ', '\t']);
            if (split != 64) continue;
            string hash = line[..64];
            if (!IsHex64(hash)) continue;
            string file = line[split..].Trim().TrimStart('*');
            if (file.Equals(expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                sha256Lower = hash.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    public static async Task<string> DownloadVerifiedInstallerAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default,
        string? updatesDirOverride = null)
    {
        if (!release.CanDownloadInApp || release.InstallerFileName is null || release.InstallerUrl is null || release.ChecksumsUrl is null)
            throw new InvalidOperationException("该版本缺少完整的安装包或校验文件，请前往项目主页下载。");

        string updatesDir = updatesDirOverride ?? Path.Combine(AppPaths.LocalDataDirectory, "Updates");
        Directory.CreateDirectory(updatesDir);
        string finalPath = Path.Combine(updatesDir, release.InstallerFileName);

        progress?.Report(new UpdateDownloadProgress(0, null, $"正在获取 {release.Tag} 校验信息…"));
        using var sumsResp = await SendAllowlistedGetAsync(release.ChecksumsUrl, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        sumsResp.EnsureSuccessStatusCode();
        using var sumsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sumsTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        string sumsText = await HttpResponseBody.ReadTextAsync(sumsResp.Content, (int)MaxChecksumsBytes, sumsTimeout.Token).ConfigureAwait(false);
        if (!TryParseChecksumForFile(sumsText, release.InstallerFileName, out string expectedSha))
            throw new InvalidDataException("发布校验清单中未找到对应安装包的 SHA-256 哈希。");

        if (File.Exists(finalPath) && VerifyFileSha256(finalPath, expectedSha))
        {
            long size = new FileInfo(finalPath).Length;
            progress?.Report(new UpdateDownloadProgress(size, size, $"已校验 {release.Tag} 安装包，正在启动安装…"));
            return finalPath;
        }

        string partPath = Path.Combine(updatesDir, $"{release.InstallerFileName}.{Guid.NewGuid():N}.part");
        try
        {
            using var dlResp = await SendAllowlistedGetAsync(release.InstallerUrl, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            dlResp.EnsureSuccessStatusCode();

            long? contentLen = dlResp.Content.Headers.ContentLength;
            if (contentLen is > MaxInstallerBytes)
                throw new InvalidDataException("安装包体积超出安全限制，已中止下载。");

            using var stream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var file = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                long lastReportTick = 0;

                while (true)
                {
                    using var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    chunkTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int read = await stream.ReadAsync(buffer, chunkTimeout.Token).ConfigureAwait(false);
                    if (read == 0) break;

                    totalRead += read;
                    if (totalRead > MaxInstallerBytes)
                        throw new InvalidDataException("安装包体积超出安全限制，已中止下载。");

                    hasher.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= 150 || (contentLen.HasValue && totalRead >= contentLen.Value))
                    {
                        lastReportTick = now;
                        progress?.Report(new UpdateDownloadProgress(totalRead, contentLen, FormatProgress(release.Tag, totalRead, contentLen)));
                    }
                }
                await file.FlushAsync(ct).ConfigureAwait(false);
            }

            progress?.Report(new UpdateDownloadProgress(contentLen ?? 0, contentLen, $"正在校验 {release.Tag} 完整性…"));
            string actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!actualSha.Equals(expectedSha, StringComparison.Ordinal))
                throw new InvalidDataException("安装包 SHA-256 校验失败，已自动删除损坏文件。");

            File.Move(partPath, finalPath, overwrite: true);
            partPath = "";
            return finalPath;
        }
        finally
        {
            if (!string.IsNullOrEmpty(partPath))
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            }
        }
    }

    /// <summary>Launches the verified installer with normal UAC prompt. Returns false if the user cancelled UAC.</summary>
    public static bool LaunchInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            throw new FileNotFoundException("未找到已下载的安装包。", installerPath);

        try
        {
            using var proc = Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            return proc != null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
        {
            return false;
        }
    }

    public static void CleanupOldInstallers(string? updatesDir = null, Version? currentVersionOverride = null)
    {
        try
        {
            string dir = updatesDir ?? Path.Combine(AppPaths.LocalDataDirectory, "Updates");
            if (!Directory.Exists(dir)) return;

            Version current = Normalize3(currentVersionOverride ?? CurrentVersion);
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                    continue;
                }
                if (name.StartsWith("STools-", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith("-Setup-win-x64.exe", StringComparison.OrdinalIgnoreCase))
                {
                    string verPart = name["STools-".Length..^"-Setup-win-x64.exe".Length];
                    if (Version.TryParse(verPart, out var cachedVer) && Normalize3(cachedVer) <= current)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    private static async Task<HttpResponseMessage> SendAllowlistedGetAsync(string initialUrl, TimeSpan timeout, CancellationToken ct)
    {
        string currentUrl = initialUrl;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedDownloadUrl(currentUrl))
                throw new InvalidOperationException("更新下载地址不在官方允许列表中，已拒绝访问。");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            req.Headers.UserAgent.ParseAdd("STools/" + CurrentVersionText);
            if (currentUrl.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
                req.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var hopTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hopTimeout.CancelAfter(timeout);
            var response = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hopTimeout.Token).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(new Uri(currentUrl), location);
                response.Dispose();
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }
            return response;
        }
        throw new HttpRequestException("更新请求重定向次数过多。");
    }

    private static bool IsRedirect(HttpStatusCode code) => code is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static bool VerifyFileSha256(string path, string expectedShaLower)
    {
        try
        {
            using var stream = File.OpenRead(path);
            string actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return actual.Equals(expectedShaLower, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool IsHex64(string text)
    {
        if (text.Length != 64) return false;
        foreach (char ch in text)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }

    private static Version Normalize3(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private static string FormatProgress(string tag, long done, long? total)
    {
        double doneMb = done / (1024.0 * 1024.0);
        if (total is > 0)
        {
            double totalMb = total.Value / (1024.0 * 1024.0);
            int pct = (int)Math.Clamp(Math.Round(done * 100.0 / total.Value), 0, 100);
            return string.Create(CultureInfo.InvariantCulture, $"正在下载 {tag}… {pct}%（{doneMb:0.0} / {totalMb:0.0} MB）");
        }
        return string.Create(CultureInfo.InvariantCulture, $"正在下载 {tag}… {doneMb:0.0} MB");
    }
}
