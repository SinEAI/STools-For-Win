using System.Runtime.InteropServices;

namespace STools.Features.Interconnect;

internal static class SLinkNative
{
    internal const string Domain = "com.sineai.stools";
    private const string Dll = "slink_native";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void EventCallback(nint jsonUtf8, nint userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void InputCallback(nint peerIdUtf8, byte opcode, int a, int b, float ratio, byte flags, nint userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint slink_abi_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_create_in_domain([MarshalAs(UnmanagedType.LPUTF8Str)] string domain, byte[]? secretPtr, uint secretLen, byte[] outSecret32);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_destroy(nint handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_string_free(nint ptr);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_set_callbacks(nint handle, EventCallback? eventCb, InputCallback? inputCb, nint userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_configure_json(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_start(nint handle, int enableLanDiscovery);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_stop(nint handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_refresh_network(nint handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_snapshot_json(nint handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_probe_manual(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string address);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_request_pair(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_respond_pair(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string sessionId, int accepted);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_current_file_consent(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, ulong consentId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_restrict_clipboard_types(nint handle, uint types);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_update_peer_policy(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string policyJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_remove_peer(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_request_capability(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, [MarshalAs(UnmanagedType.LPUTF8Str)] string feature);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_send_files(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathsJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_respond_file_drop(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string transferId, int accepted);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_cancel_transfer(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string transferId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_push_clipboard_text(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string fingerprint, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_push_clipboard_png(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string fingerprint, byte[] pngBytes, uint pngLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint slink_offer_clipboard_files(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathsJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int slink_pull_clipboard_offer_by_id(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string offerId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_reset_kvm(nint handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_kvm_edge(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, byte op, byte edge, float ratio);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_kvm_pointer_move(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, int dx, int dy);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_kvm_pointer_button(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, byte button, byte down);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_kvm_scroll(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, int dx, int dy, byte continuous);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void slink_kvm_key(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId, ushort hidUsage, byte down);

    public static string ReadOwnedUtf8(nint ptr)
    {
        if (ptr == 0) return "";
        try { return Marshal.PtrToStringUTF8(ptr) ?? ""; }
        finally { slink_string_free(ptr); }
    }
}
