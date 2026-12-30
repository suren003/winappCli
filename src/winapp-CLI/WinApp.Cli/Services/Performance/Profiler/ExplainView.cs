// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The frames and regions that took longest or, with <c>--id</c>, where the time of one of them went.</summary>
internal static class ExplainView
{
    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is null)
        {
            return;
        }
        ProfilerIntervals.ValidateId(options.Id, "cfr");
        if (options.Thread is not null || options.MinFrameMs is not null || options.FromMs is not null || options.ToMs is not null ||
            options.FromMarker is not null || options.ToMarker is not null)
        {
            throw new ArgumentException("--id already names one frame or region. Leave out --thread, --min-frame-ms and the time range.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        if (options.Id is not null)
        {
            return await ReadOneAsync(session, options.Id, token);
        }
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        var frames = await ProfilerFrames.ReadAsync(session, token);
        var regions = (await ProfilerIntervals.InterestingAsync(session, token)).Where(row => row.Type == "Region");
        return new()
        {
            Rows = [.. frames.Select(frame => ProfilerIntervals.Row(session, frame))
                .Concat(regions.Select(region => ProfilerIntervals.Row(session, region, frames)))
                .Where(row => ProfilerIntervals.IsSelected(row, options, range) && (row.DurationMs ?? 0) >= (options.MinFrameMs ?? 0))
                .OrderByDescending(row => row.DurationMs)
                .ThenBy(row => row.FromMs)],
            Range = range,
            Limitations = ["Durations are elapsed time on the UI thread, not CPU time. A region includes its frame and the time before it."],
        };
    }

    private static async Task<ProfilerFindings> ReadOneAsync(ProfilerSession session, string id, CancellationToken token)
    {
        var interval = await ProfilerIntervals.FindAsync(session, id, token);
        if (interval.Row.DurationMs is null)
        {
            throw new InvalidDataException(interval.Row.FromMs is null
                ? $"Frame {id} was already running when the recording began, so the recording doesn't have all of it."
                : $"Frame {id} was still running when the recording ended, so the recording doesn't have all of it.");
        }
        var answer = await session.AskAsync("attribution", [interval.IsFrame ? "--tick" : "--region", interval.NumberText],
            ProfilerAnswersContext.Default.AttributionAnswer, null, token);
        var row = interval.Row;
        var from = session.ToCapture(answer.StartMilliseconds);
        var to = session.ToCapture(answer.EndMilliseconds);
        var elapsed = answer.ElapsedMilliseconds;
        var steps = answer.Phases.Select(phase => new StepTimeRow(phase.Kind == "Wait" ? "wait" : "step", phase.Name ?? "unknown",
            phase.Provider, phase.ExclusiveMilliseconds, Percent(phase.ExclusiveMilliseconds), phase.InclusiveMilliseconds,
            phase.Occurrences, phase.Unpaired > 0 ? phase.Unpaired : null)).ToList();
        if (answer.Unphased is { Milliseconds: > 0 } outside)
        {
            steps.Add(new("outside", "Outside these steps", null, outside.Milliseconds, Percent(outside.Milliseconds), outside.Milliseconds, 1, null));
        }
        var isFirst = interval.IsFrame && LaunchView.IsRecorded(session.Capture) && ProfilerFrames.First(await ProfilerFrames.ReadAsync(session, token))?.Id == row.Id;
        return new()
        {
            Rows = [.. steps.OrderByDescending(step => step.Ms)],
            Range = new(from, to),
            Explain = new(row.Id!, row.Kind, row.Name, answer.ThreadId, from, to, elapsed, isFirst ? true : null),
            Limitations =
            [
                "Times are elapsed time on this UI thread, not CPU time. A step's ms leave out the steps inside it, so the rows add up to the whole duration.",
                .. answer.Phases.Any(phase => phase.Unpaired > 0)
                    ? ["Some steps have only their start or their end in the recording. Their time counts for the step around them."]
                    : Array.Empty<string>(),
                .. answer.CaptureWarnings ?? [],
            ],
        };

        double? Percent(double ms) => elapsed > 0 ? ms * 100 / elapsed : null;
    }
}
