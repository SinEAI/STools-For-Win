using System;
using System.Runtime.InteropServices;

namespace STools.Contracts;

/// <summary>Balance COM initialization on the calling thread, including threads already in an MTA.</summary>
internal sealed class ComApartment : IDisposable
{
    private bool _uninitialize;

    private ComApartment()
    {
        int hr = CoInitializeEx(0, 2 /* COINIT_APARTMENTTHREADED */);
        if (hr == unchecked((int)0x80010106)) return; // RPC_E_CHANGED_MODE: use the existing apartment.
        Marshal.ThrowExceptionForHR(hr);
        _uninitialize = true; // Both S_OK and S_FALSE require a matching CoUninitialize.
    }

    internal static ComApartment Enter() => new();

    public void Dispose()
    {
        if (_uninitialize) CoUninitialize();
        _uninitialize = false;
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}

/// <summary>One owned interface reference, released before leaving its COM apartment.</summary>
internal unsafe class ComReference(nint pointer) : IDisposable
{
    private nint _pointer = pointer;
    internal nint Pointer => _pointer != 0 ? _pointer : throw new ObjectDisposedException(nameof(ComReference));
    internal nint Method(int slot) => (*(nint**)Pointer)[slot];

    internal static ComReference Create(Guid clsid, Guid iid, uint context = 1 /* CLSCTX_INPROC_SERVER */)
        => new(Activate(clsid, iid, context));

    protected static nint Activate(Guid clsid, Guid iid, uint context)
    {
        int hr = CoCreateInstance(in clsid, 0, context, in iid, out nint result);
        Marshal.ThrowExceptionForHR(hr);
        return result;
    }

    internal ComReference Query(Guid iid)
    {
        int hr = Marshal.QueryInterface(Pointer, in iid, out nint result);
        Marshal.ThrowExceptionForHR(hr);
        return new(result);
    }

    internal ComReference? TryQuery(Guid iid)
    {
        int hr = Marshal.QueryInterface(Pointer, in iid, out nint result);
        if (hr == unchecked((int)0x80004002)) return null; // E_NOINTERFACE
        Marshal.ThrowExceptionForHR(hr);
        return new(result);
    }

    public void Dispose()
    {
        if (_pointer != 0) Marshal.Release(_pointer);
        _pointer = 0;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);
}
