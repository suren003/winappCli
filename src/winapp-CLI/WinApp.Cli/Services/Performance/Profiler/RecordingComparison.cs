// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// Compares recordings: the launch and the first frame or, with IDs, one frame or region of each. Which ones belong
/// together is always the user's choice.
/// </summary>
internal sealed class RecordingComparison(ProfilerTool tool, ProfilerSessions sessions)
{
    public async Task<CompareResult> CompareAsync(CompareRequest request, bool json, CancellationToken token)
    {
        if (request is not { Family: null, Element: null, Side: null, Properties: null, Changes: null })
        {
            throw new ArgumentException("--family, --element, --side, --properties, and --changes are for comparing two snapshot files.");
        }
        string[] ids = [.. request.BeforeIds, .. request.AfterIds];
        var launch = ids.Length == 0;
        if (!launch)
        {
            ValidateIds(request, ids);
        }
        var captures = request.Before.Concat(request.After).Select(path => Load(path, launch)).ToList();
        if (launch && captures.GroupBy(capture => capture.Id).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"{twice.First().Directory} and {twice.ElementAt(1).Directory} are the same recording. Give each recording once.");
        }
        List<ReadRecording> all = [];
        foreach (var capture in captures)
        {
            all.Add(await ReadAsync(capture, launch ? null : ids[all.Count], json, token));
        }
        if (!launch && all.GroupBy(recording => (recording.Capture.Id, recording.Interval!.IsFrame, recording.Interval.Number))
            .FirstOrDefault(group => group.Count() > 1) is { } same)
        {
            throw new ArgumentException($"{same.First().Interval!.Row.Id} of {same.First().Capture.Directory} is given more than once.");
        }
        var (before, after) = (all[..request.Before.Length], all[request.Before.Length..]);
        var (launches, launchMs) = launch ? RecordingDifferences.Launch(before, after) : (null, []);
        List<string> limitations = [];
        if (launch && launches is null)
        {
            limitations.Add("The launch can't be compared, because the recordings have fewer than two launch steps in common.");
        }
        IntervalDifference? interval = null;
        if (all.FindAll(recording => recording.Interval is null) is { Count: > 0 } without)
        {
            limitations.Add("The first frame can't be compared, because it is missing in: " +
                string.Join(", ", without.Select(recording => recording.Capture.Directory)));
        }
        else
        {
            interval = await IntervalAsync(before, after, launch, json, token);
            limitations.Add("Times are elapsed time on the UI thread, not CPU time. The ms of a step leave out the steps inside it.");
            if (all.Exists(recording => recording.Steps.Exists(step => step.Unpaired > 0)))
            {
                limitations.Add("Some steps have only their start or their end in a recording. Their time counts for the step around them.");
            }
        }
        if (launches is null && interval is null)
        {
            throw new InvalidDataException("There is nothing to compare. " + string.Join(' ', limitations));
        }
        if (all.Count > 2)
        {
            limitations.Add("The medians of the single steps don't add up to the median of the whole.");
        }
        return new()
        {
            Recordings = new([.. before.Select(Describe)], [.. after.Select(Describe)]),
            Warnings = RecordingDifferences.Warnings(before, after, launch),
            Coverage = new(all.TrueForAll(recording => recording.Coverage.Complete),
                [.. all.SelectMany(recording => recording.Coverage.Reasons.Select(reason => $"{recording.Capture.Directory}: {reason}"))]),
            Launch = launches,
            Interval = interval,
            Rows = interval is null ? [] : RecordingDifferences.Steps(before, after),
            Limitations = [.. limitations],
        };

