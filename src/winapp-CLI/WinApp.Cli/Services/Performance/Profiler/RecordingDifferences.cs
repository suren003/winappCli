// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What was read from one recording for a comparison.</summary>
/// <param name="App">The name of its process, or null when the recording doesn't say.</param>
/// <param name="LaunchSteps">The launch steps the recording asked for.</param>
/// <param name="Launch">When the app reached them. Empty when the launch isn't compared.</param>
/// <param name="Interval">The frame or region to compare. Null when the recording has no first frame.</param>
/// <param name="Steps">Where its time went.</param>
internal sealed record ReadRecording(PerfCaptureDocument Capture, string? App, PerfCoverage Coverage, string SessionPath,
    string LaunchSteps, List<LaunchStepRow> Launch, ProfilerInterval? Interval, double? DurationMs, List<StepTimeRow> Steps)
{
    public string? WinUIVersion => Capture.Runtime?.FileVersion?.Split(' ')[0];
}

/// <summary>Calculates what differs between the recordings of two sides.</summary>
internal static class RecordingDifferences
{
    /// <summary>
    /// Compares when the app reached each launch step that all recordings have. A step's time starts at the one before it in
    /// the usual order, so the times add up to the whole launch.
    /// </summary>
    /// <returns>Also the whole launch of each recording, those before first. No difference when fewer than two steps can be compared.</returns>
    public static (LaunchDifference? Difference, double[] TotalsMs) Launch(IReadOnlyList<ReadRecording> before, IReadOnlyList<ReadRecording> after)
    {
        var all = before.Concat(after).Select(recording => Times(recording.Launch)).ToList();
        var common = all[0].Keys.Where(step => all.TrueForAll(times => times.ContainsKey(step)))
            .OrderBy(step => CompareStatistics.Median(all.Select(times => times[step])))
            .ToList();
        if (common.Count < 2)
        {
            return (null, []);
        }
        var steps = common.Skip(1).Select((step, previous) =>
        {
            var reached = all.ConvertAll(times => times[step] - times[common[0]]);
            var took = all.ConvertAll(times => times[step] - times[common[previous]]);
            return new LaunchStepDifference(step.Name, CompareStatistics.Median(reached.Take(before.Count)),
                CompareStatistics.Median(reached.Skip(before.Count)), CompareStatistics.Of(took.Take(before.Count)),
                CompareStatistics.Of(took.Skip(before.Count)));
        }).ToList();
        double[] totals = [.. all.Select(times => times[common[^1]] - times[common[0]])];
        return (new(common[0].Name, common[^1].Name,
            new(CompareStatistics.Of(totals.Take(before.Count)), CompareStatistics.Of(totals.Skip(before.Count))), steps,
            [.. all.SelectMany(times => times.Keys).Except(common).Select(step => step.Name).Distinct()]), totals);

        // Two launch steps can have the same name.
        static Dictionary<(string Name, int Occurrence), double> Times(List<LaunchStepRow> launch) => launch.GroupBy(step => step.Name)
            .SelectMany(group => group.Select((step, occurrence) => (Key: (step.Name, occurrence), step.Ms)))
            .ToDictionary(step => step.Key, step => step.Ms);
    }

    /// <summary>Compares where the time of the frames or regions went, the biggest change first.</summary>
    public static List<CompareRow> Steps(IReadOnlyList<ReadRecording> before, IReadOnlyList<ReadRecording> after)
    {
        var (one, two) = (before.Select(Times).ToList(), after.Select(Times).ToList());
        return [.. one.Concat(two).SelectMany(times => times.Keys).Distinct()
            .Select(step => new StepDifferenceRow(step.Kind, step.Name, step.Provider, Side(one, step), Side(two, step)))
            .OrderByDescending(row => Math.Abs(row.ChangeMs))
            .ThenByDescending(row => (row.Before ?? row.After)!.MedianMs)
            .ThenBy(row => row.Name, StringComparer.Ordinal)];

        static Dictionary<(string Kind, string? Provider, string Name), double> Times(ReadRecording recording) => recording.Steps
            .GroupBy(step => (step.Kind, step.Provider, step.Name))
            .ToDictionary(group => group.Key, group => group.Sum(step => step.Ms));

        // A recording without the step spent no time in it.
        static CompareTimes? Side(List<Dictionary<(string Kind, string? Provider, string Name), double>> side,
            (string Kind, string? Provider, string Name) step) => side.Exists(times => times.ContainsKey(step))
                ? CompareStatistics.Of(side.Select(times => times.GetValueOrDefault(step)))
                : null;
    }

    /// <summary>Why the two sides may differ for other reasons than the app's code.</summary>
    /// <param name="launch">Whether their launches are compared.</param>
    public static string[] Warnings(IReadOnlyList<ReadRecording> before, IReadOnlyList<ReadRecording> after, bool launch)
    {
        List<string> warnings = [];
        if (before.Count == 1 || after.Count == 1)
        {
            warnings.Add("With only one recording on a side, the difference may be chance. Record each side a few times and compare them with --before and --after.");
        }
        Compare("These are different apps.", recording => recording.App);
        Compare("The recording modes differ, and they record different events.", recording => recording.Capture.Mode);
        Compare("Not all recordings began with the launch.", recording =>
            LaunchView.IsRecorded(recording.Capture) ? "from launch" : "after the app had started");
        Compare("CPU functions were recorded in some of them only, which slows the app down.", recording => YesNo(recording.Capture.Stacks is not null));
        Compare("Thread waits were recorded in some of them only, which slows the app down.", recording => YesNo(recording.Capture.Waits == true));
        Compare("A debugger was attached in some of them only, which slows the app down.", recording => YesNo(recording.Capture.DebuggerAttached));
        Compare("The app ran with your own WinUI DLLs in some of them only, which slows its launch down.", recording =>
            YesNo(recording.Capture.WinUIFolder is not null));
        Compare("The WinUI versions differ.", recording => recording.WinUIVersion);
        if (launch && before.Concat(after).Select(recording => recording.LaunchSteps).Distinct().Count() > 1)
        {
            warnings.Add("The recordings asked for different launch steps. Only steps that all of them have are compared.");
        }
        Compare("The regions began with different things.", recording => recording.Interval is { IsFrame: false } region ? region.Row.Name : null);
        return [.. warnings];

        void Compare(string text, Func<ReadRecording, string?> value)
        {
            var (one, two) = (Values(before), Values(after));
            if (one.Union(two).Count() > 1)
            {
                warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{text} Before: {Text(one)}. After: {Text(two)}."));
            }

            string[] Values(IReadOnlyList<ReadRecording> side) => [.. side.Select(value).OfType<string>().Distinct()];
        }

        static string Text(string[] values) => values.Length == 0 ? "not recorded" : string.Join(", ", values);

        static string YesNo(bool value) => value ? "yes" : "no";
    }
}
