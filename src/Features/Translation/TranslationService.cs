#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using STools.Contracts;
using STools.Ai;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public sealed class TranslationService(AiServices services, AiClient ai) : IToolService
{
    private IToolContext _context = null!;
    private readonly object _sessionsLock = new();
    private readonly HashSet<TranslationSession> _sessions = [];

    public string Key => "Translation";
    public string DisplayName => "屏幕翻译";
    public string Description => "框选区域或截取全屏进行原位贴图翻译，支持切换翻译模式与多张贴图对照。";
    public string IconGlyph => "\uE8BD";
    public bool EnabledByDefault => true;
    public bool IsEnabled { get; private set; }
    public event Action? Disabled;

    public TranslationSettings Settings => Translation.Settings.Current;
    public bool SettingsReadFailed => Translation.Settings.ReadFailed;

    public void Initialize(IToolContext context)
    {
        _context = context;
        TranslationEnvironment.Initialize();
    }

    private static HotkeyBinding[] Bindings(TranslationSettings settings) =>
    [
        new("translation.capture-full", "全屏翻译", settings.FullScreenHotkey),
        new("translation.capture-region", "框选翻译", settings.RegionHotkey)
    ];

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new IOException("请先在屏幕翻译页面恢复 Translation.json。");
        _context.Hotkeys.Replace(Key, Bindings(Settings));
        IsEnabled = true;
        Ocr.Warmup();
    }

    public void UpdateSettings(Action<TranslationSettings> mutate, bool rebindHotkeys = false)
    {
        Translation.Settings.Update(mutate, IsEnabled && rebindHotkeys
            ? settings => _context.Hotkeys.Replace(Key, Bindings(settings))
            : null);
    }

    public void SetRegionShortcut(string value) => UpdateSettings(s => s.RegionHotkey = value, rebindHotkeys: true);
    public void SetFullScreenShortcut(string value) => UpdateSettings(s => s.FullScreenHotkey = value, rebindHotkeys: true);

    /// <summary>创建独立翻译会话。支持多张框选贴图并存，新会话绝不强制关闭已有会话。</summary>
    public TranslationSession CreateSession(NativeBitmap image, bool fullScreen, string? appName, float captureDpi = 0)
    {
        if (!IsEnabled) throw new InvalidOperationException("请先开启屏幕翻译。");
        TranslationSession? session = null;
        session = new TranslationSession(image, fullScreen, appName ?? "", services, ai, s =>
        {
            lock (_sessionsLock) _sessions.Remove(s);
        }, captureDpi);
        lock (_sessionsLock) _sessions.Add(session);
        return session;
    }

    public int ActiveSessionCount
    {
        get { lock (_sessionsLock) return _sessions.Count; }
    }

    public void Disable()
    {
        IsEnabled = false;
        _context?.Hotkeys.Release(Key);
        // Close UI overlays first so no window holds/paints session bitmaps before disposal!
        Disabled?.Invoke();
        TranslationSession[] snapshot;
        lock (_sessionsLock)
        {
            snapshot = _sessions.ToArray();
            _sessions.Clear();
        }
        foreach (var s in snapshot) s.Dispose();
        Bing.Stop();
        PaddleOcr.Stop();
    }

    public void Dispose() => Disable();
}

/// <summary>单次截图或框选的独立翻译会话，内置按模式缓存的已渲染位图以实现空格 0ms 切换。</summary>
public sealed class TranslationSession : IDisposable
{
    private static readonly SemaphoreSlim OcrGate = new(1, 1);
    private readonly NativeBitmap _original;
    private readonly bool _full;
    private readonly string _app;
    private readonly AiServices _services;
    private readonly AiClient _ai;
    private readonly Action<TranslationSession>? _onDisposed;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _ocrTaskLock = new();
    private Task? _ocrTask;
    private readonly Dictionary<string, string> _connectionByMode = new();
    private readonly Dictionary<string, NativeBitmap> _renderedCache = new();
    private readonly List<NativeBitmap> _retiredBitmaps = [];
    private readonly float _captureDpi;
    private List<Block>? _blocks;
    private string _originalText = "";
    private string _ocrMessage = "";
    private bool _closed;

    public string Message { get; private set; } = "识别中…";
    public bool HasPartialWarning { get; private set; }

