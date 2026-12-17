using System.Drawing;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Features.Translation;
using STools.Platform.Windows;

namespace STools.Desktop;

internal sealed class CaptureController : IDisposable
{
    private readonly AppHost _host;
    private readonly IUiDispatcher _ui;
    private readonly List<NativeResultOverlay> _regionOverlays = [];
    private NativeSelectionOverlay? _selection;
    private NativeResultOverlay? _fullOverlay;
    private bool _restoreMainAfterCancel;
    private int _generation;

    public CaptureController(AppHost host)
    {
        _host = host;
        _ui = host.Dispatcher;
    }

    public async Task StartAsync(bool full)
    {
        // Pressing Alt+Q again while fullscreen translation is open closes it immediately.
        if (full && _fullOverlay is { IsClosed: false })
        {
            _fullOverlay.Close();
            _fullOverlay = null;
            return;
        }
        // Ignore re-entrant region hotkey while already dragging selection.
        if (_selection is { IsClosed: false })
        {
            if (full) _selection.Close();
            else return;
        }

        _host.SyncThemeState();
        _restoreMainAfterCancel = _host.IsMainWindowVisible;
        long prevHideElapsed = Environment.TickCount64 - _host.Tools.Hub.LastPopupHiddenTick;
        bool anyHid = _host.Tools.Hub.NotifyBeforeScreenCapture();
        int version = ++_generation;

        // Wait for DWM composition when a visible STools popup just hid (either now or milliseconds ago e.g. SearchWindow)
        int waitMs = anyHid ? 140 : (prevHideElapsed is >= 0 and < 140 ? (int)(140 - prevHideElapsed) : 0);
        if (anyHid) Win32.DwmFlush();
        if (waitMs > 0)
            await Task.Delay(waitMs);

        if (version != _generation || !_host.Translation.IsEnabled)
            return;

        try
        {
            nint previousForeground = DesktopCapture.Foreground();
            string appName = ForegroundApp.Name();
            Rectangle bounds = full
                ? (previousForeground != 0 && !DesktopCapture.IsCurrentProcessWindow(previousForeground)
                    ? DesktopCapture.BoundsForWindow(previousForeground)
                    : DesktopCapture.BoundsForPoint(DesktopCapture.CursorPosition))
                : DesktopCapture.VirtualBounds;
            var screenshot = DesktopCapture.Capture(bounds);
            bool ownershipTransferred = false;
            try
            {
                if (full)
                {
                    _fullOverlay?.Close();
                    _fullOverlay = CreateResultOverlay(screenshot, bounds, true, appName, previousForeground);
                }
                else
                {
                    if (Ocr.WantPaddle(false)) PaddleOcr.Prewarm();
                    if (!_host.AiServices.OfflineMode && Modes.Configured().Contains(Modes.Bing))
                        Bing.PrewarmIfNeeded(_host.AiServices);
                    _selection = new NativeSelectionOverlay(
                        screenshot,
                        bounds,
                        onSelected: (cropped, screenRect) =>
                        {
                            _selection = null;
                            _restoreMainAfterCancel = false;
                            try
                            {
                                using (cropped)
                                {
                                    var overlay = CreateResultOverlay(cropped, screenRect, false, appName, previousForeground);
                                    _regionOverlays.Add(overlay);
                                }
                            }
                            catch (Exception ex)
                            {
                                _host.Tools.Notify("屏幕翻译", ex.Message);
                            }
                        },
                        onCancelled: () =>
                        {
                            _selection = null;
                            if (_restoreMainAfterCancel && !_host.Exiting)
                            {
                                _restoreMainAfterCancel = false;
                                _host.ShowMain();
                            }
                            else
                            {
                                DesktopCapture.RestoreForeground(previousForeground);
                            }
                        });
                    ownershipTransferred = true;
                }
            }
            finally
            {
                if (!ownershipTransferred)
                    screenshot.Dispose();
            }
        }
        catch
        {
            if (_restoreMainAfterCancel && !_host.Exiting)
            {
                _restoreMainAfterCancel = false;
                _host.ShowMain();
            }
            throw;
        }
    }

    public void OpenImageForTest(string path)
    {
        using var image = Bitmap.FromFile(path);
        var work = DesktopCapture.ActiveWorkArea;
        var rect = new Rectangle(work.Left + 60, work.Top + 60, image.Width, image.Height);
        var overlay = CreateResultOverlay(image, rect, false, "Test fixture", DesktopCapture.Foreground());
        _regionOverlays.Add(overlay);
    }

    private NativeResultOverlay CreateResultOverlay(Bitmap image, Rectangle bounds, bool full, string appName, nint previousForeground)
    {
        float captureDpi = DesktopCapture.GetDpiForRect(bounds);
        var session = _host.Translation.CreateSession(image, full, appName, captureDpi);
        NativeResultOverlay? created = null;
        created = new NativeResultOverlay(
            session,
            image,
            bounds,
            full,
            previousForeground,
            _host.AiServices,
            _host.Tools.Hub,
            _ui,
            onClosed: () =>
            {
                if (ReferenceEquals(_fullOverlay, created)) _fullOverlay = null;
                _regionOverlays.Remove(created!);
            });
        return created;
    }

    public void CloseAll()
    {
        _generation++;
        _selection?.Close();
        _selection = null;
        _fullOverlay?.Close();
        _fullOverlay = null;
        foreach (var item in _regionOverlays.ToArray())
            item.Close();
        _regionOverlays.Clear();
    }

    public void Dispose() => CloseAll();
}

