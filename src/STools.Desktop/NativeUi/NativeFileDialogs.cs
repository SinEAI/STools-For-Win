using System.Runtime.InteropServices;

namespace STools.Desktop.NativeUi;

/// <summary>Pure NativeAOT-compatible Win32 COM IFileOpenDialog vtable wrapper (zero [ComImport] RCW, zero WinRT).</summary>
internal static unsafe class NativeFileDialogs
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid IidFileOpenDialog = new("d57c7288-d4ad-4768-be02-9d969532d960");

    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint FOS_NOCHANGEDIR = 0x00000008;
    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_ALLOWMULTISELECT = 0x00000200;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    public static string? PickSingleFolder(nint ownerHwnd, string title = "选择文件夹")
    {
        var list = ShowDialog(ownerHwnd, title, pickFolder: true, allowMulti: false, null);
        return list.Count > 0 ? list[0] : null;
    }

    public static string? PickSingleFile(nint ownerHwnd, string title = "选择文件", string? extensionFilter = null)
    {
        var list = ShowDialog(ownerHwnd, title, pickFolder: false, allowMulti: false, extensionFilter);
        return list.Count > 0 ? list[0] : null;
    }

    public static string[] PickMultipleFiles(nint ownerHwnd, string title = "选择文件") =>
        ShowDialog(ownerHwnd, title, pickFolder: false, allowMulti: true, null).ToArray();

    private static List<string> ShowDialog(nint ownerHwnd, string title, bool pickFolder, bool allowMulti, string? extFilter)
    {
        var result = new List<string>();
        Guid clsid = ClsidFileOpenDialog, iid = IidFileOpenDialog;
        if (CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out nint dialog) < 0 || dialog == 0)
            return result;

        try
        {
            uint opts = 0;
            // IFileDialog::GetOptions [10] & SetOptions [9]
            _ = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(dialog, 10))(dialog, &opts);
            opts |= FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST;
            if (pickFolder) opts |= FOS_PICKFOLDERS;
            if (allowMulti) opts |= FOS_ALLOWMULTISELECT;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Vtbl(dialog, 9))(dialog, opts);

            fixed (char* pTitle = title)
            {
                // IFileDialog::SetTitle [17]
                _ = ((delegate* unmanaged[Stdcall]<nint, char*, int>)Vtbl(dialog, 17))(dialog, pTitle);
            }

            if (!pickFolder && !string.IsNullOrWhiteSpace(extFilter))
            {
                string ext = extFilter.StartsWith('*') ? extFilter : "*" + extFilter;
                string name1 = $"{extFilter} 文件";
                const string nameAll = "所有文件";
                const string specAll = "*.*";
                fixed (char* pName1 = name1)
                fixed (char* pSpec1 = ext)
                fixed (char* pNameAll = nameAll)
                fixed (char* pSpecAll = specAll)
                {
                    Span<NativeFilterSpec> specs = stackalloc NativeFilterSpec[2];
                    specs[0] = new NativeFilterSpec { pszName = pName1, pszSpec = pSpec1 };
                    specs[1] = new NativeFilterSpec { pszName = pNameAll, pszSpec = pSpecAll };
                    fixed (NativeFilterSpec* pSpecs = specs)
                    {
                        // IFileDialog::SetFileTypes [4]
                        _ = ((delegate* unmanaged[Stdcall]<nint, uint, NativeFilterSpec*, int>)Vtbl(dialog, 4))(dialog, 2, pSpecs);
                    }
                }
            }

            // IModalWindow::Show [3]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(dialog, 3))(dialog, ownerHwnd);
            if (hr != 0) return result;

            if (allowMulti)
            {
                nint items = 0;
                // IFileOpenDialog::GetResults [27]
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(dialog, 27))(dialog, &items) >= 0 && items != 0)
                {
                    try
                    {
                        uint count = 0;
                        // IShellItemArray::GetCount [7]
                        if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(items, 7))(items, &count) >= 0)
                        {
                            for (uint i = 0; i < count; i++)
                            {
                                nint item = 0;
                                // IShellItemArray::GetItemAt [8]
                                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(items, 8))(items, i, &item) >= 0 && item != 0)
                                {
                                    try
                                    {
                                        if (TryReadShellItemPath(item) is { Length: > 0 } path)
                                            result.Add(path);
                                    }
                                    finally { Release(item); }
                                }
                            }
                        }
                    }
                    finally { Release(items); }
                }
            }
            else
            {
                nint item = 0;
                // IFileDialog::GetResult [20]
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(dialog, 20))(dialog, &item) >= 0 && item != 0)
                {
                    try
                    {
                        if (TryReadShellItemPath(item) is { Length: > 0 } path)
                            result.Add(path);
                    }
                    finally { Release(item); }
                }
            }
        }
        catch { }
        finally
        {
            Release(dialog);
        }
        return result;
    }

    private static string? TryReadShellItemPath(nint shellItem)
    {
        nint psz = 0;
        // IShellItem::GetDisplayName [5]
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(shellItem, 5))(shellItem, SIGDN_FILESYSPATH, &psz);
        if (hr < 0 || psz == 0) return null;
        try
        {
            return Marshal.PtrToStringUni(psz);
        }
        finally
        {
            Marshal.FreeCoTaskMem(psz);
        }
    }

    private static nint Vtbl(nint obj, int slot) => (*(nint**)obj)[slot];
    private static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFilterSpec
    {
        public char* pszName;
        public char* pszSpec;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);
}
