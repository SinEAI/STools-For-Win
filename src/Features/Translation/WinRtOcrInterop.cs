#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using STools.Platform.Windows;

namespace STools.Features.Translation;

/// <summary>
/// Zero-dependency NativeAOT WinRT ABI interop for <c>Windows.Media.Ocr.OcrEngine</c> and <c>SoftwareBitmap</c>.
/// Eliminates the 52.75 MB <c>Microsoft.Windows.SDK.NET.dll</c> projection while keeping identical system OCR behavior.
/// </summary>
internal static unsafe class WinRtOcrInterop
{
    private static readonly Guid IidOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IidLanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
    private static readonly Guid IidSoftwareBitmapFactory = new("c99feb69-2d62-4d47-a6b3-4fdb6a07fdf8");
    private static readonly Guid IidMemoryBuffer = new("fbc4dd2a-245b-11e4-af98-689423260cf8");
    private static readonly Guid IidMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
    private static readonly Guid IidClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IidAsyncCompletedOcrResult = new("989c1371-444a-5e7e-b197-9eaaf9d2829a");
    private static readonly Guid IidAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly Guid IidUnknown = new("00000000-0000-0000-c000-000000000046");

    private const int BitmapPixelFormatBgra8 = 87;
    private const int BitmapAlphaModePremultiplied = 0;
    private const int BitmapBufferAccessModeWrite = 1;

    internal readonly record struct RawOcrWord(RectangleF Bounds, string Text);
    internal readonly record struct RawOcrLine(List<RawOcrWord> Words);

