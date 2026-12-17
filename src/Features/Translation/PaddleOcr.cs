#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public static class PaddleOcr
{
    public const string Det = PaddleOcrPackageManager.DetFileName;
    public const string Rec = PaddleOcrPackageManager.RecFileName;
    public const string Cls = PaddleOcrPackageManager.ClsFileName;
    public const string Keys = PaddleOcrPackageManager.DictFileName;

    private const uint FrameMagic = 0x534F4352u; // "SOCR"
    private const int IdleMs = 180000;
    private const int MaxDimension = 16384;

    private static Process? proc;
    private static string? procDir;
    private static string? procOrt;
    private static PpOcrV5Engine? inProcessEngine;
    private static string? inProcessDir;
    private static string? inProcessOrt;
    private static Timer? idle;
    private static readonly object lk = new();
    private static readonly nint JobHandle = CreateKillOnCloseJob();

    /// <summary>仅用于单元测试指向隔离模型目录（生产环境恒为 null，使用 SinE 共享目录）。</summary>
    internal static string? TestDirectoryOverride { get; set; }

    /// <summary>仅用于单元测试覆盖 onnxruntime.dll 路径。</summary>
    internal static string? TestOrtDllOverride { get; set; }

    /// <summary>仅用于单元测试覆盖 --ocr-worker 宿主可执行文件路径。</summary>
    internal static string? WorkerExecutableOverride { get; set; }

    /// <summary>仅用于单元测试（testhost 环境下无 STools.exe 时允许进程内验证引擎）。</summary>
    internal static bool AllowInProcessInTests { get; set; }

    public static bool IsCompleteDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        return File.Exists(Path.Combine(dir, PaddleOcrPackageManager.ManifestFileName))
            && File.Exists(Path.Combine(dir, Det))
            && File.Exists(Path.Combine(dir, Rec))
            && File.Exists(Path.Combine(dir, Cls))
            && File.Exists(Path.Combine(dir, Keys));
    }

    public static string InstallDirectory =>
        TestDirectoryOverride ?? PaddleOcrPackageManager.DefaultSharedDirectory;

    public static string ActiveDirectory => PaddleOcrPackageManager.ResolveModelDirectory();

    public static string? ActiveOrtDllPath => PaddleOcrPackageManager.ResolveOrtDllPath(ActiveDirectory);

    public static bool Available => IsCompleteDirectory(ActiveDirectory) && ActiveOrtDllPath != null;

    // 框选时提前启动，用户拖框的时间里完成模型加载
    public static void Prewarm()
    {
        if (!Available) return;
        Task.Run(() =>
        {
            try
            {
                lock (lk)
                {
                    EnsureStarted();
                    ResetIdle();
                }
            }
            catch { }
        });
    }

    private static bool ShouldUseInProcess() =>
        AllowInProcessInTests && string.IsNullOrWhiteSpace(WorkerExecutableOverride);

    private static void EnsureStarted()
    {
        string dir = ActiveDirectory;
        if (!IsCompleteDirectory(dir))
            throw new FileNotFoundException("未找到完整的 PP-OCRv5 共享模型组件。", Path.Combine(dir, PaddleOcrPackageManager.ManifestFileName));

        string? ortDll = ActiveOrtDllPath;
        if (string.IsNullOrWhiteSpace(ortDll) || !File.Exists(ortDll))
            throw new FileNotFoundException("未找到 onnxruntime.dll 推理运行时。", Path.Combine(dir, PaddleOcrPackageManager.OrtDllFileName));

        if (ShouldUseInProcess())
        {
            if (inProcessEngine != null &&
                string.Equals(inProcessDir, dir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(inProcessOrt, ortDll, StringComparison.OrdinalIgnoreCase))
                return;

            Stop();
            inProcessEngine = new PpOcrV5Engine(dir, ortDll);
            inProcessDir = dir;
            inProcessOrt = ortDll;
            return;
        }

        if (proc != null && !proc.HasExited &&
            string.Equals(procDir, dir, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(procOrt, ortDll, StringComparison.OrdinalIgnoreCase))
            return;

        Stop();

        if (!PaddleOcrPackageManager.VerifyModelDirectory(dir, out var err) || !PaddleOcrPackageManager.VerifyOrtDll(ortDll))
            throw new InvalidDataException(err ?? "本地 PP-OCRv5 共享文件校验失败，请重新下载或修复安装。");

        string hostExe = !string.IsNullOrWhiteSpace(WorkerExecutableOverride)
            ? WorkerExecutableOverride
            : (Environment.ProcessPath ?? throw new InvalidOperationException("无法确定 STools 可执行文件路径。"));

        var psi = new ProcessStartInfo(hostExe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--ocr-worker");
        psi.ArgumentList.Add(dir);
        psi.ArgumentList.Add(ortDll);

        var started = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 PP-OCRv5 隔离子进程。");
        if (JobHandle != 0)
            _ = AssignProcessToJobObject(JobHandle, started.Handle);
        started.ErrorDataReceived += (_, _) => { };
        started.BeginErrorReadLine();

        try
        {
            var ready = Task.Run(() => ReadResponseFrame(started.StandardOutput.BaseStream, out _));
            bool ok = ready.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (!ok) throw new IOException("PP-OCRv5 隔离子进程提前退出。");
        }
        catch
        {
            try { if (!started.HasExited) started.Kill(); } catch { }
            started.Dispose();
            throw;
        }

        proc = started;
        procDir = dir;
        procOrt = ortDll;
    }

    private static void ResetIdle()
    {
        if (idle == null) idle = new Timer(_ => Stop(), null, IdleMs, Timeout.Infinite);
        else idle.Change(IdleMs, Timeout.Infinite);
    }

    public static void Stop()
    {
        lock (lk)
        {
            idle?.Change(Timeout.Infinite, Timeout.Infinite);
            var stopping = Interlocked.Exchange(ref proc, null);
            procDir = null;
            procOrt = null;
            try { if (stopping != null && !stopping.HasExited) stopping.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { stopping?.Dispose(); }

            inProcessEngine?.Dispose();
            inProcessEngine = null;
            inProcessDir = null;
            inProcessOrt = null;
        }
    }

    public static unsafe List<OLine> Recognize(NativeBitmap bmp)
    {
        var token = TranslationEnvironment.Cancellation;
        token.ThrowIfCancellationRequested();
        if (bmp == null || bmp.IsDisposed || bmp.Width <= 0 || bmp.Height <= 0)
            return [];

        int width = bmp.Width;
        int height = bmp.Height;
        int byteLen = checked(width * height * 4);
        byte[] bgra = new byte[byteLen];
        Marshal.Copy(bmp.Bits, bgra, 0, byteLen);

        lock (lk)
        {
            token.ThrowIfCancellationRequested();
            idle?.Change(Timeout.Infinite, Timeout.Infinite);
            EnsureStarted();

            if (inProcessEngine != null)
            {
                var directLines = inProcessEngine.RecognizeBgra(bgra, width, height);
                ResetIdle();
                return directLines;
            }

            var p = proc!;
            var exchange = Task.Run(() =>
            {
                WriteRequestFrame(p.StandardInput.BaseStream, width, height, bgra);
                if (!ReadResponseFrame(p.StandardOutput.BaseStream, out byte[] payload))
                    throw new IOException("PP-OCRv5 子进程意外退出。");
                return DecodeLinesPayload(payload);
            });

            List<OLine> lines;
            try
            {
                lines = exchange.WaitAsync(TimeSpan.FromSeconds(30), token).GetAwaiter().GetResult();
            }
            catch
            {
                Stop();
                throw;
            }
            ResetIdle();
            return lines;
        }
    }

    /// <summary>
    /// L3 cold-worker entry point invoked via <c>STools.exe --ocr-worker &lt;modelDir&gt; &lt;ortDllPath&gt;</c>.
    /// Communicates over binary framed stdin/stdout and exits cleanly on stdin EOF.
    /// </summary>
    public static int RunWorker(string modelDir, string ortDllPath)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        return RunWorkerStreams(modelDir, ortDllPath, input, output);
    }

    internal static int RunWorkerStreams(string modelDir, string ortDllPath, Stream input, Stream output)
    {
        PpOcrV5Engine engine;
        try
        {
            engine = new PpOcrV5Engine(modelDir, ortDllPath);
        }
        catch (Exception ex)
        {
            WriteErrorFrame(output, ex.Message);
            return 2;
        }

        using (engine)
        {
            WriteOkFrame(output, ReadOnlySpan<byte>.Empty);
            while (TryReadRequestFrame(input, out int width, out int height, out byte[] bgra))
            {
                try
                {
                    var lines = engine.RecognizeBgra(bgra, width, height);
                    byte[] payload = EncodeLinesPayload(lines);
                    WriteOkFrame(output, payload);
                }
                catch (Exception ex)
                {
                    WriteErrorFrame(output, ex.Message);
                }
            }
        }
        return 0;
    }

    // ─── Binary Pipe Framing (Zero JSON/PNG/Base64 Overhead) ───

    internal static void WriteRequestFrame(Stream stream, int width, int height, byte[] bgra)
    {
        byte[] header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), FrameMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), bgra.Length);
        stream.Write(header, 0, header.Length);
        stream.Write(bgra, 0, bgra.Length);
        stream.Flush();
    }

    internal static bool TryReadRequestFrame(Stream stream, out int width, out int height, out byte[] bgra)
    {
        width = 0;
        height = 0;
        bgra = [];

        byte[] header = new byte[16];
        int firstRead = ReadAtLeastOrEof(stream, header, header.Length);
        if (firstRead == 0) return false;
        if (firstRead < header.Length) throw new EndOfStreamException("OCR 请求头被截断。");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != FrameMagic) throw new InvalidDataException("OCR 请求帧魔数无效。");

        width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
        int byteLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12, 4));
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension ||
            (long)width * height * 4 != byteLen)
            throw new InvalidDataException("OCR 请求图像尺寸无效。");

        bgra = new byte[byteLen];
        int bodyRead = ReadAtLeastOrEof(stream, bgra, byteLen);
        if (bodyRead < byteLen) throw new EndOfStreamException("OCR 图像数据被截断。");
        return true;
    }

    private static void WriteOkFrame(Stream stream, ReadOnlySpan<byte> payload)
    {
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), FrameMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), payload.Length);
        stream.Write(header, 0, header.Length);
        if (!payload.IsEmpty) stream.Write(payload);
        stream.Flush();
    }

    private static void WriteErrorFrame(Stream stream, string message)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(message ?? "PP-OCRv5 识别失败。");
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), FrameMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), utf8.Length);
        stream.Write(header, 0, header.Length);
        stream.Write(utf8, 0, utf8.Length);
        stream.Flush();
    }

    internal static bool ReadResponseFrame(Stream stream, out byte[] payload)
    {
        payload = [];
        byte[] header = new byte[12];
        int n = ReadAtLeastOrEof(stream, header, header.Length);
        if (n == 0) return false;
        if (n < header.Length) throw new EndOfStreamException("OCR 响应头被截断。");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != FrameMagic) throw new InvalidDataException("OCR 响应帧魔数无效。");

        int status = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
        if (len < 0 || len > 64 * 1024 * 1024)
            throw new InvalidDataException("OCR 响应负载长度异常。");

        payload = len == 0 ? [] : new byte[len];
        if (len > 0 && ReadAtLeastOrEof(stream, payload, len) < len)
            throw new EndOfStreamException("OCR 响应负载被截断。");

        if (status != 0)
            throw new InvalidOperationException(len > 0 ? Encoding.UTF8.GetString(payload) : "PP-OCRv5 子进程返回错误。");
        return true;
    }

    internal static byte[] EncodeLinesPayload(List<OLine> lines)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), lines.Count);
        ms.Write(buf, 0, 4);
        foreach (var line in lines)
        {
            var box = line.Box.IsEmpty ? line.R : line.Box;
            byte[] utf8 = Encoding.UTF8.GetBytes(line.Text ?? "");
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(0, 4), box.Left);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(4, 4), box.Top);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8, 4), box.Right);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12, 4), box.Bottom);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), utf8.Length);
            ms.Write(buf, 0, 20);
            ms.Write(utf8, 0, utf8.Length);
        }
        return ms.ToArray();
    }

    internal static List<OLine> DecodeLinesPayload(byte[] payload)
    {
        if (payload.Length < 4) return [];
        int count = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        if (count <= 0) return [];

        var lines = new List<OLine>(Math.Min(count, 4096));
        int pos = 4;
        for (int i = 0; i < count && pos + 20 <= payload.Length; i++)
        {
            float l = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(pos, 4));
            float t = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(pos + 4, 4));
            float r = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(pos + 8, 4));
            float b = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(pos + 12, 4));
            int textLen = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(pos + 16, 4));
            pos += 20;
            if (textLen < 0 || pos + textLen > payload.Length) break;
            string text = Encoding.UTF8.GetString(payload, pos, textLen);
            pos += textLen;

            float h = b - t;
            float shrink = h * PpOcrV5Engine.BoxShrink;
            lines.Add(new OLine
            {
                R = new RectangleF(l, t + shrink / 2f, r - l, h - shrink),
                Box = new RectangleF(l, t, r - l, h),
                Text = text
            });
        }
        return lines;
    }

    private static int ReadAtLeastOrEof(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static nint CreateKillOnCloseJob()
    {
        nint job = CreateJobObjectW(0, null);
        if (job == 0) return 0;
        var info = new JobObjectExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref info, (uint)size))
        {
            CloseHandle(job);
            return 0;
        }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(nint hJob, int infoClass, ref JobObjectExtendedLimitInformation lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint hObject);
}
