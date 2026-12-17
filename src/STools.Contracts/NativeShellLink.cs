using System;
using System.IO;
using System.Runtime.InteropServices;

namespace STools.Contracts;

internal static unsafe class NativeShellLink
{
    private static readonly Guid ShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PersistFile = new("0000010B-0000-0000-C000-000000000046");

    internal static string TargetPath(string path) => Read(path, false, out var target, out _, out _) ? target : string.Empty;

    internal static bool TryResolve(string path, out string target, out string arguments, out string workingDirectory)
        => Read(path, true, out target, out arguments, out workingDirectory);

    private static bool Read(string path, bool includeLaunchDetails, out string target, out string arguments, out string workingDirectory)
    {
        target = arguments = workingDirectory = string.Empty;
        if (!File.Exists(path)) return false;
        try
        {
            using var apartment = ComApartment.Enter();
            using var link = ComReference.Create(ShellLink, ShellLinkW);
            using var persist = link.Query(PersistFile);
            var load = (delegate* unmanaged[Stdcall]<nint, char*, uint, int>)persist.Method(5); // IPersistFile::Load
            fixed (char* name = path)
                Marshal.ThrowExceptionForHR(load(persist.Pointer, name, 0 /* STGM_READ */));

            const int capacity = 1024;
            char* buffer = stackalloc char[capacity];
            *buffer = '\0';
            var getPath = (delegate* unmanaged[Stdcall]<nint, char*, int, nint, uint, int>)link.Method(3); // IShellLinkW::GetPath
            Marshal.ThrowExceptionForHR(getPath(link.Pointer, buffer, capacity, 0, 0));
            target = Environment.ExpandEnvironmentVariables(new string(buffer).Trim());
            if (includeLaunchDetails)
            {
                arguments = ReadString(link, 10 /* GetArguments */, buffer, capacity);
                workingDirectory = Environment.ExpandEnvironmentVariables(ReadString(link, 8 /* GetWorkingDirectory */, buffer, capacity).Trim());
            }
            return target.Length > 0;
        }
        catch { return false; }
    }

    private static string ReadString(ComReference link, int slot, char* buffer, int capacity)
    {
        *buffer = '\0';
        var get = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)link.Method(slot);
        Marshal.ThrowExceptionForHR(get(link.Pointer, buffer, capacity));
        return new string(buffer);
    }
}