    public static uint GetMaxImageDimension()
    {
        using var ro = EnterWinRt();
        nint statics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics);
        if (statics == 0) return 4096;
        try
        {
            uint maxDim = 0;
            // IOcrEngineStatics::get_MaxImageDimension [6]
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(statics, 6))(statics, &maxDim);
            return hr >= 0 && maxDim > 0 ? maxDim : 4096u;
        }
        finally
        {
            Release(statics);
        }
    }

    public static nint TryCreateEngine(string? languageTag)
    {
        using var ro = EnterWinRt();
        nint statics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics);
        if (statics == 0) return 0;
        nint langFactory = 0, langObj = 0, hTag = 0;
        try
        {
            if (string.IsNullOrEmpty(languageTag))
            {
                nint profileEngine = 0;
                // IOcrEngineStatics::TryCreateFromUserProfileLanguages [10]
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(statics, 10))(statics, &profileEngine);
                return hr >= 0 ? profileEngine : 0;
            }

            langFactory = GetActivationFactory("Windows.Globalization.Language", IidLanguageFactory);
            if (langFactory == 0) return 0;

            hTag = CreateHString(languageTag);
            if (hTag == 0) return 0;

            // ILanguageFactory::CreateLanguage [6]
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(langFactory, 6))(langFactory, hTag, &langObj) < 0 || langObj == 0)
                return 0;

            byte supported = 0;
            // IOcrEngineStatics::IsLanguageSupported [8]
            if (((delegate* unmanaged[Stdcall]<nint, nint, byte*, int>)Vtbl(statics, 8))(statics, langObj, &supported) < 0 || supported == 0)
                return 0;

            nint engine = 0;
            // IOcrEngineStatics::TryCreateFromLanguage [9]
            int hrCreate = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(statics, 9))(statics, langObj, &engine);
            return hrCreate >= 0 ? engine : 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            DeleteHString(hTag);
            Release(langObj);
            Release(langFactory);
            Release(statics);
        }
    }

    public static List<RawOcrLine> Recognize(nint engine, NativeBitmap bitmap, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (engine == 0) throw new InvalidOperationException("系统 OCR 引擎未初始化。");
        using var ro = EnterWinRt();

        nint softwareBitmap = CreateSoftwareBitmap(bitmap);
        nint asyncOp = 0, ocrResult = 0;
        try
        {
            // IOcrEngine::RecognizeAsync [6]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(engine, 6))(engine, softwareBitmap, &asyncOp);
            if (hr < 0 || asyncOp == 0)
                throw new InvalidOperationException($"启动系统 OCR 异步识别失败 (0x{hr:X8})。");

            ocrResult = WaitForOcrResult(asyncOp, timeout, cancellationToken);
            return ExtractRawLines(ocrResult);
        }
        finally
        {
            Release(ocrResult);
            CloseAndRelease(asyncOp);
            CloseAndRelease(softwareBitmap);
        }
    }

    private static nint CreateSoftwareBitmap(NativeBitmap src)
    {
        nint factory = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapFactory);
        if (factory == 0) throw new InvalidOperationException("无法激活系统 SoftwareBitmap 工厂。");

        nint sb = 0, bmpBuffer = 0, memBuffer = 0, memRef = 0, byteAccess = 0;
        try
        {
            // ISoftwareBitmapFactory::CreateWithAlpha [7]
            int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, nint*, int>)Vtbl(factory, 7))(
                factory, BitmapPixelFormatBgra8, src.Width, src.Height, BitmapAlphaModePremultiplied, &sb);
            if (hr < 0 || sb == 0)
                throw new InvalidOperationException($"无法分配 SoftwareBitmap (0x{hr:X8})。");

            // ISoftwareBitmap::LockBuffer [15]
            hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Vtbl(sb, 15))(sb, BitmapBufferAccessModeWrite, &bmpBuffer);
            if (hr < 0 || bmpBuffer == 0)
                throw new InvalidOperationException($"无法锁定 SoftwareBitmap 像素缓冲区 (0x{hr:X8})。");

            BitmapPlaneDescription plane = default;
            // IBitmapBuffer::GetPlaneDescription [7]
            hr = ((delegate* unmanaged[Stdcall]<nint, int, BitmapPlaneDescription*, int>)Vtbl(bmpBuffer, 7))(bmpBuffer, 0, &plane);
            if (hr < 0)
                throw new InvalidOperationException($"无法读取 SoftwareBitmap 平面描述 (0x{hr:X8})。");

            memBuffer = QueryInterface(bmpBuffer, IidMemoryBuffer);
            if (memBuffer == 0) throw new InvalidOperationException("无法获取 IMemoryBuffer。");

            // IMemoryBuffer::CreateReference [6]
            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(memBuffer, 6))(memBuffer, &memRef);
            if (hr < 0 || memRef == 0)
                throw new InvalidOperationException($"无法创建 IMemoryBufferReference (0x{hr:X8})。");

            byteAccess = QueryInterface(memRef, IidMemoryBufferByteAccess);
            if (byteAccess == 0) throw new InvalidOperationException("无法获取 IMemoryBufferByteAccess。");

            byte* dstBase = null;
            uint capacity = 0;
            // IMemoryBufferByteAccess::GetBuffer [3]
            hr = ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)Vtbl(byteAccess, 3))(byteAccess, &dstBase, &capacity);
            if (hr < 0 || dstBase == null)
                throw new InvalidOperationException($"无法映射 SoftwareBitmap 字节指针 (0x{hr:X8})。");

            long rowBytes = (long)src.Width * 4;
            for (int y = 0; y < src.Height; y++)
            {
                byte* sRow = (byte*)src.Bits + (long)y * src.Stride;
                byte* dRow = dstBase + plane.StartIndex + (long)y * plane.Stride;
                Buffer.MemoryCopy(sRow, dRow, rowBytes, rowBytes);
            }

            nint result = sb;
            sb = 0;
            return result;
        }
        finally
        {
            Release(byteAccess);
            CloseAndRelease(memRef);
            Release(memBuffer);
            CloseAndRelease(bmpBuffer);
            CloseAndRelease(sb);
            Release(factory);
        }
    }

    private static nint WaitForOcrResult(nint typedOp, TimeSpan timeout, CancellationToken externalCt)
    {
        // RecognizeAsync already returns IAsyncOperation<OcrResult>. Its caller owns the reference.

        using var done = new ManualResetEventSlim(false);
        nint handler = AsyncCompletedCallback.Create(done);
        try
        {
            // IAsyncOperation<OcrResult>::put_Completed [6]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(typedOp, 6))(typedOp, handler);
            if (hr < 0)
                throw new InvalidOperationException($"挂接系统 OCR 完成回调失败 (0x{hr:X8})。");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            cts.CancelAfter(timeout);
            try
            {
                done.Wait(cts.Token);
            }
            catch (OperationCanceledException)
            {
                CancelAsyncOp(typedOp);
                throw;
            }

            // Check IAsyncInfo::get_Status [7] & get_ErrorCode [8]
            nint asyncInfo = QueryInterface(typedOp, IidAsyncInfo);
            if (asyncInfo != 0)
            {
                try
                {
                    int status = 0;
                    _ = ((delegate* unmanaged[Stdcall]<nint, int*, int>)Vtbl(asyncInfo, 7))(asyncInfo, &status);
                    if (status == 2 /* Canceled */) throw new OperationCanceledException();
                    if (status == 3 /* Error */)
                    {
                        int errHr = -1;
                        _ = ((delegate* unmanaged[Stdcall]<nint, int*, int>)Vtbl(asyncInfo, 8))(asyncInfo, &errHr);
                        Marshal.ThrowExceptionForHR(errHr);
                    }
                }
                finally { Release(asyncInfo); }
            }

            nint result = 0;
            // IAsyncOperation<OcrResult>::GetResults [8]
            int hrRes = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(typedOp, 8))(typedOp, &result);
            if (hrRes < 0 || result == 0)
                throw new InvalidOperationException($"获取系统 OCR 识别结果失败 (0x{hrRes:X8})。");
            return result;
        }
        finally
        {
            Release(handler);
        }
    }

    private static List<RawOcrLine> ExtractRawLines(nint ocrResult)
    {
        var output = new List<RawOcrLine>();
        nint linesView = 0;
        try
        {
            // IOcrResult::get_Lines [6]
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(ocrResult, 6))(ocrResult, &linesView) < 0 || linesView == 0)
                return output;

            uint lineCount = 0;
            // IVectorView<OcrLine>::get_Size [7]
            if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(linesView, 7))(linesView, &lineCount) < 0 || lineCount == 0)
                return output;

            for (uint i = 0; i < lineCount; i++)
            {
                nint linePtr = 0, wordsView = 0;
                try
                {
                    // IVectorView<OcrLine>::GetAt [6]
                    if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(linesView, 6))(linesView, i, &linePtr) < 0 || linePtr == 0)
                        continue;

                    // IOcrLine::get_Words [6]
                    if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(linePtr, 6))(linePtr, &wordsView) < 0 || wordsView == 0)
                        continue;

                    uint wordCount = 0;
                    if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(wordsView, 7))(wordsView, &wordCount) < 0 || wordCount == 0)
                        continue;

                    var words = new List<RawOcrWord>((int)wordCount);
                    for (uint j = 0; j < wordCount; j++)
                    {
                        nint wordPtr = 0, hText = 0;
                        try
                        {
                            if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(wordsView, 6))(wordsView, j, &wordPtr) < 0 || wordPtr == 0)
                                continue;

                            WinRtRect rect = default;
                            // IOcrWord::get_BoundingRect [6]
                            if (((delegate* unmanaged[Stdcall]<nint, WinRtRect*, int>)Vtbl(wordPtr, 6))(wordPtr, &rect) < 0)
                                continue;

                            // IOcrWord::get_Text [7]
                            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(wordPtr, 7))(wordPtr, &hText) < 0)
                                continue;

                            string txt = ReadHString(hText);
                            if (txt.Length > 0)
                                words.Add(new RawOcrWord(new RectangleF(rect.X, rect.Y, rect.Width, rect.Height), txt));
                        }
                        finally
                        {
                            DeleteHString(hText);
                            Release(wordPtr);
                        }
                    }

                    if (words.Count > 0)
                        output.Add(new RawOcrLine(words));
                }
                finally
                {
                    Release(wordsView);
                    Release(linePtr);
                }
            }
            return output;
        }
        finally
        {
            Release(linesView);
        }
    }

    private static void CancelAsyncOp(nint op)
    {
        nint info = QueryInterface(op, IidAsyncInfo);
        if (info == 0) return;
        try
        {
            // IAsyncInfo::Cancel [9]
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(info, 9))(info);
        }
        finally { Release(info); }
    }

    /// <summary>
    /// Unmanaged agile COM completion handler implementing IUnknown + IAgileObject + IAsyncOperationCompletedHandler&lt;OcrResult&gt;.
    /// Implementing IAgileObject prevents WinRT from deadlocking when waiting synchronously on an STA thread.
    /// </summary>
    private static class AsyncCompletedCallback
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ComState
        {
            public nint* VtblPtr;
            public int RefCount;
            public GCHandle EventHandle;
        }

        private static readonly nint* SharedVtbl = CreateVtbl();

        private static nint* CreateVtbl()
        {
            nint* vtbl = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
            vtbl[0] = (nint)(delegate* unmanaged[Stdcall]<ComState*, Guid*, nint*, int>)&QueryInterfaceImpl;
            vtbl[1] = (nint)(delegate* unmanaged[Stdcall]<ComState*, uint>)&AddRefImpl;
            vtbl[2] = (nint)(delegate* unmanaged[Stdcall]<ComState*, uint>)&ReleaseImpl;
            vtbl[3] = (nint)(delegate* unmanaged[Stdcall]<ComState*, nint, int, int>)&InvokeImpl;
            return vtbl;
        }

        public static nint Create(ManualResetEventSlim signal)
        {
            var state = (ComState*)NativeMemory.AllocZeroed((nuint)sizeof(ComState));
            state->VtblPtr = SharedVtbl;
            state->RefCount = 1;
            state->EventHandle = GCHandle.Alloc(signal);
            return (nint)state;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterfaceImpl(ComState* self, Guid* riid, nint* ppv)
        {
            if (ppv == null) return unchecked((int)0x80004003);
            if (*riid == IidAsyncCompletedOcrResult || *riid == IidAgileObject || *riid == IidUnknown)
            {
                Interlocked.Increment(ref self->RefCount);
                *ppv = (nint)self;
                return 0;
            }
            *ppv = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefImpl(ComState* self) =>
            (uint)Interlocked.Increment(ref self->RefCount);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseImpl(ComState* self)
        {
            int count = Interlocked.Decrement(ref self->RefCount);
            if (count == 0)
            {
                if (self->EventHandle.IsAllocated)
                    self->EventHandle.Free();
                NativeMemory.Free(self);
            }
            return (uint)count;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InvokeImpl(ComState* self, nint asyncInfo, int asyncStatus)
        {
            _ = asyncInfo;
            _ = asyncStatus;
            try
            {
                if (self->EventHandle.IsAllocated && self->EventHandle.Target is ManualResetEventSlim ev)
                    ev.Set();
            }
            catch (ObjectDisposedException) { }
            return 0;
        }
    }

    private static nint GetActivationFactory(string className, Guid iid)
    {
        nint hClass = CreateHString(className);
        if (hClass == 0) return 0;
        try
        {
            int hr = RoGetActivationFactory(hClass, ref iid, out nint factory);
            return hr >= 0 ? factory : 0;
        }
        finally
        {
            DeleteHString(hClass);
        }
    }

    private static nint QueryInterface(nint obj, Guid iid)
    {
        if (obj == 0) return 0;
        nint target = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(obj, 0))(obj, &iid, &target);
        return hr >= 0 ? target : 0;
    }

    private static void CloseAndRelease(nint obj)
    {
        if (obj == 0) return;
        nint closable = QueryInterface(obj, IidClosable);
        if (closable != 0)
        {
            try { _ = ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(closable, 6))(closable); }
            finally { Release(closable); }
        }
        Release(obj);
    }

    private static nint CreateHString(string value)
    {
        fixed (char* p = value)
        {
            return WindowsCreateString(p, (uint)value.Length, out nint hs) >= 0 ? hs : 0;
        }
    }

    private static string ReadHString(nint hstring)
    {
        if (hstring == 0) return "";
        char* buf = WindowsGetStringRawBuffer(hstring, out uint len);
        return buf == null || len == 0 ? "" : new string(buf, 0, (int)len);
    }

    private static void DeleteHString(nint hstring)
    {
        if (hstring != 0) _ = WindowsDeleteString(hstring);
    }

    private static WinRtInitScope EnterWinRt()
    {
        int hr = RoInitialize(1 /* RO_INIT_MULTITHREADED */);
        return new WinRtInitScope(hr >= 0);
    }

    private readonly struct WinRtInitScope(bool uninit) : IDisposable
    {
        public void Dispose()
        {
            if (uninit) RoUninitialize();
        }
    }

    private static nint Vtbl(nint obj, int slot) => (*(nint**)obj)[slot];
    public static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapPlaneDescription
    {
        public int StartIndex, Width, Height, Stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRtRect
    {
        public float X, Y, Width, Height;
    }

    [DllImport("combase.dll")] private static extern int RoInitialize(int initType);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);
    [DllImport("combase.dll")] private static extern int WindowsCreateString(char* sourceString, uint length, out nint hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(nint hstring, out uint length);
}
