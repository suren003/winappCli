// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What WinUI counts in the whole app.</summary>
internal static class SnapshotCounts
{
    /// <summary>What the profiler calls a value of WinUI's memory allocator, and what winapp calls it.</summary>
    private static readonly Dictionary<string, string> Allocator = new(StringComparer.Ordinal)
    {
        ["AllocCount"] = "Allocations so far",
        ["AllocSize"] = "Allocated so far",
        ["OutstandingAllocCount"] = "Allocations in use",
        ["OutstandingAllocSize"] = "Memory in use",
        ["AllocatedMemory"] = "Estimate for the .NET garbage collector",
    };

    /// <summary>The rows of one snapshot. A value WinUI doesn't report is left out.</summary>
    public static List<ProfilerRow> Rows(SnapshotResourcesAnswer answer)
    {
        var counters = answer.Resources.Rows ?? [];
        List<ProfilerRow> rows = [];
        foreach (var resource in counters.Where(row => row.ResourceIndex is not null).GroupBy(row => row.ResourceIndex))
        {
            decimal? Value(string metric) => resource.FirstOrDefault(row => row.Metric == metric && row.IsTracked != false)?.After;
            rows.Add(new ResourceCountRow(ResourceName(resource.First()), Value("TotalCreated"), Value("TotalDestroyed"), Value("LiveCount")));
        }
        rows.AddRange(counters.Where(row => row is { ResourceIndex: null, After: not null })
            .Select(row => new AllocatorRow(AllocatorName(row), row.After!.Value, row.IsBytes ? "bytes" : "count")));
        return rows;
    }

    internal static string ResourceName(SnapshotCounter counter) =>
        counter.ResourceName ?? string.Create(CultureInfo.InvariantCulture, $"Resource {counter.ResourceIndex}");

    internal static string AllocatorName(SnapshotCounter counter) => Allocator.GetValueOrDefault(counter.Metric, counter.Metric);
}
