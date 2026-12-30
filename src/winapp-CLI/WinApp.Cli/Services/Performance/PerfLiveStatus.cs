// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance;

/// <summary>What <c>perf status --follow</c> shows while a recording runs: its state and the latest sample.</summary>
internal sealed record PerfLiveStatus(string State, double? TimeMs, double? CpuPercent, PerfResourceValues? Values,
    long TraceBytes, string? PrivateWorkingSetUnavailable, string? GpuUnavailable)
{
    public static PerfLiveStatus Create(PerfCaptureDocument capture)
    {
        var resources = capture.ProcessResources;
        var sample = resources?.Samples.LastOrDefault();
        return new(capture.State, sample is null ? null : PerfResourceSummary.TimeMs(capture, sample),
            CpuUse(capture), sample?.Values,
            Directory.EnumerateFiles(capture.Directory, "trace.etl*")
                .Sum(path => new FileInfo(path) is { Exists: true } file ? file.Length : 0),
            resources?.PrivateWorkingSetUnavailable, resources?.GpuUnavailable);
    }

    /// <summary>The CPU use since the previous sample. 100 percent means that all processors are busy, as in Task Manager.</summary>
    private static double? CpuUse(PerfCaptureDocument capture)
    {
        if (capture.ProcessResources is not { Samples: [.., var last] samples })
        {
            return null;
        }
        double ElapsedMs(PerfResourceSample since) => (last.Qpc - since.Qpc) * 1000.0 / capture.Frequency;
        // Windows counts CPU time in steps of about 16 ms, so a very short time says nothing.
        if (samples.FindLast(sample => ElapsedMs(sample) >= 250) is not { } previous)
        {
            return null;
        }
        var cpuMs = last.UserCpuMs + last.KernelCpuMs - previous.UserCpuMs - previous.KernelCpuMs;
        return Math.Round(Math.Min(cpuMs / ElapsedMs(previous) / Environment.ProcessorCount * 100, 100), 2);
    }
}
