using System;
using System.Runtime.InteropServices;

namespace STools.Contracts;

/// <summary>The Automation types used by the Windows Shell, WScript and Task Scheduler.</summary>
internal sealed unsafe class ComDispatch : ComReference
{
    internal static readonly Guid ShellApplication = new("13709620-C279-11CE-A49E-444553540000");
    internal static readonly Guid TaskScheduler = new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");
    private static readonly Guid DispatchIid = new("00020400-0000-0000-C000-000000000046");
    private const ushort MethodOrGet = 3, PropertyPut = 4;
    private const uint UserDefaultLocale = 0x400;

    private ComDispatch(nint pointer) : base(pointer) { }

    internal static ComDispatch Create(Guid clsid) => new(Activate(clsid, DispatchIid, 5 /* INPROC_SERVER | LOCAL_SERVER */));

    internal ComDispatch Object(string member, params object?[] args)
        => OptionalObject(member, args) ?? throw new COMException($"{member} returned no object.");

    internal ComDispatch? OptionalObject(string member, params object?[] args)
    {
        using var result = Invoke(member, MethodOrGet, args);
        if (result.Type is VarEnum.VT_EMPTY or VarEnum.VT_NULL) return null;
        if (result.Type is not (VarEnum.VT_DISPATCH or VarEnum.VT_UNKNOWN)) throw new InvalidCastException(member);
        if (result.Pointer == 0) return null;
        var iid = DispatchIid;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(result.Pointer, in iid, out var dispatch));
        return new(dispatch);
    }

    internal string String(string member, params object?[] args)
    {
        using var result = Invoke(member, MethodOrGet, args);
        return result.Type switch
        {
            VarEnum.VT_EMPTY or VarEnum.VT_NULL => string.Empty,
            VarEnum.VT_BSTR => result.Pointer == 0 ? string.Empty : Marshal.PtrToStringBSTR(result.Pointer),
            _ => throw new InvalidCastException(member)
        };
    }

    internal long Integer(string member, params object?[] args)
    {
        using var result = Invoke(member, MethodOrGet, args);
        return result.Type switch
        {
            VarEnum.VT_I2 => result.Short,
            VarEnum.VT_I4 or VarEnum.VT_INT => result.Int,
            VarEnum.VT_UI4 or VarEnum.VT_UINT => (uint)result.Int,
            VarEnum.VT_I8 => result.Long,
            _ => throw new InvalidCastException(member)
        };
    }

    internal bool Boolean(string member)
    {
        using var result = Invoke(member, MethodOrGet, []);
        if (result.Type != VarEnum.VT_BOOL) throw new InvalidCastException(member);
        return result.Short != 0;
    }

    internal void Call(string member, params object?[] args)
    {
        using var result = Invoke(member, 1 /* DISPATCH_METHOD */, args);
    }

    internal void Set(string member, object? value)
    {
        using var result = Invoke(member, PropertyPut, [value]);
    }

    private Variant Invoke(string member, ushort flags, object?[] args)
    {
        Guid iidNull = default;
        int dispId;
        fixed (char* name = member)
        {
            char* names = name;
            var getIds = (delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, uint, int*, int>)Method(5);
            Check(getIds(Pointer, &iidNull, &names, 1, UserDefaultLocale, &dispId), member);
        }

        // IDispatch takes positional arguments in reverse order and property puts require DISPID_PROPERTYPUT.
        Span<Variant> arguments = stackalloc Variant[args.Length];
        arguments.Clear();
        Variant result = default;
        ExceptionInfo exception = default;
        try
        {
            for (int i = 0; i < args.Length; i++)
                arguments[args.Length - 1 - i] = Variant.FromArgument(args[i]);

            int put = -3;
            fixed (Variant* nativeArguments = arguments)
            {
                DispatchParameters parameters = new()
                {
                    Arguments = nativeArguments,
                    Count = (uint)args.Length,
                    NamedIds = flags == PropertyPut ? &put : null,
                    NamedCount = flags == PropertyPut ? 1u : 0u
                };
                var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispatchParameters*, Variant*, ExceptionInfo*, uint*, int>)Method(6);
                int hr = invoke(Pointer, dispId, &iidNull, UserDefaultLocale, flags, &parameters, &result, &exception, null);
                if (hr == unchecked((int)0x80020009)) // DISP_E_EXCEPTION
                {
                    if (exception.DeferredFill != null) exception.DeferredFill(&exception);
                    if (exception.ErrorCode < 0) hr = exception.ErrorCode;
                }
                Check(hr, member);
            }
            return result; // Ownership moves to caller.
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally
        {
            foreach (ref var argument in arguments) argument.Dispose();
            Marshal.FreeBSTR(exception.Source);
            Marshal.FreeBSTR(exception.Description);
            Marshal.FreeBSTR(exception.HelpFile);
        }
    }

    private static void Check(int hr, string member)
    {
        if (hr < 0) throw new COMException($"IDispatch.{member} failed (0x{hr:X8}).", hr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchParameters
    {
        public Variant* Arguments;
        public int* NamedIds;
        public uint Count, NamedCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionInfo
    {
        public ushort Code, Reserved;
        public nint Source, Description, HelpFile;
        public uint HelpContext;
        public nint ReservedPointer;
        public delegate* unmanaged[Stdcall]<ExceptionInfo*, int> DeferredFill;
        public int ErrorCode;
    }

    // VARIANT's data union also holds a two-pointer BRECORD (24 bytes total on x64).
    [StructLayout(LayoutKind.Sequential)]
    private struct RecordValue { public nint Record, RecordInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct Variant : IDisposable
    {
        [FieldOffset(0)] private ushort _type;
        [FieldOffset(8)] public short Short;
        [FieldOffset(8)] public int Int;
        [FieldOffset(8)] public long Long;
        [FieldOffset(8)] public nint Pointer;
        [FieldOffset(8)] private RecordValue _record;

        public VarEnum Type => (VarEnum)_type;

        public static Variant FromArgument(object? value)
        {
            switch (value)
            {
                case null: return default;
                case string s: return new() { _type = (ushort)VarEnum.VT_BSTR, Pointer = Marshal.StringToBSTR(s) };
                case int i: return new() { _type = (ushort)VarEnum.VT_I4, Int = i };
                case bool b: return new() { _type = (ushort)VarEnum.VT_BOOL, Short = b ? (short)-1 : (short)0 };
                case ComDispatch dispatch:
                    nint pointer = dispatch.Pointer;
                    Marshal.AddRef(pointer);
                    return new() { _type = (ushort)VarEnum.VT_DISPATCH, Pointer = pointer };
                case string[] strings: return StringArray(strings);
                default: throw new ArgumentException("Unsupported Automation argument.", nameof(value));
            }
        }

        private static Variant StringArray(string[] values)
        {
            var result = new Variant
            {
                _type = (ushort)(VarEnum.VT_ARRAY | VarEnum.VT_BSTR),
                Pointer = SafeArrayCreateVector((ushort)VarEnum.VT_BSTR, 0, (uint)values.Length)
            };
            if (result.Pointer == 0) throw new OutOfMemoryException();
            try
            {
                for (int i = 0; i < values.Length; i++)
                {
                    nint bstr = Marshal.StringToBSTR(values[i]);
                    try { Marshal.ThrowExceptionForHR(SafeArrayPutElement(result.Pointer, &i, bstr)); }
                    finally { Marshal.FreeBSTR(bstr); }
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        public void Dispose() => VariantClear(ref this);
    }

    [DllImport("oleaut32.dll")] private static extern int VariantClear(ref Variant value);
    [DllImport("oleaut32.dll")] private static extern nint SafeArrayCreateVector(ushort type, int lowerBound, uint count);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayPutElement(nint array, int* indices, nint value);
}
