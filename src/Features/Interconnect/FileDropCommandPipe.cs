using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;

namespace STools.Features.Interconnect;

public sealed record ShellCommandMessage(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("path")] string Path);

/// <summary>
/// 当前用户专属 Named Pipe IPC 与资源管理器多选文件防抖合包器：
/// Windows 资源管理器多选文件点击右键菜单时会并发拉起多个短生命周期 CLI 进程，
/// 各进程在 WinUI 启动前通过此管道将路径瞬间投递给常驻主进程，并在 220ms 窗口内合并为一次整包直连发送。
/// </summary>
public sealed class FileDropCommandPipe : IDisposable
{
    public const string ActionSend = "filedrop_send";
    public const string ActionPick = "filedrop_pick";
    private const int MaxPayloadBytes = 64 * 1024;

    private readonly string _pipeName;
    private readonly Action<string, string, IReadOnlyList<string>> _onBatchReady;
    private readonly int _debounceMs;
    private readonly int _maxBatchWaitMs;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _batchLock = new();
    private readonly Dictionary<(string Action, string PeerId), PendingBatch> _batches = new();
    private bool _disposed;

    public FileDropCommandPipe(
        string pipeName,
        Action<string, string, IReadOnlyList<string>> onBatchReady,
        int debounceMs = 220,
        int maxBatchWaitMs = 900)
    {
        _pipeName = pipeName;
        _onBatchReady = onBatchReady;
        _debounceMs = debounceMs;
        _maxBatchWaitMs = maxBatchWaitMs;
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public static string PipeNameForSettings(string settingsDirectory)
    {
        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(settingsDirectory).ToUpperInvariant())))[..20];
        return "SinE.STools.Cmd.v1." + hash;
    }

    public static bool TryParseCliCommand(string[] args, out ShellCommandMessage? command)
    {
        command = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--filedrop-send" && i + 2 < args.Length)
            {
                command = new ShellCommandMessage(ActionSend, args[i + 1], args[i + 2]);
                return true;
            }
            if (args[i] == "--filedrop-send-pick" && i + 1 < args.Length)
            {
                command = new ShellCommandMessage(ActionPick, "", args[i + 1]);
                return true;
            }
        }
        return false;
    }

    public static bool TrySendToRunningHost(string pipeName, ShellCommandMessage message, int totalTimeoutMs = 8000)
    {
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, InterconnectWireJson.Default.ShellCommandMessage) + "\n");
        var deadline = Environment.TickCount64 + Math.Max(150, totalTimeoutMs);
        while (true)
        {
            int remaining = (int)Math.Max(50, deadline - Environment.TickCount64);
            int attemptTimeout = Math.Min(250, remaining);
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(attemptTimeout);
                client.Write(payload, 0, payload.Length);
                client.Flush();
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(50);
        }
    }

    public void Enqueue(ShellCommandMessage message)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message.Path)) return;
        string normalizedPath;
        try { normalizedPath = Path.GetFullPath(message.Path.Trim().Trim('"')); }
        catch { return; }

        var key = (message.Action ?? ActionPick, message.PeerId ?? "");
        lock (_batchLock)
        {
            if (!_batches.TryGetValue(key, out var batch))
            {
                batch = new PendingBatch(Environment.TickCount64);
                batch.Timer = new Timer(_ => FlushBatch(key), null, _debounceMs, Timeout.Infinite);
                _batches[key] = batch;
            }
            if (batch.Seen.Add(normalizedPath))
                batch.Paths.Add(normalizedPath);

            long elapsed = Environment.TickCount64 - batch.FirstTick;
            int nextDelay = elapsed >= _maxBatchWaitMs ? 10 : Math.Min(_debounceMs, (int)(_maxBatchWaitMs - elapsed));
            batch.Timer?.Change(nextDelay, Timeout.Infinite);
        }
    }

    private void FlushBatch((string Action, string PeerId) key)
    {
        string[] paths;
        lock (_batchLock)
        {
            if (!_batches.Remove(key, out var batch)) return;
            batch.Timer?.Dispose();
            paths = batch.Paths.ToArray();
        }
        if (paths.Length == 0 || _disposed) return;
        try { _onBatchReady(key.Action, key.PeerId, paths); }
        catch (Exception ex) { Logger.For("Interconnect").Warn("处理右键投送批次失败：" + ex.Message); }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => ReadClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                Logger.For("Interconnect").Warn("右键命令管道监听异常：" + ex.Message);
                try { await Task.Delay(250, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ReadClientAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        await using (stream)
        {
            try
            {
                using var ms = new MemoryStream();
                var buf = new byte[4096];
                while (ms.Length < MaxPayloadBytes)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, MaxPayloadBytes - (int)ms.Length)), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
                }
                var line = Encoding.UTF8.GetString(ms.ToArray()).Trim();
                if (line.Length == 0) return;
                var msg = JsonSerializer.Deserialize(line, InterconnectWireJson.Default.ShellCommandMessage);
                if (msg != null) Enqueue(msg);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.For("Interconnect").Warn("读取右键投送命令失败：" + ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        lock (_batchLock)
        {
            foreach (var b in _batches.Values) b.Timer?.Dispose();
            _batches.Clear();
        }
        _cts.Dispose();
    }

    private sealed class PendingBatch(long firstTick)
    {
        public long FirstTick { get; } = firstTick;
        public HashSet<string> Seen { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Paths { get; } = [];
        public Timer? Timer { get; set; }
    }
}
