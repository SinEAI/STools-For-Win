using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using STools.Contracts;
using STools.Features.Interconnect;
using STools.Platform.Windows;

namespace STools.Desktop;

public static class Program
{
    public static string[] Arguments { get; private set; } = [];
    internal static ShellCommandMessage? InitialShellCommand { get; private set; }
    internal static bool StartedInTray => Arguments.Contains("--tray") || InitialShellCommand != null;
    private static Action? _onShow;
    private static int _pendingShow;
    internal static Action? OnShow
    {
        get => _onShow;
        set
        {
            _onShow = value;
            if (value != null && Interlocked.Exchange(ref _pendingShow, 0) != 0)
                value();
        }
    }
    private static EventWaitHandle? _uninstallSignal;
    private static RegisteredWaitHandle? _uninstallWait;

    private static string UninstallSignalName(string executable)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant())));
        return "Local\\SinE.STools.Uninstall.v1." + hash[..20];
    }

    internal static void RegisterUninstallExit(Action requestExit)
    {
        if (_uninstallSignal != null)
            _uninstallWait = ThreadPool.RegisterWaitForSingleObject(_uninstallSignal, (_, _) => requestExit(), null, Timeout.Infinite, true);
    }

    private static int PrepareUninstall(string executable)
    {
        EventWaitHandle? exitSignal = null;
        try
        {
            if (EventWaitHandle.TryOpenExisting(UninstallSignalName(executable), out exitSignal)) exitSignal.Set();
            var timer = Stopwatch.StartNew();
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId) continue;
                    try
                    {
                        if (!string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)) continue;
                        int remaining = Math.Max(0, 15000 - (int)timer.ElapsedMilliseconds);
                        if (!process.WaitForExit(remaining)) return 1;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        try { if (!process.HasExited) return 1; }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { return 1; }
                    }
                }
            }
            return 0;
        }
        finally { exitSignal?.Dispose(); }
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [STAThread]
    public static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext((nint)(-4)); } catch { }

        try { return Run(args); }
        catch (Exception ex)
        {
            if (args.Contains("--render-check") || args.Contains("--e2e-check") || args.Contains("--prepare-uninstall") || args.Contains("--enable-startup") || args.Contains("--ocr-worker"))
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
            Logger.For("Startup").Error("启动失败", ex);
            string message = "STools 未能启动：" + ex.Message;
            // The failure can be the data directory itself, before any logger is usable.
            try { message += "\n日志目录：" + AppPaths.LogDirectory; } catch { }
            DesktopCapture.ShowStartupError(message);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        int ocrIdx = Array.IndexOf(args, "--ocr-worker");
        if (ocrIdx >= 0)
        {
            if (ocrIdx + 2 >= args.Length) return 2;
            return STools.Features.Translation.PaddleOcr.RunWorker(args[ocrIdx + 1], args[ocrIdx + 2]);
        }

        Arguments = args;
        string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        string? explicitData = Arg("--data-dir");
        if (explicitData != null)
        {
            var fullData = Path.GetFullPath(explicitData);
            Environment.SetEnvironmentVariable("STOOLS_DATA_DIR", fullData);
            AppPaths.Configure(fullData);
        }

        if (Array.IndexOf(args, "--prepare-uninstall") >= 0)
            return PrepareUninstall(Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。"));

        if (Array.IndexOf(args, "--enable-startup") >= 0)
        {
            StartupRegistration.Set(true);
            return 0;
        }

        string? renderOut = Arg("--render-check");
        if ((renderOut ?? Arg("--e2e-check")) is string output)
        {
            // Both checks change tool preferences. Never run them against an existing profile.
            string folder = renderOut != null ? "_render_data" : "_e2e_data";
            string iso = Path.GetFullPath(Path.Combine(explicitData ?? output, folder, Guid.NewGuid().ToString("N")));
            Environment.SetEnvironmentVariable("STOOLS_DATA_DIR", iso);
            AppPaths.Configure(iso);
            return renderOut != null ? RenderCheckRunner.Run(output) : E2eCheckRunner.Run(output);
        }

        var instance = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.SettingsDirectory.ToUpperInvariant())))[..20];
        var pipeName = FileDropCommandPipe.PipeNameForSettings(AppPaths.SettingsDirectory);
        bool hasShellCmd = FileDropCommandPipe.TryParseCliCommand(args, out var shellCmd);

        using var singleInstanceSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SinE.STools.v3." + instance, out bool created);
        if (!created)
        {
            if (hasShellCmd && shellCmd != null)
            {
                return FileDropCommandPipe.TrySendToRunningHost(pipeName, shellCmd) ? 0 : 1;
            }
            singleInstanceSignal.Set();
            return 0;
        }
        if (hasShellCmd) InitialShellCommand = shellCmd;

        using var uninstallSignal = new EventWaitHandle(false, EventResetMode.ManualReset, UninstallSignalName(Environment.ProcessPath!), out _);
        _uninstallSignal = uninstallSignal;
        var wait = ThreadPool.RegisterWaitForSingleObject(singleInstanceSignal, (_, _) =>
        {
            var handler = _onShow;
            if (handler != null) handler();
            else Interlocked.Exchange(ref _pendingShow, 1);
        }, null, Timeout.Infinite, false);
        try
        {
            var dispatcher = NativeDispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new NativeSynchronizationContext(dispatcher));
            using var host = new AppHost();
            OnShow = () => dispatcher.BeginInvoke(() => host.ShowMain());
            RegisterUninstallExit(() => dispatcher.BeginInvoke(() =>
            {
                host.Tools.SaveSettings();
                host.Exit();
            }));
            host.Start();
            NativeDispatcher.Run();
            return 0;
        }
        finally
        {
            _uninstallWait?.Unregister(null);
            _uninstallSignal = null;
            wait.Unregister(null);
        }
    }
}
