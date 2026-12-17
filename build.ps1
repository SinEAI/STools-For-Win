param(
    [switch]$FrameworkDependent,
    [switch]$SkipTests,
    [switch]$Installer,
    [switch]$PrepareOcrOnly,
    [string]$DotNet = 'dotnet',
    [string]$Cargo,
    [string]$InnoCompiler = 'ISCC.exe'
)
$ErrorActionPreference = 'Stop'
$env:MSBUILDDISABLENODEREUSE = '1'
Set-Location -LiteralPath $PSScriptRoot

if (-not (Get-Command $DotNet -ErrorAction SilentlyContinue)) {
    $cached = Join-Path $env:USERPROFILE '.cache\stools-dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $cached) { $DotNet = $cached } else { throw '需要 .NET 10 SDK。安装后重新运行 build.ps1。' }
}

# 1. Provision & SHA-256 verify SinE shared PP-OCRv5 Mobile models + ONNX Runtime 1.22.0
[xml]$ocrManifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'third_party/PaddleOcrFiles.props')
$ocrModelItems = @($ocrManifest.Project.ItemGroup.PaddleOcrFile)
$ocrRuntimeItem = @($ocrManifest.Project.ItemGroup.PaddleOcrRuntime)[0]
$ocrCacheDir = Join-Path $PSScriptRoot '.cache/ppocrv5'
$ocrVersion = 'PP-OCRv5-mobile-rapidocr-3.10.0'

function Test-Sha256File([string]$path, [string]$expectedLower) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    return ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -eq $expectedLower.ToLowerInvariant())
}

function Invoke-DownloadWithRetry([string]$uri, [string]$outFile, [int]$maxAttempts = 3, [int]$timeoutSec = 180) {
    $prevPref = $ProgressPreference; $ProgressPreference = 'SilentlyContinue'
    try {
        for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
            try {
                Invoke-WebRequest -Uri $uri -OutFile $outFile -UseBasicParsing -TimeoutSec $timeoutSec
                return
            } catch {
                if ($attempt -ge $maxAttempts) { throw }
                Start-Sleep -Seconds (5 * $attempt)
            }
        }
    } finally {
        $ProgressPreference = $prevPref
    }
}

function Test-OcrDirectory([string]$dir) {
    foreach ($item in $ocrModelItems) {
        if (-not (Test-Sha256File (Join-Path $dir ([string]$item.FileName)) ([string]$item.Sha256))) { return $false }
    }
    if (-not (Test-Sha256File (Join-Path $dir ([string]$ocrRuntimeItem.FileName)) ([string]$ocrRuntimeItem.Sha256))) { return $false }
    if (-not (Test-Path -LiteralPath (Join-Path $dir 'ONNXRuntime-ThirdPartyNotices.txt'))) { return $false }
    return (Test-Path -LiteralPath (Join-Path $dir 'manifest.json'))
}