    public TranslationSession(
        NativeBitmap original,
        bool full,
        string app,
        AiServices services,
        AiClient ai,
        Action<TranslationSession>? onDisposed = null,
        float captureDpi = 0)
    {
        _original = original.Clone();
        _full = full;
        _app = app;
        _services = services;
        _ai = ai;
        _onDisposed = onDisposed;
        _captureDpi = captureDpi;
    }

    public bool TryGetCachedBitmap(string mode, out NativeBitmap? cached)
    {
        cached = null;
        if (_closed) return false;
        if (Modes.UsesAi(mode))
        {
            var profile = _services.Current(Modes.SendsScreenshot(mode) ? AiUse.Image : AiUse.Text);
            if (profile == null) return false;
            var expectedId = $"{profile.Id}|{profile.Address}|{profile.ModelFor(Modes.SendsScreenshot(mode) ? AiUse.Image : AiUse.Text)}";
            if (!_connectionByMode.TryGetValue(mode, out var prev) || prev != expectedId)
                return false;
        }
        return _renderedCache.TryGetValue(mode, out cached);
    }

    public Task<string> ReadOriginalAsync(CancellationToken token) => RunSessionAsync(async ct =>
    {
        await EnsureRecognizedAsync(ct).ConfigureAwait(false);
        return _originalText;
    }, token);

    public async Task<NativeBitmap> RenderAsync(string mode, CancellationToken token)
    {
        var bmp = await RenderCachedInternalAsync(mode, token).ConfigureAwait(false);
        return bmp.Clone();
    }

    /// <summary>返回会话内部持有的已缓存位图引用（供原生窗口 0 拷贝 0ms 切换模式绘制）。</summary>
    public Task<NativeBitmap> RenderSharedAsync(string mode, CancellationToken token) =>
        RenderCachedInternalAsync(mode, token);

