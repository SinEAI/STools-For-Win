#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace STools.Features.Translation;

/// <summary>
/// Zero-dependency NativeAOT wrapper around ONNX Runtime's frozen C API vtable (OrtApi).
/// Dynamically loads a SHA-256 verified onnxruntime.dll at runtime without NuGet projections.
/// </summary>
internal static unsafe class OnnxRuntimeNative
{
    private const uint OrtApiVersion = 17; // Frozen first 105 slots shared across ORT 1.17–1.22+
    private const int OrtLoggingLevelError = 3;
    private const int OrtEnableAll = 99;
    private const int OnnxTensorElementFloat = 1;
    private const int OrtArenaAllocator = 1;
    private const int OrtMemTypeDefault = 0;

    private static readonly object InitLock = new();
    private static nint _libHandle;
    private static string? _loadedPath;
    private static nint* _api;
    private static nint _env;
    private static nint _cpuMemInfo;
    private static nint _defaultAllocator;

    public static void EnsureInitialized(string ortDllPath)
    {
        if (_env != 0) return;
        lock (InitLock)
        {
            if (_env != 0) return;

            nint handle = NativeLibrary.Load(ortDllPath);
            nint export = NativeLibrary.GetExport(handle, "OrtGetApiBase");
            var getApiBase = (delegate* unmanaged[Stdcall]<nint>)export;
            nint apiBasePtr = getApiBase();
            if (apiBasePtr == 0)
                throw new InvalidOperationException("ONNX Runtime OrtGetApiBase 返回空指针。");

            nint* apiBase = (nint*)apiBasePtr;
            var getApi = (delegate* unmanaged[Stdcall]<uint, nint>)apiBase[0];
            nint apiPtr = getApi(OrtApiVersion);
            if (apiPtr == 0)
                throw new InvalidOperationException($"ONNX Runtime 不支持 API 版本 {OrtApiVersion}。");

            _libHandle = handle;
            _loadedPath = ortDllPath;
            _api = (nint*)apiPtr;

            byte[] logId = "stools-ppocrv5\0"u8.ToArray();
            nint env = 0;
            fixed (byte* logPtr = logId)
            {
                var createEnv = (delegate* unmanaged[Stdcall]<int, byte*, nint*, nint>)_api[3];
                CheckStatus(createEnv(OrtLoggingLevelError, logPtr, &env));
            }

            nint memInfo = 0;
            var createCpuMemInfo = (delegate* unmanaged[Stdcall]<int, int, nint*, nint>)_api[69];
            CheckStatus(createCpuMemInfo(OrtArenaAllocator, OrtMemTypeDefault, &memInfo));

            nint allocator = 0;
            var getDefaultAllocator = (delegate* unmanaged[Stdcall]<nint*, nint>)_api[78];
            CheckStatus(getDefaultAllocator(&allocator));

            _cpuMemInfo = memInfo;
            _defaultAllocator = allocator;
            _env = env;
        }
    }

    public static OrtSessionHandle CreateCpuSession(string modelPath, int intraThreads)
    {
        if (_env == 0 || _api == null)
            throw new InvalidOperationException("ONNX Runtime 尚未初始化。");

        nint options = 0;
        nint session = 0;
        try
        {
            var createOptions = (delegate* unmanaged[Stdcall]<nint*, nint>)_api[10];
            CheckStatus(createOptions(&options));

            var setGraphOpt = (delegate* unmanaged[Stdcall]<nint, int, nint>)_api[23];
            CheckStatus(setGraphOpt(options, OrtEnableAll));

            var setIntra = (delegate* unmanaged[Stdcall]<nint, int, nint>)_api[24];
            CheckStatus(setIntra(options, Math.Clamp(intraThreads, 1, 8)));

            var createSession = (delegate* unmanaged[Stdcall]<nint, char*, nint, nint*, nint>)_api[7];
            fixed (char* pathPtr = modelPath)
            {
                CheckStatus(createSession(_env, pathPtr, options, &session));
            }

            byte[] inputName = GetSessionIoName(session, isInput: true);
            byte[] outputName = GetSessionIoName(session, isInput: false);
            return new OrtSessionHandle(session, inputName, outputName);
        }
        catch
        {
            if (session != 0) ReleaseSession(session);
            throw;
        }
        finally
        {
            if (options != 0) ReleaseSessionOptions(options);
        }
    }

    private static byte[] GetSessionIoName(nint session, bool isInput)
    {
        byte* namePtr = null;
        try
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, nuint, nint, byte**, nint>)_api[isInput ? 36 : 37];
            CheckStatus(fn(session, 0, _defaultAllocator, &namePtr));
            if (namePtr == null)
                return isInput ? "x\0"u8.ToArray() : "fetch_name_0\0"u8.ToArray();

