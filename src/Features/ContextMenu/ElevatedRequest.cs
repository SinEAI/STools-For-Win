using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using STools.Contracts;

namespace STools.Features.ContextMenu;

// The caller owns the request. The elevated worker never opens a sibling error
// file or writes diagnostic logs under a directory controlled by the caller.
internal sealed class ElevatedRequest(string command, string folder, int maxBytes)
{
    private string DirectoryPath => Path.Combine(AppPaths.LocalDataDirectory, folder);

    internal async Task SendAsync(byte[] data, CancellationToken ct)
    {
        if (data.Length > maxBytes) throw new IOException("操作请求过大，未执行修改。");
        var worker = ContextMenuModule.ResolveWorkerExecutable()
            ?? throw new FileNotFoundException("找不到提权工作程序，请修复安装后重试。");
        string directory = DirectoryPath;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        bool created = false;
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await file.WriteAsync(data, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(worker)
            {
                ArgumentList = { command, path, Convert.ToHexString(SHA256.HashData(data)) },
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            }) ?? throw new IOException("未能启动提权操作组件。");
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                Logger.For("ElevatedRequest").Warn($"提权命令 {command} 返回错误码 {process.ExitCode}。");
                throw new IOException(DescribeFailure(process.ExitCode));
            }
        }
        finally
        {
            if (created) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal int RunElevated(string path, string digest, Action<byte[]> apply) =>
        Environment.IsPrivilegedProcess ? ReadAndApply(path, digest, apply) : 30;

    internal int ReadAndApply(string path, string digest, Action<byte[]> apply)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string directory = DirectoryPath;
            if (!string.Equals(Path.GetDirectoryName(full), directory, StringComparison.OrdinalIgnoreCase) ||
                !full.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(full), "N", out _) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return 30;

            byte[] bytes;
            using (var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long length = file.Length;
                if (length > maxBytes) return 30;
                bytes = new byte[(int)length];
                file.ReadExactly(bytes);
            }
            if (Convert.ToHexString(SHA256.HashData(bytes)) != digest) return 31;
            apply(bytes);
            return 0;
        }
        catch (Exception ex)
        {
            return ex switch
            {
                UnauthorizedAccessException or RegistryOperationException { IsAccessDenied: true } or
                    Win32Exception { NativeErrorCode: 5 } or COMException { ErrorCode: unchecked((int)0x80070005) } => 33,
                InvalidDataException or JsonException or ArgumentException => 34,
                InvalidOperationException => 35,
                FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException or
                    Win32Exception { NativeErrorCode: 2 or 3 or 1060 } => 37,
                TimeoutException => 38,
                IOException => 36,
                _ => 32
            };
        }
    }

    internal static string DescribeFailure(int code) => code switch
    {
        30 => "提权请求的账户、路径或大小不符合要求。请使用同一账户授权并重试。",
        31 => "提权请求内容已变化，已取消修改。请刷新后重试。",
        33 => "系统拒绝访问，请检查目标权限并刷新当前状态。",
        34 => "提权请求格式无效，请检查安装版本。",
        35 => "目标状态已变化或受到保护，请刷新列表并检查修改记录。",
        36 => "无法读写操作请求或备份，请检查数据目录的权限和剩余空间。",
        37 => "目标项、注册表键或文件已不存在，请刷新列表后再试。",
        38 => "提权操作超时，请稍后刷新状态并重试。",
        _ => $"提权操作未完成（错误代码 {code}），请刷新列表并检查修改记录。"
    };
}
