using System.Text.Json;
using Microsoft.Win32;

namespace STools.Features.ContextMenu;

public enum SystemOpKind
{
    ToggleStartupApproved = 1,
    ToggleScheduledTask = 2,
    ToggleServiceStartType = 3,
    TerminateProcess = 4
}

public sealed record SystemOpRequest(
    SystemOpKind Kind,
    string Target,
    string ValueName = "",
    bool Enable = false,
    int ProcessId = 0,
    long ProcessStartTimeFileTime = 0,
    string? BackupDirectory = null);

/// <summary>
/// 严格白名单单次 UAC 提权执行器（SHA-256 校验请求载荷），仅允许执行受控的本机管理操作：
/// HKLM/公共启动项 StartupApproved 切换、第三方计划任务启停、第三方应用服务自动/手动切换、提权进程结束。
/// </summary>
public static class SystemOperations
{
    private static readonly HashSet<string> AllowedHklmApprovedSubKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"
    };

    private static readonly ElevatedRequest Transport = new("--system-operation", "PendingSystemOperations", 1024 * 1024);

    public static async Task ExecuteElevatedAsync(SystemOpRequest request, CancellationToken ct = default)
    {
        ValidateRequest(request);
        var data = JsonSerializer.SerializeToUtf8Bytes(request, MenuJson.Default.SystemOpRequest);
        await Transport.SendAsync(data, ct).ConfigureAwait(false);
    }

    public static int RunElevated(string path, string digest) => Transport.RunElevated(path, digest, data =>
    {
        var request = JsonSerializer.Deserialize(data, MenuJson.Default.SystemOpRequest) ?? throw new InvalidDataException("请求格式无效。");
        ValidateRequest(request);

        switch (request.Kind)
        {
            case SystemOpKind.ToggleStartupApproved:
                StartupInspector.WriteStartupApproved(Registry.LocalMachine, request.Target, request.ValueName, request.Enable);
                break;

            case SystemOpKind.ToggleScheduledTask:
                StartupInspector.SetScheduledTaskEnabledCore(request.Target, request.Enable);
                break;

            case SystemOpKind.ToggleServiceStartType:
                StartupInspector.SetServiceAutoStartCore(request.Target, request.Enable);
                break;

            case SystemOpKind.TerminateProcess:
                FileLocksmith.TerminateProcessElevatedCore(request.ProcessId, request.ProcessStartTimeFileTime);
                break;

            default:
                throw new InvalidOperationException("不支持的系统操作类型。");
        }
    });

    internal static void ValidateRequest(SystemOpRequest request)
    {
        switch (request.Kind)
        {
            case SystemOpKind.ToggleStartupApproved:
                if (!AllowedHklmApprovedSubKeys.Contains(request.Target) ||
                    string.IsNullOrWhiteSpace(request.ValueName) ||
                    request.ValueName.Length > 512 ||
                    request.ValueName.Contains('\0'))
                    throw new InvalidOperationException("不支持的启动项注册表路径。");
                break;

            case SystemOpKind.ToggleScheduledTask:
                if (string.IsNullOrWhiteSpace(request.Target) ||
                    !request.Target.StartsWith('\\') ||
                    request.Target.Contains("..", StringComparison.Ordinal) ||
                    request.Target.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("仅允许管理非系统核心的计划任务。");
                break;

            case SystemOpKind.ToggleServiceStartType:
                if (string.IsNullOrWhiteSpace(request.Target) ||
                    request.Target.Length > 256 ||
                    request.Target.IndexOfAny(['\\', '/', '\0']) >= 0)
                    throw new InvalidOperationException("服务名称无效。");
                break;

            case SystemOpKind.TerminateProcess:
                if (request.ProcessId <= 4)
                    throw new InvalidOperationException("不能结束系统核心进程。");
                if (request.ProcessStartTimeFileTime == 0)
                    throw new InvalidOperationException("结束进程必须带上启动时间，请重新扫描后再试。");
                break;

            default:
                throw new InvalidOperationException("未知的系统操作类型。");
        }
    }
}
