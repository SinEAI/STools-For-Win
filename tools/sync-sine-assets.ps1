[CmdletBinding()]
param(
    [string]$SineTokensRef = 'v2.0.0',
    [string]$SineSansRef   = 'v2.0.0',
    [string]$SineIconsRef  = 'v2.0.0',
    [switch]$Remote
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$parent = Split-Path -Parent $root

function Ensure-Dir([string]$p) {
    New-Item -ItemType Directory -Force -Path $p | Out-Null
}

function Invoke-Checked([scriptblock]$Cmd, [string]$Label) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Cmd
        if ($LASTEXITCODE -ne 0) {
            throw "$Label failed with exit code $LASTEXITCODE."
        }
    } finally {
        $ErrorActionPreference = $prev
    }
}

function Clone-SinERepo([string]$Repo, [string]$Ref, [string]$Dest) {
    if (Get-Command gh -ErrorAction SilentlyContinue) {
        Invoke-Checked { gh repo clone "SinEAI/$Repo" $Dest -- --quiet --depth 1 --branch $Ref } "Clone $Repo@$Ref"
        return
    }
    Invoke-Checked { git clone --quiet --depth 1 --branch $Ref "https://github.com/SinEAI/$Repo.git" $Dest } "Clone $Repo@$Ref"
}

function Get-PinnedSource([string]$Repo, [string]$Ref, [string]$TmpRoot) {
    $dest = Join-Path $TmpRoot $Repo
    $local = Join-Path $parent $Repo
    $hasLocalTag = $false
    if (-not $Remote -and (Test-Path -LiteralPath (Join-Path $local '.git'))) {
        git -C $local rev-parse --verify --quiet "refs/tags/$Ref" | Out-Null
        $hasLocalTag = ($LASTEXITCODE -eq 0)
    }
    if ($hasLocalTag) {
        Ensure-Dir $dest
        $tar = Join-Path $TmpRoot "$Repo.tar"
        Invoke-Checked { git -C $local archive --format=tar -o $tar $Ref } "Export $Repo@$Ref (local tag)"
        Invoke-Checked { tar -xf $tar -C $dest } "Extract $Repo@$Ref"
        Write-Host "  $Repo@$Ref <- local tag"
    } else {
        Clone-SinERepo $Repo $Ref $dest
        Write-Host "  $Repo@$Ref <- github.com/SinEAI/$Repo"
    }
    return $dest
}

$tmpRoot = Join-Path ([IO.Path]::GetTempPath()) ('stools-sine-assets-' + [guid]::NewGuid().ToString('N'))
try {
    Ensure-Dir $tmpRoot
    Write-Host 'Resolving pinned SinE upstream releases:'
    $tokSrc = Get-PinnedSource 'SinE-Tokens' $SineTokensRef $tmpRoot
    $sansSrc = Get-PinnedSource 'SinE-Sans' $SineSansRef $tmpRoot
    $icSrc = Get-PinnedSource 'SinE-Icons' $SineIconsRef $tmpRoot

    $genDir = Join-Path $root 'src\STools.Desktop\NativeUi\Generated'
    $fontDir = Join-Path $root 'assets\sine\sans'
    $licDir = Join-Path $root 'third_party\licenses'
    Ensure-Dir $genDir
    Ensure-Dir $fontDir
    Ensure-Dir $licDir

    # 1. SinE-Tokens -> SineTokens.cs
    Copy-Item -Force (Join-Path $tokSrc 'tokens\SineTokens.cs') (Join-Path $genDir 'SineTokens.cs')
    Copy-Item -Force (Join-Path $tokSrc 'LICENSE') (Join-Path $licDir 'SinE-Tokens-MIT.txt')

    # 2. SinE-Sans -> SineTypography.cs + SinESansCommon-VF.otf (lightweight Common VF, 3.10 MiB)
    Copy-Item -Force (Join-Path $sansSrc 'tokens\SineTypography.cs') (Join-Path $genDir 'SineTypography.cs')
    Copy-Item -Force (Join-Path $sansSrc 'dist\common\SinESansCommon-VF.otf') (Join-Path $fontDir 'SinESansCommon-VF.otf')
    Copy-Item -Force (Join-Path $sansSrc 'LICENSE.txt') (Join-Path $licDir 'SinE-Sans-OFL-1.1.txt')

    # 3. SinE-Icons + STools local icons -> SineIconData.cs
    Copy-Item -Force (Join-Path $icSrc 'LICENSE') (Join-Path $licDir 'SinE-Icons-MIT.txt')
    $localIcons = Join-Path $root 'assets\sine\local-icons'
    $iconOut = Join-Path $genDir 'SineIconData.cs'
    Invoke-Checked { python -B (Join-Path $PSScriptRoot 'gen_sine_icons.py') --upstream-icons $icSrc --local-icons $localIcons --out $iconOut } 'Compile SinE-Icons'

    Write-Host "Synced SinE-Tokens $SineTokensRef, SinE-Sans $SineSansRef (Common VF), SinE-Icons $SineIconsRef."
} finally {
    if (Test-Path -LiteralPath $tmpRoot) {
        Remove-Item -Recurse -Force -LiteralPath $tmpRoot -ErrorAction SilentlyContinue
    }
}
