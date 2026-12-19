using System.Drawing;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Features.QrScan;
using STools.Platform.Windows;

namespace STools.Desktop;

internal sealed class QrScanController : IDisposable
{
    private readonly AppHost _host;
    private readonly IUiDispatcher _ui;
    private NativeSelectionOverlay? _selection;
    private QrResultOverlay? _resultOverlay;
    private bool _restoreMainAfterCancel;
    private int _generation;

    public QrScanController(AppHost host)
    {
        _host = host;
        _ui = host.Dispatcher;
    }

    public async Task StartRegionScanAsync()
    {
        if (_selection is { IsClosed: false }) return;
        CloseResultOverlay();

        _host.SyncThemeState();
        _restoreMainAfterCancel = _host.IsMainWindowVisible;
        long prevHideElapsed = Environment.TickCount64 - _host.Tools.Hub.LastPopupHiddenTick;
        bool anyHid = _host.Tools.Hub.NotifyBeforeScreenCapture();
        int version = ++_generation;

        int waitMs = anyHid ? 140 : (prevHideElapsed is >= 0 and < 140 ? (int)(140 - prevHideElapsed) : 0);
        if (anyHid) Win32.DwmFlush();
        if (waitMs > 0)
            await Task.Delay(waitMs);

        if (version != _generation || !_host.QrScan.IsEnabled)
            return;

        try
        {
            nint previousForeground = DesktopCapture.Foreground();
            Rectangle bounds = DesktopCapture.VirtualBounds;
            var screenshot = DesktopCapture.Capture(bounds);
            bool ownershipTransferred = false;
            try
            {
                _selection = new NativeSelectionOverlay(
                    screenshot,
                    bounds,
                    onSelected: (cropped, screenRect) =>
                    {
                        _selection = null;
                        _restoreMainAfterCancel = false;
                        _ = DecodeAndPresentAsync(cropped, screenRect, previousForeground);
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
                    },
                    hintText: "拖选要识别的二维码区域  ·  Esc 取消");
                ownershipTransferred = true;
            }
            finally
            {
                if (!ownershipTransferred)
                    screenshot.Dispose();
            }
        }
        catch (Exception ex)
        {
            _host.Tools.Notify("二维码识别", ex.Message);
        }
    }

    public async Task<QrDecodeResult?> ScanClipboardImageAsync()
    {
        byte[]? png = WindowsClipboard.GetPngBytes(maxBytes: 16 * 1024 * 1024);
        if (png == null || png.Length == 0)
            return null;

        return await Task.Run(() =>
        {
            var (w, h, pixels) = NativeBitmap.DecodeThumbnailPbgra(png, 2048, 2048);
            if (w <= 0 || h <= 0 || pixels.Length == 0) return null;
            return QrDecoder.DecodeBgra(pixels, w, h, w * 4);
        });
    }

    public void PresentResult(QrPayload payload, Rectangle anchorBounds)
    {
        CloseResultOverlay();
        _host.SyncThemeState();
        _resultOverlay = QrResultOverlay.Show(
            payload,
            anchorBounds,
            onFeedback: msg => _host.Tools.Notify("二维码识别", msg),
            onClosed: () =>
            {
                _resultOverlay = null;
                _host.ScheduleIdleTrim();
            });
    }

    private async Task DecodeAndPresentAsync(Bitmap cropped, Rectangle screenRect, nint previousForeground)
    {
        QrDecodeResult? decoded = null;
        try
        {
            decoded = await Task.Run(() => QrDecoder.Decode(cropped));
        }
        catch (Exception ex)
        {
            Logger.For("QrScan").Warn("解码二维码异常：" + ex.Message);
        }
        finally
        {
            cropped.Dispose();
        }

        _ui.BeginInvoke(() =>
        {
            if (_host.Exiting) return;
            if (decoded == null)
            {
                _host.Tools.Notify("二维码识别", "选区内未检测到可识别的二维码。");
                DesktopCapture.RestoreForeground(previousForeground);
                return;
            }
            PresentResult(decoded.Payload, screenRect);
        });
    }

    public void CloseResultOverlay()
    {
        _resultOverlay?.Close();
        _resultOverlay = null;
    }

    public void CloseAll()
    {
        _generation++;
        _selection?.Close();
        _selection = null;
        CloseResultOverlay();
    }

    public void Dispose() => CloseAll();
}
