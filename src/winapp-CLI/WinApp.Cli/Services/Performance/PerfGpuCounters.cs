// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.System.Performance;

namespace WinApp.Cli.Services.Performance;

/// <summary>An app's GPU use, or why Windows can't tell it. Both are null when there is no value yet.</summary>
internal readonly record struct PerfGpuUse(double? Percent = null, string? Unavailable = null);

/// <summary>How busy one process kept one GPU engine. The percentage is null when Windows has no value for it.</summary>
internal readonly record struct PerfGpuEngine(string Name, double? Percent);

/// <summary>Reads the GPU use of an app the way Task Manager shows it: how busy the app keeps its busiest GPU engine.</summary>
internal sealed class PerfGpuCounters : IDisposable
{
    private readonly Task opening;
    private PdhCloseQuerySafeHandle? query;
    private PDH_HCOUNTER counter;
    private string[] softwareAdapters = [];
    private long collectedAt;

    /// <summary>Starts to open the counters. Windows needs up to a second for that, so nothing waits for it.</summary>
    public PerfGpuCounters() => opening = Task.Run(Open);

    public PerfGpuUse Read(int processId)
    {
        // A value covers the time since the previous one. A very short time says nothing.
        if (!opening.IsCompleted ||
            opening.IsCompletedSuccessfully && Stopwatch.GetElapsedTime(collectedAt) < TimeSpan.FromMilliseconds(250))
        {
            return default;
        }
        if (opening.Exception?.InnerException is { } error)
        {
            return new(null, error.Message);
        }
        var engines = new List<PerfGpuEngine>();
        return Collect(engines) switch
        {
            PInvoke.PDH_CSTATUS_VALID_DATA or PInvoke.PDH_NO_DATA => Evaluate(engines, processId, softwareAdapters),
            PInvoke.PDH_CSTATUS_INVALID_DATA => default,
            var status => new(null, Failure(status)),
        };
    }

    /// <summary>Finds the app's GPU use in the engines of all processes.</summary>
    internal static PerfGpuUse Evaluate(IEnumerable<PerfGpuEngine> engines, int processId, string[] softwareAdapters)
    {
        // On a PC without a GPU the processor draws. Windows lists that work as an adapter too.
        var hardware = engines.Where(engine => !softwareAdapters.Any(adapter =>
            engine.Name.Contains(adapter, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hardware.Count == 0)
        {
            return new(null, "This PC has no GPU that Windows can measure.");
        }
        var own = hardware.Where(engine => engine.Name.StartsWith($"pid_{processId}_", StringComparison.Ordinal)).ToList();
        if (own.Count == 0)
        {
            return new(0);
        }
        return own.Max(engine => engine.Percent) is { } busiest ? new(Math.Round(Math.Clamp(busiest, 0, 100), 2)) : default;
    }

    public void Dispose() => opening.ContinueWith(_ => query?.Dispose(), TaskScheduler.Default);

    private void Open()
    {
        var status = PInvoke.PdhOpenQuery(null!, 0, out query);
        if (status == PInvoke.PDH_CSTATUS_VALID_DATA)
        {
            status = PInvoke.PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", 0, out counter);
        }
        if (status != PInvoke.PDH_CSTATUS_VALID_DATA)
        {
            throw new InvalidOperationException(status is PInvoke.PDH_CSTATUS_NO_OBJECT or PInvoke.PDH_CSTATUS_NO_COUNTER
                ? "Windows doesn't provide GPU counters on this PC." : Failure(status));
        }
        softwareAdapters = SoftwareAdapters();
        Collect([]);
    }

    private unsafe uint Collect(List<PerfGpuEngine> engines)
    {
        collectedAt = Stopwatch.GetTimestamp();
        using var lease = query!.Lease();
        var status = PInvoke.PdhCollectQueryData(lease.Value);
        if (status != PInvoke.PDH_CSTATUS_VALID_DATA)
        {
            return status;
        }
        uint size = 0;
        status = PInvoke.PdhGetFormattedCounterArray(counter, PDH_FMT.PDH_FMT_DOUBLE, ref size, out var count);
        if (status != PInvoke.PDH_MORE_DATA)
        {
            return status;
        }
        var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)NativeMemory.Alloc(size);
        try
        {
            status = PInvoke.PdhGetFormattedCounterArray(counter, PDH_FMT.PDH_FMT_DOUBLE, &size, &count, items);
            for (uint index = 0; status == PInvoke.PDH_CSTATUS_VALID_DATA && index < count; index++)
            {
                ref var value = ref items[index].FmtValue;
                engines.Add(new(items[index].szName.ToString(),
                    value.CStatus is PInvoke.PDH_CSTATUS_VALID_DATA or PInvoke.PDH_CSTATUS_NEW_DATA ? value.doubleValue : null));
            }
            return status;
        }
        finally
        {
            NativeMemory.Free(items);
        }
    }

    /// <summary>The part of the engine names that belongs to Windows' software renderer.</summary>
    private static string[] SoftwareAdapters()
    {
        var names = new List<string>();
        if (PInvoke.CreateDXGIFactory1<IDXGIFactory1>(out var factory).Succeeded)
        {
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Succeeded; index++)
            {
                // The IDs of the Microsoft Basic Render Driver.
                if (adapter.GetDesc1() is { VendorId: 0x1414, DeviceId: 0x8C } description)
                {
                    names.Add($"luid_0x{description.AdapterLuid.HighPart:X8}_0x{description.AdapterLuid.LowPart:X8}_");
                }
            }
        }
        return [.. names];
    }

    private static string Failure(uint status) => $"Windows couldn't read its GPU counters (error 0x{status:X8}).";
}
