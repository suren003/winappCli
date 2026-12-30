// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Reflection.PortableExecutable;
using Windows.Win32;

namespace WinApp.Cli.Services.Performance;

/// <summary>Finds out which WinUI a process in a trace used.</summary>
internal static class PerfTraceRuntime
{
    public const string WinUI3 = "winui3";
    public const string WinUI2 = "winui2";
    public const string WindowsXaml = "windows-xaml";

    /// <summary>The Microsoft.UI.Xaml.dll of a process, or null when the trace doesn't say that it loaded one.</summary>
    public static PerfRuntime? Find(PerfTrace trace, PerfTraceProcess process)
    {
        if (process.XamlModule is not { } module)
        {
            return null;
        }
        var path = LocalPath(module.Path, trace.Drives.Count > 0 ? trace.Drives : DrivesOfThisPc());
        // The DLL may have been updated since, or the trace may come from another PC.
        var installed = path is not null && IsSameFile(path, module) ? path : null;
        var version = installed is not null && module.FileVersion is null ? FileVersionInfo.GetVersionInfo(installed) : null;
        return new(trace.Drives.Count > 0 && path is not null ? path : installed ?? module.Path,
            module.FileVersion ?? version?.FileVersion, module.ProductVersion ?? version?.ProductVersion,
            installed is not null ? PeHelper.DetectPeArchitecture(installed) : process.Is32Bit ? "x86" : null);
    }

    /// <summary>The XAML framework of a process, or null when the trace has no DLLs of it.</summary>
    public static string? Framework(PerfTraceProcess process, PerfRuntime? runtime)
    {
        if (process.XamlModule is null)
        {
            return process.LoadedWindowsXaml ? WindowsXaml : null;
        }
        // WinUI 2 has a DLL of the same name. It adds controls to the XAML in Windows, so both are loaded.
        return (Version.TryParse(ShortVersion(runtime), out var version) ? version.Major < 3 : process.LoadedWindowsXaml) ? WinUI2 : WinUI3;
    }

    /// <summary>The version without the build information that WinUI has after it.</summary>
    public static string? ShortVersion(PerfRuntime? runtime) => runtime?.FileVersion?.Split(' ')[0];

    private static string? LocalPath(string path, IReadOnlyDictionary<string, string> drives)
    {
        foreach (var (device, drive) in drives)
        {
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
            {
                return drive + path[device.Length..];
            }
        }
        return null;
    }

    private static Dictionary<string, string> DrivesOfThisPc()
    {
        var drives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Span<char> device = stackalloc char[1024];
        foreach (var drive in Environment.GetLogicalDrives())
        {
            if (PInvoke.QueryDosDevice(drive[..2], device) != 0)
            {
                drives[$@"{device[..device.IndexOf('\0')]}\"] = drive;
            }
        }
        return drives;
    }

    private static bool IsSameFile(string path, PerfTraceModule module)
    {
        try
        {
            using var file = new PEReader(File.OpenRead(path));
            return file.PEHeaders.PEHeader is { } header && header.SizeOfImage == module.Size && header.CheckSum == module.CheckSum &&
                (module.TimeDateStamp == 0 || file.PEHeaders.CoffHeader.TimeDateStamp == (int)module.TimeDateStamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }
}
