# Build Windows multi-resolution STools.ico (and 1024px STools.png) from SinE V6.1 SVG artwork.
# Uses per-size optical SVGs (assets/icon/optics/<16|20|24|32>/STools.svg) and master SVG (assets/icon/STools.svg)
# via Chromium headless when available, or falls back to downscaling assets/STools.png.
# Usage: .\tools\make-icon.ps1
$ErrorActionPreference = 'Stop'
$assetsDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../assets'))
$iconRoot = Join-Path $assetsDir 'icon'
$masterSvg = Join-Path $iconRoot 'STools.svg'
$sourcePng = Join-Path $assetsDir 'STools.png'
$outIco = Join-Path $assetsDir 'STools.ico'
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)

$node = Get-Command node -ErrorAction SilentlyContinue
$browser = @(
    'C:\Program Files\Google\Chrome\Application\chrome.exe',
    'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
    'C:\Program Files\Microsoft\Edge\Application\msedge.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ((Test-Path $masterSvg) -and $node -and $browser) {
    $tmpJs = Join-Path $env:TEMP ("stools-make-icon-" + [Guid]::NewGuid().ToString('N') + ".mjs")
    $profileDir = Join-Path $env:TEMP ("stools-make-icon-prof-" + [Guid]::NewGuid().ToString('N'))
    try {
        @'
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';

const [browserExe, iconRoot, outPng, outIco, profileDir] = process.argv.slice(2);
const port = 9400 + Math.floor(Math.random() * 400);
const chrome = spawn(browserExe, [
  '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
  '--disable-extensions', `--remote-debugging-port=${port}`, `--user-data-dir=${profileDir}`, 'about:blank'
], { stdio: 'ignore' });

async function waitForWs() {
  for (let i = 0; i < 60; i++) {
    try {
      const res = await fetch(`http://127.0.0.1:${port}/json/list`);
      const page = (await res.json()).find(t => t.type === 'page' && t.webSocketDebuggerUrl);
      if (page) return page.webSocketDebuggerUrl;
    } catch {}
    await new Promise(r => setTimeout(r, 150));
  }
  throw new Error('Chromium CDP failed to start');
}

function connectCdp(wsUrl) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(wsUrl);
    let nextId = 1;
    const pending = new Map();
    ws.addEventListener('open', () => resolve({
      send(method, params = {}) {
        const id = nextId++;
        return new Promise((res, rej) => { pending.set(id, { res, rej }); ws.send(JSON.stringify({ id, method, params })); });
      },
      close() { ws.close(); }
    }));
    ws.addEventListener('error', reject);
    ws.addEventListener('message', ev => {
      const msg = JSON.parse(ev.data);
      if (msg.id && pending.has(msg.id)) {
        const { res, rej } = pending.get(msg.id);
        pending.delete(msg.id);
        if (msg.error) rej(new Error(msg.error.message)); else res(msg.result);
      }
    });
  });
}

