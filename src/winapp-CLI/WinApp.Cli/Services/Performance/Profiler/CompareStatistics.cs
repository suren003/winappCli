// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Median, range and P95 of one value in several recordings, the way WinUI Profiler's <c>compare-runs</c> calculates them.</summary>
internal static class CompareStatistics
{
    /// <returns>Null when there is no value.</returns>
    public static CompareTimes? Of(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        // The lowest value that at least 95% of the values don't exceed. With fewer than 20 values that is the highest.
        return sorted.Length == 0
            ? null
            : Create(sorted.Length, sorted[0], Middle(sorted), sorted[(sorted.Length * 95 + 99) / 100 - 1], sorted[^1]);
    }

    public static CompareTimes Create(int count, double min, double median, double p95, double max) => count == 1
        ? new(count, null, median, null, null)
        : new(count, min, median, p95, max);

    public static double Median(IEnumerable<double> values) => Middle([.. values.Order()]);

    private static double Middle(double[] sorted)
    {
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : sorted[middle - 1] + (sorted[middle] - sorted[middle - 1]) / 2;
    }
}
