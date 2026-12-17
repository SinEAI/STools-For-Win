#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace STools.Features.Translation;

public readonly record struct OcrDownloadProgress(double Fraction, string StatusText);

public sealed class OcrManifestFile
{
    [JsonPropertyName("filename")]
    public string Filename { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("size")]
    public long? Size { get; set; }
}

public sealed class OcrAssetManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("engine_id")]
    public string EngineId { get; set; } = "";

    [JsonPropertyName("variant")]
    public string Variant { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("files")]
    public Dictionary<string, OcrManifestFile> Files { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(OcrAssetManifest))]
[JsonSerializable(typeof(OcrManifestFile))]
internal partial class OcrManifestJsonContext : JsonSerializerContext;

/// <summary>
/// Manages discovery, incremental online installation, SHA-256 verification, local ZIP import,
/// and disk space reclamation for the SinE shared offline PP-OCRv5 Mobile package
/// (%LOCALAPPDATA%\SinE\Shared\Ocr\PP-OCRv5 + HKCU\Software\SinE\Shared\Ocr\PP-OCRv5),
/// cooperating seamlessly with SWork and other SinE applications.
/// </summary>
public static class PaddleOcrPackageManager
{
    public const string EngineId = "PP-OCRv5";
    public const string Variant = "mobile";
    public const string OcrVersion = "PP-OCRv5-mobile-rapidocr-3.10.0";
    public const string ArchiveFileName = "STools-OCR-PPv5-win-x64.zip";
    public const string ManifestFileName = "manifest.json";
    public const string OrtDllFileName = "onnxruntime.dll";
    public const string SharedOcrRegistrySubKey = @"Software\SinE\Shared\Ocr\PP-OCRv5";
    public const string SWorkAppRegistrySubKey = @"Software\SinE\Apps\SWork";

    public const string DetFileName = "ch_PP-OCRv5_det_mobile.onnx";
    public const string ClsFileName = "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx";
    public const string RecFileName = "ch_PP-OCRv5_rec_mobile.onnx";
    public const string DictFileName = "ppocrv5_dict.txt";

    internal readonly record struct AssetSpec(string Role, string FileName, string Sha256, long Size, string Url);

