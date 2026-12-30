// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Diagnostics.Etw;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

/// <summary>
/// Events that Windows itself writes, about every process. Only an administrator can record them, and Windows can't
/// limit them to one app.
/// </summary>
internal static class PerfKernelEvents
{
    /// <summary>What runs on each processor, a thousand times a second, loaded DLLs, and memory that is read from disk.</summary>
    public const EVENT_TRACE_FLAG Functions =
        EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_PROCESS | EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_THREAD |
        EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_IMAGE_LOAD | EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_MEMORY_HARD_FAULTS |
        EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_PROFILE;

    /// <summary>Also when each thread stops and starts to run, and which thread woke it.</summary>
    public const EVENT_TRACE_FLAG FunctionsAndWaits =
        Functions | EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_CSWITCH | EVENT_TRACE_FLAG.EVENT_TRACE_FLAG_DISPATCHER;

    private static readonly CLASSIC_EVENT_ID SampledProfile = new() { EventGuid = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc"), Type = 46 };
    private static readonly CLASSIC_EVENT_ID ContextSwitch = new() { EventGuid = new("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c"), Type = 36 };
    private static readonly CLASSIC_EVENT_ID ReadyThread = ContextSwitch with { Type = 50 };

    /// <summary>Which of the <paramref name="events"/> are recorded with the functions that led to them.</summary>
    public static CLASSIC_EVENT_ID[] WithStacks(EVENT_TRACE_FLAG events) =>
        events == FunctionsAndWaits ? [SampledProfile, ContextSwitch, ReadyThread] : [SampledProfile];

    /// <summary>Turns on this process's right to record functions. Administrators have it, but switched off.</summary>
    public static unsafe WIN32_ERROR AllowSampling()
    {
        const uint AdjustPrivilegesAndQuery = 0x28;
        using var process = Process.GetCurrentProcess();
        var opened = ProcessTrust.OpenProcessToken(process.SafeHandle, AdjustPrivilegesAndQuery, out var token);
        using var held = token;
        var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
        ref var privilege = ref privileges.Privileges[0];
        privilege.Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED;
        _ = opened && PInvoke.LookupPrivilegeValue(null, "SeSystemProfilePrivilege", out privilege.Luid) &&
            PInvoke.AdjustTokenPrivileges(token, false, &privileges, default);
        // Windows also reports success when the account doesn't have the right, so only the last error tells.
        return (WIN32_ERROR)Marshal.GetLastPInvokeError();
    }
}
