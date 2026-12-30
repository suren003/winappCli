// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The frames and regions that took longest or, with <c>--id</c>, where the time of one of them went.</summary>
internal static class ExplainView
{
    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is null)
        {
            if (options.Symbols || options.SymbolPath is not null)
            {
                throw new ArgumentException("--symbols and --symbol-path name the functions of one frame or region. Add its --id.");
            }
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
            return await ReadOneAsync(session, options, options.Id, token);
        }
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        var frames = await ProfilerFrames.ReadAsync(session, token);
        var regions = (await ProfilerIntervals.InterestingAsync(session, token)).Where(row => row.Type == "Region");
        var rows = frames.Select(frame => ProfilerIntervals.Row(session, frame))
            .Concat(regions.Select(region => ProfilerIntervals.Row(session, region, frames)))
            .Where(row => ProfilerIntervals.IsSelected(row, options, range))
            .ToList();
        const string Durations = "Durations are elapsed time on the UI thread, not CPU time. A region includes its frame and the time before it.";
        return new()
        {
            Rows = [.. rows.Where(row => (row.DurationMs ?? 0) >= (options.MinFrameMs ?? 0))
                .OrderByDescending(row => row.DurationMs)
                .ThenBy(row => row.FromMs)],
            Range = range,
            Limitations = Unlisted(session.Capture, options, range, rows) is { } unlisted ? [Durations, unlisted] : [Durations],
        };
    }

    /// <summary>
    /// How to look into the longest time the window didn't respond without frames or regions to explain it. WinUI has no
    /// events for clicks and timers, so a handler that blocks the UI thread isn't in the list.
    /// </summary>
    private static string? Unlisted(PerfCaptureDocument capture, PerfQueryOptions options, PerfRange range, List<IntervalRow> rows)
    {
        var delay = PerfWindowExperienceBuilder.Create(capture, range).ResponseDelays.Find(delay =>
            delay.ThreadId is { } thread && (options.Thread ?? thread) == thread &&
            PerfAnalyzer.Union(rows.Where(row => row.ThreadId == thread)
                .Select(row => (Start: Math.Max(row.FromMs ?? range.FromMs, delay.FromMs), End: Math.Min(row.ToMs ?? range.ToMs, delay.ToMs)))
                .Where(time => time.End > time.Start)) < delay.DurationMs / 2);
        if (delay is null)
        {
            return null;
        }
        var what = string.Create(CultureInfo.InvariantCulture, $"The window didn't respond from {delay.FromMs:F0} to {delay.ToMs:F0} ms. ") +
            "Most of that time is in no frame or region, as when a click handler blocks the UI thread. ";
        if (capture.Stacks != PerfStackModes.All)
        {
            return what + CpuView.NotRecorded;
        }
        // The window is asked four times a second, so it was blocked before the first question that got no answer.
        var from = Math.Max(Math.Ceiling(range.FromMs), Math.Floor(delay.FromMs) - PerfWindowEvidence.CadenceMs - PerfWindowEvidence.TimeoutMs);
        var to = Math.Min(Math.Floor(range.ToMs), Math.Ceiling(delay.ToMs) + PerfWindowEvidence.TimeoutMs);
        return what + string.Create(CultureInfo.InvariantCulture,
            $"To see what ran, use --view cpu{(capture.Waits == true ? " or --view waits" : "")} with --thread {delay.ThreadId} --from-ms {from} --to-ms {to}.");
    }

    private static async Task<ProfilerFindings> ReadOneAsync(ProfilerSession session, PerfQueryOptions options, string id, CancellationToken token)
    {
        var interval = await ProfilerIntervals.FindWholeAsync(session, id, token);
        var attribution = session.AskAsync("attribution",
            [interval.IsFrame ? "--tick" : "--region", interval.NumberText, "--top", "1000", "--group-unnamed"],
            ProfilerAnswersContext.Default.AttributionAnswer, null, token);
        var code = session.AppCodeAsync(token);
        await Task.WhenAll(attribution, code);
        var answer = await attribution;
        var app = await code;
        var row = interval.Row;
        var from = session.ToCapture(answer.StartMilliseconds);
        var to = session.ToCapture(answer.EndMilliseconds);
        var elapsed = answer.ElapsedMilliseconds;
        // WinUI Profiler takes a time without samples as one in which the thread didn't run.
        var missing = CpuView.WhyMissing(session.Capture, from);
        var steps = answer.Phases.Select(phase => new StepTimeRow(phase.Kind == "Wait" ? "wait" : "step", phase.Name ?? "unknown",
            phase.Provider, phase.ExclusiveMilliseconds, Percent(phase.ExclusiveMilliseconds), phase.InclusiveMilliseconds,
            CpuMs(phase), phase.Occurrences, phase.Unpaired > 0 ? phase.Unpaired : null)).ToList();
        if (answer.Unphased is { Milliseconds: > 0 } outside)
        {
            steps.Add(new("outside", "Outside these steps", null, outside.Milliseconds, Percent(outside.Milliseconds), outside.Milliseconds,
                CpuMs(outside), 1, null));
        }
        var isFirst = interval.IsFrame && LaunchView.IsRecorded(session.Capture) && ProfilerFrames.First(await ProfilerFrames.ReadAsync(session, token))?.Id == row.Id;

        List<string> limitations =
            ["A step's ms are elapsed time on this UI thread without the steps inside it, so the steps add up to the whole duration."];
        if (answer.Phases.Any(phase => phase.Unpaired > 0))
        {
            limitations.Add("Some steps have only their start or their end in the recording. Their time counts for the step around them.");
        }
        IntervalCpu? running = null;
        List<FunctionTime>? own = null;
        List<FunctionTime>? hottest = null;
        if (missing is not null)
        {
            limitations.Add(missing);
        }
        else if (answer.Cpu is { Availability: not "Unavailable" } cpu)
        {
            running = new(cpu.OnCpuMilliseconds, cpu.NotObservedRunningMilliseconds, cpu.Samples ?? 0, cpu.SampleIntervalMilliseconds);
            own = [.. app.Own(cpu.Inclusive).Take(options.Limit).Select(Time)];
            hottest = [.. cpu.Exclusive.Take(options.Limit).Select(Time)];
            limitations.Add(CpuView.SamplesNote(session.Capture, cpu.SampleIntervalMilliseconds) +
                (session.Capture.Stacks is null ? "" : " The app's functions overlap when they call each other."));
            if (cpu.Availability == "Partial")
            {
                limitations.Add("Some samples are missing from the recording, so these times can be too low. --view cpu says why.");
            }
            limitations.AddRange(ProfilerSymbols.Hints(options, own.Concat(hottest).Select(function => (function.Module, function.Name))));
            if (cpu.NotObservedRunningMilliseconds >= Math.Max(5, elapsed / 5))
            {
                limitations.Add(session.Capture.Waits == true
                    ? $"To see what the thread waited for, use --view waits --id {row.Id}."
                    : WaitsView.NotRecorded);
            }
        }
        else
        {
            limitations.Add(app.HasSamples ? answer.Cpu.Note ?? "The CPU samples of this time can't be used." : CpuView.NotRecorded);
        }
        return new()
        {
            Rows = [.. steps.OrderByDescending(step => step.Ms)],
            Range = new(from, to),
            Explain = new(row.Id!, row.Kind, row.Name, answer.ThreadId, from, to, elapsed, isFirst ? true : null, running, own, hottest),
            Limitations = [.. limitations, .. answer.CaptureWarnings ?? []],
        };

        double? Percent(double? ms) => elapsed > 0 ? ms * 100 / elapsed : null;

        double? CpuMs(AttributedPhase phase) => missing is null ? phase.SampledCpuMilliseconds : null;

        FunctionTime Time(SampledFunction function) => new(function.Function, function.Module, function.Ms, Percent(function.Ms));
    }
}
