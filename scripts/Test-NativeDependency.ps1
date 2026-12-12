#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$libraryPath = Join-Path $projectRoot 'runtimes\win-x64\native\libmpv-2.dll'
if (-not (Test-Path -LiteralPath $libraryPath)) { throw 'Run scripts/Setup.ps1 first.' }
if (-not ('MpvDependencyCheck' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class MpvDependencyCheck
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ApiVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Create();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Initialize(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Destroy(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Option(IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Property(IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Free(IntPtr memory);

    private static T Export<T>(IntPtr library, string name) where T : Delegate
    {
        return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
    }

    public static string Check(string path)
    {
        IntPtr library = NativeLibrary.Load(path);
        IntPtr handle = IntPtr.Zero;
        var destroy = Export<Destroy>(library, "mpv_terminate_destroy");
        try
        {
            uint api = Export<ApiVersion>(library, "mpv_client_api_version")();
            if ((api >> 16) != 2) throw new Exception("Unexpected libmpv API major: " + (api >> 16));
            handle = Export<Create>(library, "mpv_create")();
            if (handle == IntPtr.Zero) throw new Exception("mpv_create failed");
            var set = Export<Option>(library, "mpv_set_option_string");
            foreach (var option in new [] { "config", "load-scripts", "terminal" })
                if (set(handle, option, "no") < 0) throw new Exception("Could not disable " + option);
            if (Export<Initialize>(library, "mpv_initialize")(handle) < 0)
                throw new Exception("mpv_initialize failed");
            IntPtr version = Export<Property>(library, "mpv_get_property_string")(handle, "mpv-version");
            try
            {
                return "libmpv API " + (api >> 16) + "." + (api & 65535) + "; "
                    + Marshal.PtrToStringUTF8(version);
            }
            finally { if (version != IntPtr.Zero) Export<Free>(library, "mpv_free")(version); }
        }
        finally
        {
            if (handle != IntPtr.Zero) destroy(handle);
            NativeLibrary.Free(library);
        }
    }
}
'@
}
[MpvDependencyCheck]::Check($libraryPath)
Get-FileHash -LiteralPath $libraryPath -Algorithm SHA256