    internal static readonly AssetSpec[] ModelAssets =
    [
        new("det", DetFileName, "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae", 4819576,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx"),
        new("cls", ClsFileName, "54379ae5174d026780215fc748a7f31910dee36818e63d49e17dc598ecc82df7", 1018508,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
        new("rec", RecFileName, "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5", 16631306,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx"),
        new("dict", DictFileName, "d1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b", 74012,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt")
    ];

    public const string ExpectedOrtSha256 = "579b636403983254346a5c1d80bd28f1519cd1e284cd204f8d4ff41f8d711559";
    public const long ExpectedOrtSize = 12418080;

    public const string ExpectedPyPiOrtSha256 = "29e99ada5ae08709529c63611203bb62ebc6c3ade2286de5633f14651ebf8578";
    public const long ExpectedPyPiOrtSize = 14855216;

    internal static readonly (long Size, string Sha256)[] AcceptedOrtPayloads =
    [
        (ExpectedOrtSize, ExpectedOrtSha256),
        (ExpectedPyPiOrtSize, ExpectedPyPiOrtSha256)
    ];

    internal static readonly string[] OrtArchiveUrls =
    [
        "https://pypi.tuna.tsinghua.edu.cn/packages/6d/6b/8267490476e8d4dd1883632c7e46a4634384c7ff1c35ae44edc8ab0bb7a9/onnxruntime-1.22.0-cp310-cp310-win_amd64.whl",
        "https://mirrors.aliyun.com/pypi/packages/6d/6b/8267490476e8d4dd1883632c7e46a4634384c7ff1c35ae44edc8ab0bb7a9/onnxruntime-1.22.0-cp310-cp310-win_amd64.whl",
        "https://files.pythonhosted.org/packages/6d/6b/8267490476e8d4dd1883632c7e46a4634384c7ff1c35ae44edc8ab0bb7a9/onnxruntime-1.22.0-cp310-cp310-win_amd64.whl",
        "https://github.com/microsoft/onnxruntime/releases/download/v1.22.0/onnxruntime-win-x64-1.22.0.zip"
    ];

    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static volatile bool _isDownloading;
    private static volatile string _currentStatusText = "";

    public static bool IsDownloading => _isDownloading;
    public static string CurrentStatusText => _currentStatusText;
    public static event Action<OcrDownloadProgress>? ProgressChanged;
    public static event Action? StateChanged;

    public static string DefaultSharedDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SinE", "Shared", "Ocr", "PP-OCRv5");

    public static string ResolveModelDirectory()
    {
        if (!string.IsNullOrWhiteSpace(PaddleOcr.TestDirectoryOverride))
            return PaddleOcr.TestDirectoryOverride;

        string? envDir = Environment.GetEnvironmentVariable("STOOLS_OCR_PPOCRV5_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            return Path.GetFullPath(envDir.Trim());

        string? regDir = ReadHkcuString(SharedOcrRegistrySubKey, "Path")
            ?? ReadHkcuString(SharedOcrRegistrySubKey, "ModelDir")
            ?? ReadHkcuString(SharedOcrRegistrySubKey, "Root");
        if (!string.IsNullOrWhiteSpace(regDir) && Directory.Exists(regDir))
            return regDir;

        return DefaultSharedDirectory;
    }

    public static string? ResolveOrtDllPath(string? modelDir = null)
    {
        if (!string.IsNullOrWhiteSpace(PaddleOcr.TestOrtDllOverride))
            return File.Exists(PaddleOcr.TestOrtDllOverride) ? PaddleOcr.TestOrtDllOverride : null;

        bool isTest = !string.IsNullOrWhiteSpace(PaddleOcr.TestDirectoryOverride);
        if (!isTest)
        {
            string? envDll = Environment.GetEnvironmentVariable("STOOLS_ORT_DLL");
            if (!string.IsNullOrWhiteSpace(envDll))
                return File.Exists(envDll.Trim()) ? Path.GetFullPath(envDll.Trim()) : null;
        }

        string effectiveModelDir = modelDir ?? ResolveModelDirectory();
        string sharedCandidate = Path.Combine(effectiveModelDir, OrtDllFileName);
        if (File.Exists(sharedCandidate))
            return sharedCandidate;

        if (!isTest)
        {
            string appDirCandidate = Path.Combine(AppContext.BaseDirectory, OrtDllFileName);
            if (File.Exists(appDirCandidate))
                return appDirCandidate;

            string? sworkExe = ReadHkcuString(SWorkAppRegistrySubKey, "Exe");
            if (!string.IsNullOrWhiteSpace(sworkExe))
            {
                string? sworkDir = Path.GetDirectoryName(sworkExe);
                if (!string.IsNullOrWhiteSpace(sworkDir))
                {
                    string sworkCandidate = Path.Combine(sworkDir, OrtDllFileName);
                    if (File.Exists(sworkCandidate))
                        return sworkCandidate;
                }
            }
        }

        return null;
    }

    public static bool IsSWorkInstalled()
    {
        string? exe = ReadHkcuString(SWorkAppRegistrySubKey, "Exe");
        return !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);
    }

    public static bool HasModels => PaddleOcr.IsCompleteDirectory(PaddleOcr.ActiveDirectory);

    public static bool HasRuntime => ResolveOrtDllPath(PaddleOcr.ActiveDirectory) != null;

    public static bool IsInstalled => PaddleOcr.Available;

    private static readonly string[] PackageFiles =
        [.. ModelAssets.Select(asset => asset.FileName), ManifestFileName, OrtDllFileName, "ONNXRUNTIME-LICENSE.txt"];

    public static long GetInstalledBytes()
    {
        string dir = PaddleOcr.ActiveDirectory;
        if (!Directory.Exists(dir)) return 0;
        try
        {
            return PackageFiles.Select(name => new FileInfo(Path.Combine(dir, name))).Where(f => f.Exists).Sum(f => f.Length);
        }
        catch { return 0; }
    }

    public static bool VerifyModelDirectory(string? dir, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            error = "未找到 PP-OCRv5 模型目录。";
            return false;
        }

        string manifestPath = Path.Combine(dir, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            error = "缺少 manifest.json 清单文件。";
            return false;
        }

        OcrAssetManifest? manifest;
        try
        {
            string raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            manifest = JsonSerializer.Deserialize(raw, OcrManifestJsonContext.Default.OcrAssetManifest);
        }
        catch (Exception ex)
        {
            error = $"manifest.json 解析失败：{ex.Message}";
            return false;
        }

        if (manifest == null || manifest.SchemaVersion != 1 || !string.Equals(manifest.EngineId, EngineId, StringComparison.Ordinal))
        {
            error = "manifest.json 版本或引擎标识不受支持。";
            return false;
        }
        if (manifest.Files == null)
        {
            error = "manifest.json 缺少 files 字段。";
            return false;
        }

        foreach (var spec in ModelAssets)
        {
            if (!manifest.Files.TryGetValue(spec.Role, out var entry) || entry == null)
            {
                error = $"manifest.json 缺少必需角色：{spec.Role}。";
                return false;
            }
            if (!IsSafeSingleFilename(entry.Filename) || !string.Equals(entry.Filename, spec.FileName, StringComparison.Ordinal))
            {
                error = $"manifest.json 中角色 {spec.Role} 文件名无效或不受支持。";
                return false;
            }
            string declaredHash = entry.Sha256?.Trim().ToLowerInvariant() ?? "";
            if (!string.Equals(declaredHash, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                error = $"manifest.json 中角色 {spec.Role} 的校验值不匹配锁定版本。";
                return false;
            }

            string assetPath = Path.Combine(dir, entry.Filename);
            if (!File.Exists(assetPath))
            {
                error = $"缺少模型文件：{entry.Filename}。";
                return false;
            }
            var info = new FileInfo(assetPath);
            if (info.Length != spec.Size || (entry.Size.HasValue && entry.Size.Value != info.Length))
            {
                error = $"模型文件大小不匹配：{entry.Filename}。";
                return false;
            }
            if (!VerifyFileSha256(assetPath, spec.Sha256))
            {
                error = $"模型文件 SHA-256 校验未通过：{entry.Filename}。";
                return false;
            }
        }

        return true;
    }

    public static bool VerifyOrtDll(string? ortPath)
    {
        if (string.IsNullOrWhiteSpace(ortPath) || !File.Exists(ortPath)) return false;
        try
        {
            long len = new FileInfo(ortPath).Length;
            foreach (var (expectedSize, expectedSha) in AcceptedOrtPayloads)
            {
                if (len == expectedSize && VerifyFileSha256(ortPath, expectedSha))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    public static bool VerifyDirectoryHashes(string? dir)
    {
        try { return VerifyModelDirectory(dir, out _) && VerifyOrtDll(ResolveOrtDllPath(dir)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static async Task<bool> TryEnsureInstalledInBackgroundAsync(CancellationToken cancellationToken = default)
    {
        if (IsInstalled) return true;
        if (_isDownloading) return false;
        await DownloadAndInstallAsync(null, cancellationToken).ConfigureAwait(false);
        return IsInstalled;
    }

    public static Task DownloadAndInstallAsync(
        IProgress<OcrDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default) => InstallAsync(null, progress, cancellationToken);

    public static Task InstallFromZipAsync(
        string zipPath,
        IProgress<OcrDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default) => InstallAsync(zipPath ?? "", progress, cancellationToken);

    // Internal reports must stay in order. UI subscribers already dispatch onto their own thread.
    private sealed class InstallProgress(Action<OcrDownloadProgress> report) : IProgress<OcrDownloadProgress>
    {
        public void Report(OcrDownloadProgress value) => report(value);
    }

    private static async Task InstallAsync(string? zipPath, IProgress<OcrDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (zipPath != null && !File.Exists(zipPath))
            throw new FileNotFoundException("未找到指定的离线 OCR 压缩包。", zipPath);

        await InstallGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _isDownloading = true;
        _currentStatusText = "正在检查离线识别包…";

        var combinedProgress = new InstallProgress(p =>
        {
            _currentStatusText = p.StatusText;
            progress?.Report(p);
            ProgressChanged?.Invoke(p);
        });

        try
        {
            StateChanged?.Invoke();
            if (zipPath != null)
            {
                await InstallFromZipCoreAsync(zipPath, combinedProgress, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 1. Fast local companion archive check (e.g., adjacent to installer/portable folder)
            foreach (string localCandidate in ProbeAdjacentArchivePaths())
            {
                if (File.Exists(localCandidate))
                {
                    combinedProgress.Report(new(0.15, "发现本地离线引擎包，正在校验…"));
                    await InstallFromZipCoreAsync(localCandidate, combinedProgress, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            // 2. Optional user-configured custom full-archive URL
            string? overrideUrl = Environment.GetEnvironmentVariable("STOOLS_OCR_PACKAGE_URL");
            if (string.IsNullOrWhiteSpace(overrideUrl))
                overrideUrl = Settings.Current.OcrPackageUrl;
            if (!string.IsNullOrWhiteSpace(overrideUrl))
            {
                string tempRoot = Path.Combine(Path.GetTempPath(), "STools.OcrZip." + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempRoot);
                try
                {
                    string tempZip = Path.Combine(tempRoot, ArchiveFileName);
                    using var http = CreateHttpClient();
                    await DownloadArchiveAsync(http, overrideUrl.Trim(), tempZip, combinedProgress, cancellationToken).ConfigureAwait(false);
                    await InstallFromZipCoreAsync(tempZip, combinedProgress, cancellationToken).ConfigureAwait(false);
                    return;
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            }

            // 3. Incremental direct install into SinE shared PP-OCRv5 directory (reuses verified SWork assets!)
            await Task.Run(() => DownloadIncrementalDirectCoreAsync(combinedProgress, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _isDownloading = false;
            _currentStatusText = "";
            InstallGate.Release();
            StateChanged?.Invoke();
        }
    }

    private static async Task DownloadIncrementalDirectCoreAsync(
        IProgress<OcrDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        string targetDir = PaddleOcr.InstallDirectory;
        string existingDir = PaddleOcr.ActiveDirectory;
        string parentDir = Path.GetDirectoryName(targetDir)
            ?? throw new InvalidOperationException("无法解析 SinE 共享 OCR 目录路径。");
        Directory.CreateDirectory(parentDir);

        string stagingDir = Path.Combine(parentDir, "PP-OCRv5.staging." + Guid.NewGuid().ToString("N"));
        string tempRoot = Path.Combine(Path.GetTempPath(), "STools.OcrInstall." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(tempRoot);

        try
        {
            using var http = CreateHttpClient();
            int totalSteps = ModelAssets.Length + 1; // 4 model/dict files + onnxruntime.dll

            for (int i = 0; i < ModelAssets.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var spec = ModelAssets[i];
                string stagedPath = Path.Combine(stagingDir, spec.FileName);
                double stepBase = (double)i / totalSteps * 0.90;
                double stepSpan = 0.90 / totalSteps;

                string? reusable = FindVerifiedExistingFile(spec.FileName, spec.Size, spec.Sha256, targetDir, existingDir);
                if (reusable != null)
                {
                    progress?.Report(new(stepBase + stepSpan * 0.5, $"复用本地共享模型：{spec.Role}…"));
                    File.Copy(reusable, stagedPath, overwrite: true);
                }
                else
                {
                    string dlPath = Path.Combine(tempRoot, spec.FileName);
                    var subProgress = progress == null ? null : new InstallProgress(p =>
                        progress.Report(new(stepBase + p.Fraction * stepSpan, $"正在下载 {spec.Role} 模型… {p.StatusText}")));
                    await DownloadArchiveAsync(http, spec.Url, dlPath, subProgress, cancellationToken).ConfigureAwait(false);
                    var info = new FileInfo(dlPath);
                    if (info.Length != spec.Size || !VerifyFileSha256(dlPath, spec.Sha256))
                        throw new InvalidDataException($"下载的模型 {spec.FileName} SHA-256 校验未通过。");
                    File.Move(dlPath, stagedPath, overwrite: true);
                }
            }

            // Provision onnxruntime.dll (reuse existing verified copy from shared dir / app dir / SWork if present)
            cancellationToken.ThrowIfCancellationRequested();
            double ortBase = (double)ModelAssets.Length / totalSteps * 0.90;
            double ortSpan = 0.90 / totalSteps;
            string stagedOrt = Path.Combine(stagingDir, OrtDllFileName);
            string? existingOrt = ResolveOrtDllPath(existingDir);
            if (existingOrt != null && VerifyOrtDll(existingOrt))
            {
                progress?.Report(new(ortBase + ortSpan * 0.5, "复用本地已校验推理运行时…"));
                File.Copy(existingOrt, stagedOrt, overwrite: true);
            }
            else
            {
                string ortZip = Path.Combine(tempRoot, "onnxruntime-win-x64.zip");
                Exception? lastErr = null;
                bool downloaded = false;
                foreach (string url in OrtArchiveUrls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var subProgress = progress == null ? null : new InstallProgress(p =>
                            progress.Report(new(ortBase + p.Fraction * ortSpan, $"正在下载推理运行时… {p.StatusText}")));
                        await DownloadArchiveAsync(http, url, ortZip, subProgress, cancellationToken).ConfigureAwait(false);
                        ExtractVerifiedOrtFromZip(ortZip, stagedOrt, Path.Combine(stagingDir, "ONNXRUNTIME-LICENSE.txt"), cancellationToken);
                        downloaded = true;
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        lastErr = ex;
                    }
                }
                if (!downloaded)
                {
                    throw new IOException(
                        "未能下载 ONNX Runtime 推理组件（" + (lastErr?.Message ?? "连接失败") + "）。可使用「导入离线包…」选择本地 " + ArchiveFileName + "。",
                        lastErr);
                }
            }

            WriteManifestFile(stagingDir);
            CommitStagedDirectory(stagingDir, targetDir, progress, cancellationToken);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(tempRoot);
        }
    }

    internal static async Task DownloadArchiveAsync(HttpClient http, string url, string tempPath,
        IProgress<OcrDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        // ResponseHeadersRead ends HttpClient's timeout at the headers. Bound the entire transfer.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        try
        {
            progress?.Report(new(0.02, "正在连接离线引擎源…"));
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalLen = response.Content.Headers.ContentLength;
            if (totalLen is > 160 * 1024 * 1024)
                throw new InvalidDataException("远端离线引擎包体积超出安全上限。");

            await using (var netStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            await using (var outStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    readTotal += read;
                    if (readTotal > 160 * 1024 * 1024)
                        throw new InvalidDataException("下载数据超出安全上限。");
                    await outStream.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                    if (totalLen is > 0)
                    {
                        double pct = Math.Clamp((double)readTotal / totalLen.Value, 0.0, 1.0);
                        progress?.Report(new(pct * 0.85, $"{readTotal / 1048576.0:0.0} / {totalLen.Value / 1048576.0:0.0} MB"));
                    }
                    else
                    {
                        progress?.Report(new(0.5, $"已下载 {readTotal / 1048576.0:0.0} MB…"));
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("下载离线引擎包超时。", ex);
        }
    }

    private static Task InstallFromZipCoreAsync(
        string zipPath,
        IProgress<OcrDownloadProgress>? progress,
        CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new(0.85, "正在解压并校验 SHA-256…"));

        string targetDir = PaddleOcr.InstallDirectory;
        string parentDir = Path.GetDirectoryName(targetDir)
            ?? throw new InvalidOperationException("无法解析 SinE 共享 OCR 目录路径。");
        Directory.CreateDirectory(parentDir);
        string stagingDir = Path.Combine(parentDir, "PP-OCRv5.staging." + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(stagingDir);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var spec in ModelAssets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = FindZipEntryByFileName(archive, spec.FileName)
                        ?? throw new InvalidDataException($"离线包缺少必需组件：{spec.FileName}。");
                    ExtractAndVerifyAnyEntry(entry, Path.Combine(stagingDir, spec.FileName), [(spec.Size, spec.Sha256)], cancellationToken);
                }

                var ortEntry = FindZipEntryByFileName(archive, OrtDllFileName);
                string stagedOrt = Path.Combine(stagingDir, OrtDllFileName);
                if (ortEntry != null)
                {
                    ExtractAndVerifyAnyEntry(ortEntry, stagedOrt, AcceptedOrtPayloads, cancellationToken);
                }
                else
                {
                    string? existingOrt = ResolveOrtDllPath(targetDir);
                    if (existingOrt != null && VerifyOrtDll(existingOrt))
                        File.Copy(existingOrt, stagedOrt, overwrite: true);
                    else
                        throw new InvalidDataException($"离线包缺少必需组件：{OrtDllFileName}。");
                }
            }

            WriteManifestFile(stagingDir);
            CommitStagedDirectory(stagingDir, targetDir, progress, cancellationToken);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }, cancellationToken);

    public static void RemoveLocalPackage()
    {
        PaddleOcr.Stop();
        string targetDir = PaddleOcr.InstallDirectory;
        RemovePackageFiles(targetDir);

        if (string.IsNullOrWhiteSpace(PaddleOcr.TestDirectoryOverride))
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(SharedOcrRegistrySubKey, throwOnMissingSubKey: false);
            }
            catch { }
            CleanupLegacyV4Directory();
        }
        StateChanged?.Invoke();
    }

    internal static void WriteManifestFile(string dir)
    {
        var files = new Dictionary<string, OcrManifestFile>(StringComparer.Ordinal);
        foreach (var spec in ModelAssets)
        {
            files[spec.Role] = new OcrManifestFile
            {
                Filename = spec.FileName,
                Sha256 = spec.Sha256,
                Size = spec.Size
            };
        }
        var manifest = new OcrAssetManifest
        {
            SchemaVersion = 1,
            EngineId = EngineId,
            Variant = Variant,
            Version = OcrVersion,
            License = "Apache-2.0",
            Files = files
        };
        string json = JsonSerializer.Serialize(manifest, OcrManifestJsonContext.Default.OcrAssetManifest);
        string manifestPath = Path.Combine(dir, ManifestFileName);
        string tmp = manifestPath + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, manifestPath, overwrite: true);
    }

    private static void CommitStagedDirectory(string stagingDir, string targetDir,
        IProgress<OcrDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(new(0.96, "正在原子切换 SinE 共享离线引擎…"));
        cancellationToken.ThrowIfCancellationRequested();
        PaddleOcr.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        string parentDir = Path.GetDirectoryName(targetDir)!;
        string backupDir = Path.Combine(parentDir, "PP-OCRv5.old." + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(targetDir))
        {
            if ((File.GetAttributes(targetDir) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("共享 OCR 目录已重定向，无法直接替换。");
            Directory.Move(targetDir, backupDir);
        }
        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (!Directory.Exists(targetDir) && Directory.Exists(backupDir))
                Directory.Move(backupDir, targetDir);
            throw;
        }

        try { RemovePackageFiles(backupDir, restoreExtrasTo: targetDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            STools.Contracts.Logger.For("Translation").Warn("旧识别目录中有文件未能迁回，已留在 " + backupDir, ex);
        }

        if (string.IsNullOrWhiteSpace(PaddleOcr.TestDirectoryOverride))
        {
            RegisterSharedContract(targetDir);
            CleanupLegacyV4Directory();
        }

        progress?.Report(new(1.0, "SinE 共享 PP-OCRv5 已就绪"));
    }

    private static void RemovePackageFiles(string path, string? restoreExtrasTo = null)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("共享 OCR 目录已重定向，无法直接清理。");

        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry is FileInfo && PackageFiles.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))
                entry.Delete();
            else if (restoreExtrasTo != null)
            {
                // The directory is shared. Preserve other files without replacing a new component.
                string target = Path.Combine(restoreExtrasTo, entry.Name);
                if (entry is FileInfo file) file.MoveTo(target);
                else if (entry is DirectoryInfo folder) folder.MoveTo(target);
            }
        }
        if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
    }

    private static void RegisterSharedContract(string modelDir)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SharedOcrRegistrySubKey, writable: true);
            if (key == null) return;
            key.SetValue("Path", modelDir, RegistryValueKind.String);
            key.SetValue("Manifest", Path.Combine(modelDir, ManifestFileName), RegistryValueKind.String);
            key.SetValue("Version", OcrVersion, RegistryValueKind.String);
            key.SetValue("Variant", Variant, RegistryValueKind.String);
        }
        catch { }
    }

    internal static void CleanupLegacyV4Directory()
    {
        try
        {
            string legacyDir = Path.Combine(STools.Contracts.AppPaths.LocalDataDirectory, "Translation", "ocr");
            string models = Path.Combine(legacyDir, "models");
            string exe = Path.Combine(legacyDir, "RapidOCR-json.exe");
            if (!File.Exists(exe) || !Directory.Exists(models) ||
                (File.GetAttributes(legacyDir) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(models) & FileAttributes.ReparsePoint) != 0) return;
            foreach (string model in new[] { "ch_PP-OCRv4_det_infer.onnx", "ch_ppocr_mobile_v2.0_cls_infer.onnx",
                "dict_chinese.txt", "rec_ch_PP-OCRv4_infer.onnx" })
                File.Delete(Path.Combine(models, model));
            File.Delete(exe);
            if (!Directory.EnumerateFileSystemEntries(models).Any()) Directory.Delete(models);
            if (!Directory.EnumerateFileSystemEntries(legacyDir).Any()) Directory.Delete(legacyDir);
        }
        catch { }
    }

    private static void ExtractVerifiedOrtFromZip(string zipPath, string destDllPath, string destLicensePath, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var dllEntry = FindZipEntryByFileName(archive, OrtDllFileName)
            ?? throw new InvalidDataException("ONNX Runtime 压缩包中未找到 onnxruntime.dll。");
        ExtractAndVerifyAnyEntry(dllEntry, destDllPath, AcceptedOrtPayloads, ct);

        var licEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(Path.GetFileName(e.FullName.Replace('\\', '/')), "LICENSE", StringComparison.OrdinalIgnoreCase) &&
            e.Length is > 0 and <= 256 * 1024);
        if (licEntry != null)
        {
            try
            {
                using var src = licEntry.Open();
                using var dst = new FileStream(destLicensePath, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
            }
            catch { }
        }
    }

    internal static void ExtractAndVerifyAnyEntry(
        ZipArchiveEntry entry,
        string destPath,
        (long Size, string Sha256)[] accepted,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!accepted.Any(spec => spec.Size == entry.Length))
            throw new InvalidDataException($"组件大小异常：{entry.Name}。");

        // The destination is a fixed component name in our staging directory. If a
        // mirror fails, release only the file we created so the next one can retry.
        using var input = entry.Open();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                byte[] buffer = new byte[65536];
                long written = 0;
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    written += n;
                    if (written > entry.Length)
                        throw new InvalidDataException($"组件解压体积超出预期：{entry.Name}。");
                    sha.AppendData(buffer, 0, n);
                    output.Write(buffer, 0, n);
                }
                string actual = Convert.ToHexString(sha.GetHashAndReset());
                if (written != entry.Length || !accepted.Any(spec => spec.Size == written &&
                    string.Equals(actual, spec.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"组件 SHA-256 校验未通过：{entry.Name}。");
            }
        }
        catch
        {
            File.Delete(destPath);
            throw;
        }
    }

    private static ZipArchiveEntry? FindZipEntryByFileName(ZipArchive archive, string fileName) =>
        archive.Entries.FirstOrDefault(e =>
        {
            string norm = e.FullName.Replace('\\', '/');
            if (norm.EndsWith('/')) return false;
            return string.Equals(norm, fileName, StringComparison.OrdinalIgnoreCase) ||
                   norm.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase);
        });

    private static string? FindVerifiedExistingFile(string fileName, long expectedSize, string expectedSha256, params string[] dirs)
    {
        foreach (string dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string p = Path.Combine(dir, fileName);
            if (!File.Exists(p)) continue;
            try
            {
                if (new FileInfo(p).Length == expectedSize && VerifyFileSha256(p, expectedSha256))
                    return p;
            }
            catch { }
        }
        return null;
    }

    private static bool VerifyFileSha256(string path, string expectedHex)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        string actual = Convert.ToHexString(SHA256.HashData(fs));
        return string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeSingleFilename(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Contains('/') || name.Contains('\\') || name == "." || name == "..") return false;
        return string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);
    }

    private static string? ReadHkcuString(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            string? val = key?.GetValue(valueName) as string;
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }
        catch { return null; }
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("STools/0.6.2");
        return http;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static IEnumerable<string> ProbeAdjacentArchivePaths()
    {
        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, ArchiveFileName);
        var parent = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (parent != null)
        {
            yield return Path.Combine(parent.FullName, ArchiveFileName);
            yield return Path.Combine(parent.FullName, "dist", ArchiveFileName);
        }
    }
}