    private Task<NativeBitmap> RenderCachedInternalAsync(string mode, CancellationToken token) => RunSessionAsync(async ct =>
    {
        await EnsureRecognizedAsync(ct).ConfigureAwait(false);
        var blocks = _blocks!;
        ct.ThrowIfCancellationRequested();
        if (!Modes.Unlocked(mode, Modes.ScreenshotEnabled, Modes.ParaphraseEnabled))
            throw new InvalidOperationException("请先在设置中开启此翻译模式。");
        if (!Modes.Available(mode, _services, out var reason))
            throw new InvalidOperationException(reason);

        AiTranslation? connection = null;
        if (Modes.UsesAi(mode) && blocks.Any(b => Modes.SendsScreenshot(mode) || !b.Skip))
        {
            connection = _ai.ConnectForTranslation(Modes.SendsScreenshot(mode));
            if (_connectionByMode.TryGetValue(mode, out var previous) && previous != connection.CacheIdentity)
            {
                foreach (var block in blocks) Modes.Clear(block, mode);
                if (_renderedCache.Remove(mode, out var stale)) _retiredBitmaps.Add(stale);
            }
            _connectionByMode[mode] = connection.CacheIdentity;
        }

        if (_renderedCache.TryGetValue(mode, out var existing))
        {
            HasPartialWarning = false;
            Message = BuildModeMessage(mode, true);
            return existing;
        }

        using var online = _services.LinkOnlineRequest(ct);
        TranslationEnvironment.Cancellation = online.Token;
        var outcome = await Modes.TranslateDetailedAsync(mode, blocks, _app, _original, connection!, online.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var rendered = await Task.Run(() =>
        {
            TranslationEnvironment.Cancellation = ct;
            return Renderer.Draw(_original, blocks, b => Modes.Pick(b, mode));
        }, ct).ConfigureAwait(false);

        if (outcome.HadPartialError)
        {
            // 网络/服务部分分块失败时不固化进缓存，切走再切回可仅补翻缺失段；旧位图统一随会话销毁释放
            _retiredBitmaps.Add(rendered);
        }
        else
        {
            _renderedCache[mode] = rendered;
        }

        HasPartialWarning = outcome.MissingCount > 0;
        Message = outcome.MissingCount > 0
            ? Modes.Label(mode) + (outcome.HadPartialError
                ? $" · {outcome.MissingCount} 段未译，切换可补翻"
                : $" · {outcome.MissingCount} 段未译，已保留原文")
            : BuildModeMessage(mode, outcome.Translated);
        return rendered;
    }, token);

    private string BuildModeMessage(string mode, bool translated) =>
        translated
            ? Modes.Label(mode) + (Modes.IsParaphrase(mode) ? " · 意译仅供理解" : "")
            : _ocrMessage;

    private async Task EnsureRecognizedAsync(CancellationToken ct)
    {
        if (_blocks != null) return;
        Task ocrTask;
        lock (_ocrTaskLock)
        {
            if (_blocks != null) return;
            if (_ocrTask == null || _ocrTask.IsFaulted || _ocrTask.IsCanceled)
                _ocrTask = RunOcrUnderLifetimeAsync();
            ocrTask = _ocrTask;
        }
        // Pressing Space mid-OCR cancels only the mode wait, NOT the shared OCR pass!
        await ocrTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunOcrUnderLifetimeAsync()
    {
        var lifetimeToken = _lifetime.Token;
        await OcrGate.WaitAsync(lifetimeToken).ConfigureAwait(false);
        try
        {
            if (_blocks != null) return;
            await Task.Run(() =>
            {
                TranslationEnvironment.Cancellation = lifetimeToken;
                Ocr.CaptureDpi = _captureDpi;
                try
                {
                    _blocks = Pipeline.Recognize(_original, _full, null, out var message, out _originalText) ?? new();
                    Message = _ocrMessage = message ?? $"已识别 {_blocks.Count} 个文字块";
                }
                finally { Ocr.CaptureDpi = 0; }
            }, lifetimeToken).ConfigureAwait(false);
        }
        finally { OcrGate.Release(); }
    }

    private async Task<T> RunSessionAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        var ct = linked.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await run(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public string CopyText(string mode) =>
        _blocks == null ? "" : string.Join(Environment.NewLine, _blocks.Where(x => !x.Skip).Select(b => Modes.Pick(b, mode) ?? b.Text));

    public string OriginalText => _originalText;

    /// <summary>按贴图内像素坐标命中单个文字块，返回该块译文或原文及高亮矩形，供双击精准复制使用。</summary>
    public bool TryHitBlockText(int x, int y, string mode, bool copyOriginal, out string text, out Rectangle bounds) =>
        TryHitBlockText(_blocks, x, y, mode, copyOriginal, out text, out bounds);

    internal static bool TryHitBlockText(
        IReadOnlyList<Block>? blocks,
        int x,
        int y,
        string mode,
        bool copyOriginal,
        out string text,
        out Rectangle bounds)
    {
        text = "";
        bounds = Rectangle.Empty;
        if (blocks == null || blocks.Count == 0) return false;

        Block? best = null;
        float bestArea = float.MaxValue;
        float bestDistSq = float.MaxValue;
        foreach (var b in blocks)
        {
            var r = b.R;
            var hit = RectangleF.Inflate(r, 4f, 4f);
            if (!b.Cover.IsEmpty) hit = RectangleF.Union(hit, b.Cover);
            if (!hit.Contains(x, y)) continue;

            float area = Math.Max(1f, r.Width * r.Height);
            float cx = r.Left + r.Width * 0.5f;
            float cy = r.Top + r.Height * 0.5f;
            float distSq = (x - cx) * (x - cx) + (y - cy) * (y - cy);
            if (area < bestArea - 1f || (Math.Abs(area - bestArea) <= 1f && distSq < bestDistSq))
            {
                best = b;
                bestArea = area;
                bestDistSq = distSq;
            }
        }
        if (best == null) return false;

        string? picked = copyOriginal ? best.Text : (Modes.Pick(best, mode) ?? best.Text);
        if (string.IsNullOrWhiteSpace(picked)) picked = best.Text;
        if (string.IsNullOrWhiteSpace(picked)) return false;

        text = picked.Trim();
        bounds = Rectangle.Round(best.R);
        return true;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _onDisposed?.Invoke(this);
        _lifetime.Cancel();
        _ = ReleaseResourcesAsync();
    }

    private async Task ReleaseResourcesAsync()
    {
        // Wait for any in-flight OCR pass to unwind before disposing _original
        Task? pendingOcr;
        lock (_ocrTaskLock) pendingOcr = _ocrTask;
        if (pendingOcr != null)
        {
            try { await pendingOcr.ConfigureAwait(false); } catch { }
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var bmp in _renderedCache.Values) bmp.Dispose();
            _renderedCache.Clear();
            foreach (var bmp in _retiredBitmaps) bmp.Dispose();
            _retiredBitmaps.Clear();
            _original.Dispose();
            _lifetime.Dispose();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
