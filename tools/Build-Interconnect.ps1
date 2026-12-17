param(
    [string]$Source = (Join-Path $PSScriptRoot '../../SLink-Core'),
    [string]$Cargo = 'cargo',
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $Source).Path
$repo = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $repo 'third_party/slink'
$revision = (Get-Content -LiteralPath (Join-Path $vendor 'REVISION') -Raw).Trim()
$head = & git -C $source rev-parse HEAD
if ($LASTEXITCODE -or $head -ne $revision) { throw "SLink-Core must be checked out at $revision." }
$changes = & git -C $source status --porcelain --untracked-files=normal
if ($LASTEXITCODE -or $changes) { throw 'SLink-Core must be a clean source checkout.' }
$Manifest = Join-Path $source 'Cargo.toml'
$target = Join-Path $repo '.cache/slink-target'
$triple = 'x86_64-pc-windows-msvc'
$original = $env:CARGO_ENCODED_RUSTFLAGS
try {
    $sep = [char]31
    $flags = @()
    if ($original) { $flags += $original.Split($sep) }
    elseif ($env:RUSTFLAGS) { $flags += $env:RUSTFLAGS -split '\s+' | Where-Object { $_ } }
    $cargoCache = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    foreach ($mapping in @(@($env:USERPROFILE, '/home/build'), @($cargoCache, '/cargo'), @($source, '/src/slink-core'))) {
        $path = [IO.Path]::GetFullPath($mapping[0])
        $flags += "--remap-path-prefix=$path=$($mapping[1])"
        $flags += "--remap-path-prefix=$($path.Replace('\','/'))=$($mapping[1])"
    }
    $flags += '-Clink-arg=/PDBALTPATH:%_PDB%'
    $flags += '-Clink-arg=/Brepro'
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join $sep
    & $Cargo build -p slink-ffi --locked --release --target $triple --target-dir $target --manifest-path $Manifest
    if ($LASTEXITCODE -ne 0) { throw 'Rust 互联内核编译失败。' }
    if (-not $SkipTests) {
        & $Cargo test --workspace --locked --release --target $triple --target-dir $target --manifest-path $Manifest
        if ($LASTEXITCODE -ne 0) { throw 'Rust 互联内核测试失败。' }
    }
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $original
}

$json = & $Cargo metadata --locked --format-version 1 --filter-platform $triple --manifest-path $Manifest
if ($LASTEXITCODE -ne 0) { throw '无法读取 Cargo 的依赖解析结果。' }
$graph = ($json -join [Environment]::NewLine) | ConvertFrom-Json
$nodes = @{}
foreach ($node in $graph.resolve.nodes) { $nodes[$node.id] = $node }
$included = @{}
$pending = [Collections.Generic.Stack[string]]::new()
$ffi = $graph.packages | Where-Object name -eq 'slink-ffi'
$pending.Push($ffi.id)
while ($pending.Count -gt 0) {
    $id = $pending.Pop()
    if ($included.ContainsKey($id)) { continue }
    $included[$id] = $true
    foreach ($dep in $nodes[$id].deps) {
        if (@($dep.dep_kinds | Where-Object { $_.kind -ne 'dev' }).Count) { $pending.Push($dep.pkg) }
    }
}
$output = [Text.StringBuilder]::new()
foreach ($pkg in ($graph.packages | Where-Object { $included[$_.id] -and $_.source } | Sort-Object name,version)) {
    $dir = Split-Path -Parent $pkg.manifest_path
    $files = @(Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|COPYRIGHT|NOTICE)([._-]|$)' })
    if ($pkg.license_file) { $files += Get-Item -LiteralPath (Join-Path $dir $pkg.license_file) }
    if (-not $files.Count) { throw "找不到 $($pkg.name) $($pkg.version) 的许可原文。" }
    [void]$output.AppendLine("===== $($pkg.name) $($pkg.version) | $($pkg.license) =====")
    foreach ($file in ($files | Sort-Object FullName -Unique)) {
        [void]$output.AppendLine($file.Name)
        [void]$output.AppendLine([IO.File]::ReadAllText($file.FullName))
    }
}

Copy-Item -LiteralPath (Join-Path $target "$triple/release/slink_native.dll") -Destination (Join-Path $vendor 'slink_native.dll') -Force
[IO.File]::WriteAllText((Join-Path $vendor 'Rust-THIRD-PARTY-NOTICES.txt'), $output.ToString(), [Text.UTF8Encoding]::new($false))
$digest = (Get-FileHash -LiteralPath (Join-Path $vendor 'slink_native.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $vendor 'SHA256'), $digest + [char]10, [Text.Encoding]::ASCII)