        ComparedRecording Describe(ReadRecording recording) => new(recording.Capture.Id, recording.Capture.Directory, recording.App,
            recording.Capture.Mode, recording.Capture.StartupCoverage, recording.WinUIVersion, recording.Coverage.Complete,
            launches is null ? null : launchMs[all.IndexOf(recording)], recording.Interval?.Row.Id, recording.DurationMs);
    }

    private static void ValidateIds(CompareRequest request, string[] ids)
    {
        if (request.BeforeIds.Length != request.Before.Length || request.AfterIds.Length != request.After.Length)
        {
            throw new ArgumentException("Give one ID for each recording, in the same order: --before-id for those before, --after-id for those after.");
        }
        if (Array.Find(ids, id => !ProfilerIntervals.IsId(id, "cfr")) is { } wrong)
        {
            throw new ArgumentException($"'{wrong}' is not the ID of a frame, such as c11, or of a region, such as r262. List them with: winapp perf analyze <folder> --view explain");
        }
        if (ids.Select(id => id[0] == 'r').Distinct().Count() > 1)
        {
            throw new ArgumentException("A frame can't be compared with a region. A region includes its frame and the time before it.");
        }
    }

    private static PerfCaptureDocument Load(string path, bool launch)
    {
        PerfCaptureDocument capture;
        try
        {
            capture = PerfCaptureDocument.Load(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }
        if (!capture.Finalized)
        {
            throw new InvalidOperationException($"{capture.Directory} is still being recorded. Stop it first: winapp perf stop {capture.Id}");
        }
        return !launch || LaunchView.IsRecorded(capture)
            ? capture
            : throw new ArgumentException($"{capture.Directory} was recorded after the app had started, so it has no launch to compare. Name the frame or region to compare in each recording with --before-id and --after-id. List them with: winapp perf analyze {WindowsCommandLine.EscapeArgument(capture.Directory)} --view explain");
    }

    /// <param name="id">The frame or region to compare; null for the launch and the first frame.</param>
    private async Task<ReadRecording> ReadAsync(PerfCaptureDocument capture, string? id, bool json, CancellationToken token)
    {
        try
        {
            await using var session = await sessions.OpenAsync(capture, withFrameIds: true, json, token);
            List<LaunchStepRow> launch = [];
            var launchSteps = "";
            if (id is null)
            {
                var found = await LaunchView.ReadAsync(session, new("launch"), token);
                launch = [.. found.Rows.OfType<LaunchStepRow>()];
                launchSteps = await File.ReadAllTextAsync(session.LaunchStepsPath, token);
                id = found.Launch!.FirstFrameId;
            }
            ProfilerInterval? interval = null;
            ProfilerFindings? explained = null;
            if (id is not null)
            {
                interval = await ProfilerIntervals.FindAsync(session, id, token);
                explained = await ExplainView.ReadAsync(session, new("explain") { Id = id }, token);
            }
            return new(capture, capture.ProcessName ?? session.Info.ProcessName, session.Coverage, session.SessionPath,
                launchSteps, launch, interval, explained?.Explain?.DurationMs, [.. explained?.Rows.OfType<StepTimeRow>() ?? []]);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or
            ProfilerException { Code: ProfilerException.Failed })
        {
            var message = $"{capture.Directory}: {ex.Message}";
            throw ex switch
            {
                ArgumentException => new ArgumentException(message, ex),
                ProfilerException => new ProfilerException(ProfilerException.Failed, message, ex),
                _ => new InvalidDataException(message, ex),
            };
        }
    }

    private async Task<IntervalDifference> IntervalAsync(List<ReadRecording> before, List<ReadRecording> after, bool firstFrame, bool json,
        CancellationToken token)
    {
        List<ReadRecording> all = [.. before, .. after];
        var isFrame = all[0].Interval!.IsFrame;
        var kind = firstFrame ? "first-frame" : isFrame ? "frame" : "region";
        var name = !isFrame && all.Select(recording => recording.Interval!.Row.Name).Distinct().ToList() is [var only] ? only : null;
        if (all.DistinctBy(recording => recording.Capture.Id).Count() < all.Count)
        {
            // Two frames of the same recording. The profiler's compare-runs takes each recording only once.
            return new(kind, name, Events(before), Events(after), Times(before), Times(after));
        }
        List<string> arguments = ["compare-runs"];
        Add("before", before);
        Add("after", after);
        arguments.Add("--json");
        var profiler = await tool.LocateAsync(ProfilerParts.Reader, json, token);
        var answer = ProfilerSession.Parse(await tool.RunAsync(profiler, arguments, json, token), CompareAnswersContext.Default.CompareRunsAnswer);
        return new(kind, name, answer.Before.EventCountRunMedians.Median, answer.After.EventCountRunMedians.Median,
            Statistics(answer.Before.ElapsedRunMedians), Statistics(answer.After.ElapsedRunMedians));

        void Add(string side, List<ReadRecording> recordings)
        {
            foreach (var recording in recordings)
            {
                arguments.AddRange([$"--{side}", recording.SessionPath, $"--{side}-{(isFrame ? "tick" : "region")}", recording.Interval!.NumberText]);
            }
        }

        static CompareTimes Statistics(CompareRunsDistribution times) =>
            CompareStatistics.Create(times.Count, times.Minimum, times.Median, times.P95, times.Maximum);

        static CompareTimes? Times(List<ReadRecording> side) => CompareStatistics.Of(side.Select(recording => recording.DurationMs!.Value));

        // winapp's list of regions doesn't say how many events they have.
        static double? Events(List<ReadRecording> side) => side.TrueForAll(recording => recording.Interval!.Row.Events is not null)
            ? CompareStatistics.Median(side.Select(recording => (double)recording.Interval!.Row.Events!.Value))
            : null;
    }
}