function Write-OcrManifest([string]$dir) {
    $files = [ordered]@{}
    foreach ($item in $ocrModelItems) {
        $p = Join-Path $dir ([string]$item.FileName)
        $files[[string]$item.Role] = [ordered]@{
            filename = [string]$item.FileName
            sha256   = ([string]$item.Sha256).ToLowerInvariant()
            size     = (Get-Item -LiteralPath $p).Length
        }
    }
    $manifestObj = [ordered]@{
        schema_version = 1
        engine_id      = 'PP-OCRv5'
        variant        = 'mobile'
        version        = $ocrVersion
        license        = 'Apache-2.0'
        files          = $files
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText((Join-Path $dir 'manifest.json'), ($manifestObj | ConvertTo-Json -Depth 5), $utf8NoBom)
}

$ocrCacheReady = Test-OcrDirectory $ocrCacheDir
if (-not $ocrCacheReady) {
    New-Item -ItemType Directory -Path $ocrCacheDir -Force | Out-Null
    $localAppData = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { [Environment]::GetFolderPath('LocalApplicationData') }
    $seedDirs = @(
        (Join-Path $localAppData 'SinE\Shared\Ocr\PP-OCRv5')
    )

    foreach ($item in $ocrModelItems) {
        $fname = [string]$item.FileName
        $expected = [string]$item.Sha256
        $dest = Join-Path $ocrCacheDir $fname
        if (Test-Sha256File $dest $expected) { continue }
        foreach ($sd in $seedDirs) {
            $cand = Join-Path $sd $fname
            if (Test-Sha256File $cand $expected) { Copy-Item -LiteralPath $cand -Destination $dest -Force; break }
        }
        if (-not (Test-Sha256File $dest $expected)) {
            Write-Host "正在下载 PP-OCRv5 模型：$fname ..."
            Invoke-DownloadWithRetry -uri ([string]$item.Url) -outFile $dest
            if (-not (Test-Sha256File $dest $expected)) { throw "$fname SHA-256 校验失败" }
        }
    }

    $ortName = [string]$ocrRuntimeItem.FileName
    $ortExpected = [string]$ocrRuntimeItem.Sha256
    $ortDest = Join-Path $ocrCacheDir $ortName
    $ortNoticeDest = Join-Path $ocrCacheDir 'ONNXRuntime-ThirdPartyNotices.txt'
    if (-not (Test-Sha256File $ortDest $ortExpected)) {
        foreach ($sd in $seedDirs) {
            $cand = Join-Path $sd $ortName
            if (Test-Sha256File $cand $ortExpected) { Copy-Item -LiteralPath $cand -Destination $ortDest -Force; break }
        }
    }
    if (-not (Test-Sha256File $ortDest $ortExpected) -or -not (Test-Path -LiteralPath $ortNoticeDest)) {
        Write-Host "正在下载 ONNX Runtime $([string]$ocrRuntimeItem.Version) ..."
        $ortStage = Join-Path $ocrCacheDir ('stage-ort-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $ortStage -Force | Out-Null
        try {
            $ortZip = Join-Path $ortStage 'onnxruntime.zip'
            Invoke-DownloadWithRetry -uri ([string]$ocrRuntimeItem.Url) -outFile $ortZip
            Expand-Archive -LiteralPath $ortZip -DestinationPath $ortStage -Force
            if (-not (Test-Sha256File $ortDest $ortExpected)) {
                $dll = Get-ChildItem -Path $ortStage -Recurse -Filter $ortName | Select-Object -First 1
                if ($null -eq $dll) { throw "压缩包中未找到 $ortName" }
                Copy-Item -LiteralPath $dll.FullName -Destination $ortDest -Force
                if (-not (Test-Sha256File $ortDest $ortExpected)) { throw "$ortName SHA-256 校验失败" }
            }
            $notice = Get-ChildItem -Path $ortStage -Recurse -Filter 'ThirdPartyNotices.txt' | Select-Object -First 1
            if ($null -eq $notice) { throw 'ONNX Runtime 压缩包中未找到 ThirdPartyNotices.txt' }
            Copy-Item -LiteralPath $notice.FullName -Destination $ortNoticeDest -Force
        } finally {
            if (Test-Path -LiteralPath $ortStage) { Remove-Item -LiteralPath $ortStage -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
}
# The manifest is generated metadata. A cache hit only validates the pinned payloads.
Write-OcrManifest $ocrCacheDir
if (-not $ocrCacheReady -and -not (Test-OcrDirectory $ocrCacheDir)) { throw 'PP-OCRv5 离线包缓存校验失败' }
if ($PrepareOcrOnly) {
    Write-Host "PP-OCRv5 缓存已就绪：$ocrCacheDir"
    return
}

# All normal build and test entry points use the same pinned x64 SDK payload.
$slinkDir = Join-Path $PSScriptRoot 'third_party/slink'
if ($Cargo) { & (Join-Path $PSScriptRoot 'tools/Build-Interconnect.ps1') -Cargo $Cargo -SkipTests:$SkipTests }
$nativeDll = Join-Path $slinkDir 'slink_native.dll'
[xml]$props = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props')
$version = [string]$props.Project.PropertyGroup.Version
if ($Installer -and $FrameworkDependent) { throw '安装包需要自包含发布，请去掉 -FrameworkDependent。' }
if ($Installer -and -not (Get-Command $InnoCompiler -ErrorAction SilentlyContinue)) {
    $innoCandidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $foundInno = $innoCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if ($foundInno) { $InnoCompiler = $foundInno }
    else { throw '需要 Inno Setup 6 的 ISCC.exe；请通过 -InnoCompiler 指定路径。' }
}

$packageName = "STools-$version-win-x64"
if ($FrameworkDependent) { $packageName += '-framework-dependent' }
$dist = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'dist'))
$out = [IO.Path]::GetFullPath((Join-Path $dist $packageName))
if (-not $out.StartsWith($dist + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '发布路径超出 dist' }
foreach ($dir in @($dist, $out)) {
    if ((Test-Path -LiteralPath $dir) -and ((Get-Item -Force -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "发布目录不能是重解析点：$dir"
    }
}

# 3. Run C# test suite
if (-not $SkipTests) {
    & $DotNet test tests/STools.Rebuild.Tests/STools.Rebuild.Tests.csproj -c Release -nologo --logger 'trx;LogFileName=rebuild.trx'
    if ($LASTEXITCODE -ne 0) { throw 'C# 测试失败' }
}

if (Test-Path -LiteralPath $out) {
    $resolved = (Resolve-Path -LiteralPath $out).Path
    if ($resolved -ne $out -or -not $resolved.StartsWith($dist + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '发布目录校验失败' }
    $runningOutExe = Join-Path $resolved 'STools.exe'
    if (Test-Path -LiteralPath $runningOutExe) {
        # Never execute stale binaries from a previous output directory.
        for ($attempt = 0; ; $attempt++) {
            try {
                $stream = [IO.File]::Open($runningOutExe, 'Open', 'ReadWrite', 'None')
                $stream.Dispose()
                break
            } catch [IO.IOException] {
                if ($attempt -ge 9) { throw '旧发布目录的 STools 仍在使用，请退出后重新构建。' }
                Start-Sleep -Milliseconds 250
            }
        }
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

# 4. Publish NativeAOT self-drawn host & worker (or framework-dependent when requested)
if ($FrameworkDependent) {
    & $DotNet publish src/STools.Desktop/STools.Desktop.csproj -c Release -r win-x64 -p:PublishAot=false --self-contained false -o $out -nologo
} else {
    & $DotNet publish src/STools.Desktop/STools.Desktop.csproj -c Release -r win-x64 -o $out -nologo
}
if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }

$workerOut = Join-Path $out 'Workers'
& $DotNet publish src/Workers/STools.IndexWorker/STools.IndexWorker.csproj -c Release -r win-x64 -o $workerOut -nologo
if ($LASTEXITCODE -ne 0) { throw '辅助工作组件发布失败' }

Get-ChildItem -LiteralPath $out -Recurse -File | Where-Object { $_.Extension -in '.pdb','.exp','.lib' } | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $out 'slink_native.dll') -Force

# Emit standalone SHA-256-verified optional SinE shared PP-OCRv5 offline package
if (-not (Test-OcrDirectory $ocrCacheDir)) {
    throw 'PP-OCRv5 缓存目录缺失或哈希校验不匹配'
}
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$ocrZip = Join-Path $dist 'STools-OCR-PPv5-win-x64.zip'
$ocrPackStage = Join-Path $PSScriptRoot '.cache/ppocrv5_pack_stage'
if (Test-Path -LiteralPath $ocrPackStage) { Remove-Item -LiteralPath $ocrPackStage -Recurse -Force }
$ocrPackSub = Join-Path $ocrPackStage 'PP-OCRv5'
New-Item -ItemType Directory -Path $ocrPackSub -Force | Out-Null
foreach ($item in $ocrModelItems) {
    Copy-Item -LiteralPath (Join-Path $ocrCacheDir ([string]$item.FileName)) -Destination $ocrPackSub -Force
}
Copy-Item -LiteralPath (Join-Path $ocrCacheDir ([string]$ocrRuntimeItem.FileName)) -Destination $ocrPackSub -Force
Copy-Item -LiteralPath (Join-Path $ocrCacheDir 'manifest.json') -Destination $ocrPackSub -Force
Copy-Item -LiteralPath (Join-Path $ocrCacheDir 'ONNXRuntime-ThirdPartyNotices.txt') -Destination (Join-Path $ocrPackSub 'ONNXRuntime-ThirdPartyNotices.txt') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'third_party/licenses/STranslation-THIRD-PARTY-NOTICES.txt') -Destination (Join-Path $ocrPackSub 'THIRD-PARTY-NOTICES.txt') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'third_party/licenses/Apache-2.0.txt') -Destination (Join-Path $ocrPackSub 'Apache-2.0.txt') -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path -LiteralPath $ocrZip) { Remove-Item -LiteralPath $ocrZip -Force }
[IO.Compression.ZipFile]::CreateFromDirectory($ocrPackSub, $ocrZip, [IO.Compression.CompressionLevel]::Optimal, $true)
Remove-Item -LiteralPath $ocrPackStage -Recurse -Force

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination (Join-Path $out 'LICENSE') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $out
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs') -Destination (Join-Path $out 'docs') -Recurse
New-Item -Path (Join-Path $out 'third_party') -ItemType Directory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'third_party/NOTICE.md') -Destination (Join-Path $out 'third_party/NOTICE.md') -Force
$licenseDir = Join-Path $out 'third_party/licenses'
New-Item -ItemType Directory -Path $licenseDir -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $slinkDir 'Rust-THIRD-PARTY-NOTICES.txt') -Destination $licenseDir -Force

# Verify own published binaries do not embed local user profile or repository paths
$leakTokens = @([IO.Path]::GetFullPath($env:USERPROFILE), [IO.Path]::GetFullPath($PSScriptRoot)) | Select-Object -Unique
$ownBins = @(Get-ChildItem -LiteralPath $out -Recurse -File | Where-Object { $_.Name -like 'STools*.dll' -or $_.Name -like 'STools*.exe' -or $_.Name -eq 'slink_native.dll' })
foreach ($bin in $ownBins) {
    $bytes = [IO.File]::ReadAllBytes($bin.FullName)
    $ascii = [Text.Encoding]::UTF8.GetString($bytes)
    $utf16 = [Text.Encoding]::Unicode.GetString($bytes)
    foreach ($tok in $leakTokens) {
        if ($ascii.IndexOf($tok, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $ascii.IndexOf($tok.Replace('\','/'), [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $utf16.IndexOf($tok, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "发布产物包含本机编译路径残留：$($bin.Name)"
        }
    }
}

$manifest = Get-ChildItem -LiteralPath $out -File -Recurse | Sort-Object FullName | ForEach-Object {
    $relative = $_.FullName.Substring($out.Length + 1)
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $relative
}
[IO.File]::WriteAllLines((Join-Path $out 'SHA256SUMS.txt'), $manifest)

Write-Host "发布目录：$out"
Write-Host "可选高精度 OCR 离线包：$ocrZip"
Get-FileHash -LiteralPath $ocrZip -Algorithm SHA256

if ($Installer) {
    $hostHash = (Get-FileHash -LiteralPath (Join-Path $out 'STools.exe') -Algorithm SHA256).Hash
    $workerHash = (Get-FileHash -LiteralPath (Join-Path $workerOut 'STools.IndexWorker.exe') -Algorithm SHA256).Hash
    & $InnoCompiler "/DAppVersion=$version" "/DPayloadDir=$out" "/DHostHash=$hostHash" "/DWorkerHash=$workerHash" (Join-Path $PSScriptRoot 'installer/STools.iss')
    if ($LASTEXITCODE -ne 0) { throw '安装程序编译失败' }
    $setup = Join-Path $dist "STools-$version-Setup-win-x64.exe"
    if (-not (Test-Path -LiteralPath $setup)) { throw '安装程序未生成' }
    $checksums = Join-Path $dist "STools-$version-SHA256SUMS.txt"
    $lines = @($setup, $ocrZip) | ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant(), [IO.Path]::GetFileName($_) }
    [IO.File]::WriteAllLines($checksums, $lines)
    Write-Host "安装包：$setup"
    Write-Host "发布文件校验：$checksums"
    Get-FileHash -LiteralPath $setup -Algorithm SHA256
}