            int len = 0;
            while (namePtr[len] != 0) len++;
            byte[] copy = new byte[len + 1];
            Marshal.Copy((nint)namePtr, copy, 0, len);
            copy[len] = 0;
            return copy;
        }
        finally
        {
            if (namePtr != null)
            {
                var allocFree = (delegate* unmanaged[Stdcall]<nint, void*, nint>)_api[76];
                nint st = allocFree(_defaultAllocator, namePtr);
                if (st != 0) ReleaseStatus(st);
            }
        }
    }

    internal static float[] RunFloatTensor(
        nint session,
        byte[] inputNameUtf8,
        byte[] outputNameUtf8,
        float[] inputData,
        ReadOnlySpan<long> inputShape,
        out long[] outputShape)
    {
        nint inputTensor = 0;
        nint outputTensor = 0;
        nint shapeInfo = 0;
        try
        {
            fixed (float* dataPtr = inputData)
            fixed (long* shapePtr = inputShape)
            fixed (byte* inNamePtr = inputNameUtf8)
            fixed (byte* outNamePtr = outputNameUtf8)
            {
                var createTensor = (delegate* unmanaged[Stdcall]<nint, void*, nuint, long*, nuint, int, nint*, nint>)_api[49];
                nuint dataBytes = checked((nuint)inputData.Length * sizeof(float));
                CheckStatus(createTensor(_cpuMemInfo, dataPtr, dataBytes, shapePtr, (nuint)inputShape.Length, OnnxTensorElementFloat, &inputTensor));

                byte* inName = inNamePtr;
                byte* outName = outNamePtr;
                nint inVal = inputTensor;
                nint outVal = 0;

                var run = (delegate* unmanaged[Stdcall]<nint, nint, byte**, nint*, nuint, byte**, nuint, nint*, nint>)_api[9];
                CheckStatus(run(session, 0, &inName, &inVal, 1, &outName, 1, &outVal));
                outputTensor = outVal;
            }

            if (outputTensor == 0)
                throw new InvalidOperationException("ONNX Runtime 推理未返回输出张量。");

            var getShapeInfo = (delegate* unmanaged[Stdcall]<nint, nint*, nint>)_api[65];
            CheckStatus(getShapeInfo(outputTensor, &shapeInfo));

            nuint dimCount = 0;
            var getDimCount = (delegate* unmanaged[Stdcall]<nint, nuint*, nint>)_api[61];
            CheckStatus(getDimCount(shapeInfo, &dimCount));

            outputShape = new long[(int)dimCount];
            if (dimCount > 0)
            {
                fixed (long* dimsPtr = outputShape)
                {
                    var getDims = (delegate* unmanaged[Stdcall]<nint, long*, nuint, nint>)_api[62];
                    CheckStatus(getDims(shapeInfo, dimsPtr, dimCount));
                }
            }

            long elemCount = 1;
            foreach (long d in outputShape)
            {
                if (d < 0) throw new InvalidOperationException("ONNX Runtime 返回了负维度。");
                elemCount = checked(elemCount * d);
            }

            var result = new float[(int)elemCount];
            if (elemCount > 0)
            {
                void* outDataPtr = null;
                var getData = (delegate* unmanaged[Stdcall]<nint, void**, nint>)_api[51];
                CheckStatus(getData(outputTensor, &outDataPtr));
                if (outDataPtr == null)
                    throw new InvalidOperationException("ONNX Runtime 输出数据指针为空。");
                new ReadOnlySpan<float>(outDataPtr, (int)elemCount).CopyTo(result);
            }
            return result;
        }
        finally
        {
            if (shapeInfo != 0) ReleaseTensorTypeAndShapeInfo(shapeInfo);
            if (outputTensor != 0) ReleaseValue(outputTensor);
            if (inputTensor != 0) ReleaseValue(inputTensor);
        }
    }

    internal static void ReleaseSession(nint session)
    {
        if (session == 0 || _api == null) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, void>)_api[95];
        fn(session);
    }

    private static void ReleaseSessionOptions(nint options)
    {
        if (options == 0 || _api == null) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, void>)_api[100];
        fn(options);
    }

    private static void ReleaseValue(nint value)
    {
        if (value == 0 || _api == null) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, void>)_api[96];
        fn(value);
    }

    private static void ReleaseTensorTypeAndShapeInfo(nint info)
    {
        if (info == 0 || _api == null) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, void>)_api[99];
        fn(info);
    }

    private static void ReleaseStatus(nint status)
    {
        if (status == 0 || _api == null) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, void>)_api[93];
        fn(status);
    }

    private static void CheckStatus(nint status)
    {
        if (status == 0) return;
        try
        {
            var getMsg = (delegate* unmanaged[Stdcall]<nint, byte*>)_api[2];
            byte* msgPtr = getMsg(status);
            string msg = msgPtr != null ? Marshal.PtrToStringUTF8((nint)msgPtr) ?? "ONNX Runtime 未知错误" : "ONNX Runtime 未知错误";
            throw new InvalidOperationException("ONNX Runtime 错误：" + msg);
        }
        finally
        {
            ReleaseStatus(status);
        }
    }

    internal sealed class OrtSessionHandle : IDisposable
    {
        private nint _session;
        private readonly byte[] _inputName;
        private readonly byte[] _outputName;
        private readonly object _gate = new();

        public OrtSessionHandle(nint session, byte[] inputName, byte[] outputName)
        {
            _session = session;
            _inputName = inputName;
            _outputName = outputName;
        }

        public float[] RunFloatTensor(float[] inputData, ReadOnlySpan<long> inputShape, out long[] outputShape)
        {
            lock (_gate)
            {
                if (_session == 0) throw new ObjectDisposedException(nameof(OrtSessionHandle));
                return OnnxRuntimeNative.RunFloatTensor(_session, _inputName, _outputName, inputData, inputShape, out outputShape);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_session != 0)
                {
                    ReleaseSession(_session);
                    _session = 0;
                }
            }
        }
    }
}
