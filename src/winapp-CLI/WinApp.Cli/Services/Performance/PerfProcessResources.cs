// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Windows.Win32;
using Windows.Win32.System.ProcessStatus;
using Windows.Win32.System.Threading;

namespace WinApp.Cli.Services.Performance;

internal sealed record PerfResourceValues(long PrivateBytes, long WorkingSetBytes, int ThreadCount, int HandleCount,
    long? PrivateWorkingSetBytes = null, double? GpuPercent = null);

internal sealed record PerfResourceSample(
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] long Qpc,
    double UserCpuMs, double KernelCpuMs, PerfResourceValues Values);

internal sealed class PerfProcessResources
{
    internal const int MaximumSamples = 304;
    public List<PerfResourceSample> Samples { get; set; } = [];
    public int FailedSamples { get; set; }
    public string? LastError { get; set; }
    /// <summary>Why Windows can't tell the GPU use. Null when it can, and in captures that don't have it.</summary>
    public string? GpuUnavailable { get; set; }
    /// <summary>Why Windows can't tell the private working set. Null when it can, and in captures that don't have it.</summary>
    public string? PrivateWorkingSetUnavailable { get; set; }

    public static PerfResourceSample Read(Process process)
    {
        process.Refresh();
        var user = process.UserProcessorTime.TotalMilliseconds;
        var kernel = process.PrivilegedProcessorTime.TotalMilliseconds;
        return new(Stopwatch.GetTimestamp(), user, kernel,
            new(process.PrivateMemorySize64, process.WorkingSet64, process.Threads.Count, process.HandleCount));
    }

    /// <summary>Takes a sample. A value that Windows can't tell stays empty, and the reason is kept.</summary>
    public void Add(Process process, PerfGpuCounters gpuCounters)
    {
        var sample = Read(process);
        var privateWorkingSet = ReadPrivateWorkingSet(process.Id, out var unavailable);
        var gpu = gpuCounters.Read(process.Id);
        Samples.Add(sample with
        {
            Values = sample.Values with { PrivateWorkingSetBytes = privateWorkingSet, GpuPercent = gpu.Percent },
        });
        PrivateWorkingSetUnavailable = unavailable;
        if (gpu != default)
        {
            GpuUnavailable = gpu.Unavailable?.Length > 512 ? gpu.Unavailable[..512] : gpu.Unavailable;
        }
    }

    private static unsafe long? ReadPrivateWorkingSet(int processId, out string? unavailable)
    {
        using var process = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false, (uint)processId);
        var counters = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX2) };
        if (process.IsInvalid ||
            !PInvoke.GetProcessMemoryInfo(process, MemoryMarshal.AsBytes(new Span<PROCESS_MEMORY_COUNTERS_EX2>(ref counters))))
        {
            unavailable = "Windows couldn't read the private working set: " + new Win32Exception().Message;
            return null;
        }
        // Older versions of Windows accept the request but leave this field empty.
        unavailable = counters.PrivateWorkingSetSize == 0
            ? "This version of Windows doesn't report the private working set." : null;
        return unavailable is null ? (long)counters.PrivateWorkingSetSize : null;
    }

    public void Validate()
    {
        if (Samples is null || Samples.Count > MaximumSamples || FailedSamples < 0 || LastError?.Length > 512 ||
            GpuUnavailable?.Length > 512 || PrivateWorkingSetUnavailable?.Length > 512)
        {
            throw new InvalidDataException("Invalid process resource counters.");
        }
        PerfResourceSample? previous = null;
        foreach (var sample in Samples)
        {
            if (sample is null || sample.Values is null || sample.Qpc < 0 ||
                !double.IsFinite(sample.UserCpuMs) || !double.IsFinite(sample.KernelCpuMs) ||
                sample.UserCpuMs < 0 || sample.KernelCpuMs < 0 ||
                sample.Values.PrivateBytes < 0 || sample.Values.WorkingSetBytes < 0 ||
                sample.Values.ThreadCount < 0 || sample.Values.HandleCount < 0 ||
                sample.Values.PrivateWorkingSetBytes < 0 || sample.Values.GpuPercent is not (null or >= 0 and <= 100) ||
                previous is not null && (sample.Qpc < previous.Qpc ||
                    sample.UserCpuMs < previous.UserCpuMs || sample.KernelCpuMs < previous.KernelCpuMs))
            {
                throw new InvalidDataException("Invalid or unordered process resource samples.");
            }
            previous = sample;
        }
    }
}

/// <summary>Whether the samples of a time range have a counter that Windows can't always provide.</summary>
internal sealed record PerfCounterCoverage(string Availability, string? Reason = null, double? AveragePercent = null);

internal sealed record PerfResourceSummary(string Availability, int SampleCount, int FailedSamples, string? LastError,
    double? FirstSampleMs, double? LastSampleMs, double? UserCpuMs, double? KernelCpuMs, double? TotalCpuMs,
    PerfResourceValues? First, PerfResourceValues? Last, PerfResourceValues? MaximumObserved,
    PerfCounterCoverage PrivateWorkingSet, PerfCounterCoverage Gpu)
{
    public static PerfResourceSummary Create(PerfCaptureDocument capture, PerfRange range)
    {
        var resources = capture.ProcessResources;
        var samples = resources?.Samples.Where(sample =>
            TimeMs(capture, sample) >= range.FromMs && TimeMs(capture, sample) <= range.ToMs).ToList() ?? [];
        var privateWorkingSet = Coverage(resources?.Samples, samples, resources?.PrivateWorkingSetUnavailable,
            values => values.PrivateWorkingSetBytes is not null);
        var averageGpu = samples.Average(sample => sample.Values.GpuPercent);
        var gpu = Coverage(resources?.Samples, samples, resources?.GpuUnavailable, values => values.GpuPercent is not null)
            with { AveragePercent = averageGpu is { } average ? Math.Round(average, 2) : null };
        if (samples.Count == 0)
        {
            return new(resources is null ? "not-recorded" : "not-observed", 0, resources?.FailedSamples ?? 0,
                resources?.LastError, null, null, null, null, null, null, null, null, privateWorkingSet, gpu);
        }
        var first = samples[0];
        var last = samples[^1];
        double? user = samples.Count > 1 ? last.UserCpuMs - first.UserCpuMs : null;
        double? kernel = samples.Count > 1 ? last.KernelCpuMs - first.KernelCpuMs : null;
        return new("observed", samples.Count, resources!.FailedSamples, resources.LastError,
            TimeMs(capture, first), TimeMs(capture, last), user, kernel, user + kernel,
            first.Values, last.Values, new(samples.Max(s => s.Values.PrivateBytes),
                samples.Max(s => s.Values.WorkingSetBytes), samples.Max(s => s.Values.ThreadCount),
                samples.Max(s => s.Values.HandleCount), samples.Max(s => s.Values.PrivateWorkingSetBytes),
                samples.Max(s => s.Values.GpuPercent)), privateWorkingSet, gpu);
    }

    private static PerfCounterCoverage Coverage(List<PerfResourceSample>? all, List<PerfResourceSample> selected,
        string? unavailable, Func<PerfResourceValues, bool> hasValue) =>
        selected.Any(sample => hasValue(sample.Values)) ? new("observed") :
        all?.Any(sample => hasValue(sample.Values)) == true ? new("not-observed") :
        unavailable is null ? new("not-recorded") : new("unavailable", unavailable);

    internal static double TimeMs(PerfCaptureDocument capture, PerfResourceSample sample) =>
        (sample.Qpc - capture.ReadyQpc!.Value) * 1000.0 / capture.Frequency;
}