try {
  const cdp = await connectCdp(await waitForWs());
  await cdp.send('Page.enable');
  await cdp.send('Emulation.setDefaultBackgroundColorOverride', { color: { r: 0, g: 0, b: 0, a: 0 } });
  const renderSvg = async (svgPath, size) => {
    const svg = fs.readFileSync(svgPath, 'utf8');
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: size, height: size, deviceScaleFactor: 1, mobile: false });
    const html = `<!doctype html><html><head><style>html,body{margin:0;padding:0;width:${size}px;height:${size}px;background:transparent;overflow:hidden;}svg{display:block;width:${size}px;height:${size}px;}</style></head><body>${svg}</body></html>`;
    const { frameTree } = await cdp.send('Page.getFrameTree');
    await cdp.send('Page.setDocumentContent', { frameId: frameTree.frame.id, html });
    await new Promise(r => setTimeout(r, 60));
    const { data } = await cdp.send('Page.captureScreenshot', { format: 'png', fromSurface: true, omitBackground: true, clip: { x: 0, y: 0, width: size, height: size, scale: 1 } });
    return Buffer.from(data, 'base64');
  };
  const masterSvg = path.join(iconRoot, 'STools.svg');
  const sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
  const entries = [];
  for (const size of sizes) {
    const opt = path.join(iconRoot, 'optics', String(size), 'STools.svg');
    entries.push({ size, buf: await renderSvg(fs.existsSync(opt) ? opt : masterSvg, size) });
  }
  fs.writeFileSync(outPng, await renderSvg(masterSvg, 1024));
  const renderTile = async (canvasSize, iconSize, yOffset) => {
    const svg = fs.readFileSync(masterSvg, 'utf8');
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: canvasSize, height: canvasSize, deviceScaleFactor: 1, mobile: false });
    // Master SVG artwork occupies x=7.9..60, y=8..60.5 within viewBox 0..68 (~76.5% of box).
    const boxSize = Math.round(iconSize / (52.1 / 68));
    const left = Math.round((canvasSize - boxSize) / 2);
    const top = Math.round((canvasSize - boxSize) / 2) + yOffset;
    const html = `<!doctype html><html><head><style>html,body{margin:0;padding:0;width:${canvasSize}px;height:${canvasSize}px;background:transparent;overflow:hidden;position:relative;}svg{position:absolute;left:${left}px;top:${top}px;width:${boxSize}px;height:${boxSize}px;}</style></head><body>${svg}</body></html>`;
    const { frameTree } = await cdp.send('Page.getFrameTree');
    await cdp.send('Page.setDocumentContent', { frameId: frameTree.frame.id, html });
    await new Promise(r => setTimeout(r, 60));
    const { data } = await cdp.send('Page.captureScreenshot', { format: 'png', fromSurface: true, omitBackground: true, clip: { x: 0, y: 0, width: canvasSize, height: canvasSize, scale: 1 } });
    return Buffer.from(data, 'base64');
  };
  fs.writeFileSync(path.join(path.dirname(outPng), 'Tile150.png'), await renderTile(300, 204, -16));
  fs.writeFileSync(path.join(path.dirname(outPng), 'Tile70.png'), await renderTile(140, 104, 0));
  const header = Buffer.alloc(6 + 16 * entries.length);
  header.writeUInt16LE(0, 0); header.writeUInt16LE(1, 2); header.writeUInt16LE(entries.length, 4);
  let offset = header.length;
  for (let i = 0; i < entries.length; i++) {
    const { size, buf } = entries[i];
    const b = 6 + i * 16;
    header.writeUInt8(size === 256 ? 0 : size, b); header.writeUInt8(size === 256 ? 0 : size, b + 1);
    header.writeUInt16LE(1, b + 4); header.writeUInt16LE(32, b + 6);
    header.writeUInt32LE(buf.length, b + 8); header.writeUInt32LE(offset, b + 12);
    offset += buf.length;
  }
  fs.writeFileSync(outIco, Buffer.concat([header, ...entries.map(e => e.buf)]));
  cdp.close();
} finally {
  try { chrome.kill(); } catch {}
}
'@ | Set-Content -Path $tmpJs -Encoding UTF8
        & $node.Source $tmpJs $browser $iconRoot $sourcePng $outIco $profileDir
        if ($LASTEXITCODE -ne 0) { throw "Icon rasterization failed ($LASTEXITCODE)" }
        Write-Host "已从多光学尺寸 SVG 生成 $sourcePng 与 $outIco"
        exit 0
    } finally {
        if (Test-Path $tmpJs) { Remove-Item $tmpJs -Force -ErrorAction SilentlyContinue }
        if (Test-Path $profileDir) { Remove-Item $profileDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Add-Type -AssemblyName System.Drawing
$pngs = [Collections.Generic.List[byte[]]]::new()
$source = [Drawing.Image]::FromFile($sourcePng)
try {
    foreach ($size in $sizes) {
        $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $graphics.DrawImage($source, 0, 0, $size, $size)
            } finally { $graphics.Dispose() }
            $stream = [IO.MemoryStream]::new()
            try { $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png); $pngs.Add($stream.ToArray()) }
            finally { $stream.Dispose() }
        } finally { $bitmap.Dispose() }
    }
} finally { $source.Dispose() }
$file = [IO.File]::Create($outIco)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
        $writer.Write([byte]$dim); $writer.Write([byte]$dim); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$pngs[$i].Length); $writer.Write([uint32]$offset)
        $offset += $pngs[$i].Length
    }
    foreach ($png in $pngs) { $writer.Write($png) }
} finally { $writer.Dispose() }
Write-Host "已生成 $outIco"
