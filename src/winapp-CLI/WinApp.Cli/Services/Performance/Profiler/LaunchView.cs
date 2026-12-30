// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>When the app reached each step of its start.</summary>
internal static class LaunchView
{
    public static bool IsRecorded(PerfCaptureDocument capture) =>
        capture.Mode is PerfProfileModes.Elevated or PerfProfileModes.Imported &&
        capture.StartupCoverage.StartsWith("recorded from launch", StringComparison.Ordinal);

    public static void Check(PerfCaptureDocument capture)
    {
        if (!IsRecorded(capture))
        {
            throw new InvalidDataException((capture.Imported is null
                ? "This recording began after the app had started, so it has no launch. "
                : "The imported file doesn't have the start of this app, so it has no launch. ") +
                "Record one with 'winapp run <app> --profile <new folder> --profile-mode elevated', " +
                "or without the app's project with 'winapp perf start --launch <exe or app ID> --output <new folder>'.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var answer = await session.AskAsync("launch", ["--markers", session.LaunchStepsPath],
            ProfilerAnswersContext.Default.LaunchAnswer, "launch", token);
        var origin = Origin(answer, session.Info.ProcessStartMilliseconds);
        var rows = answer.Milestones.Select((step, index) => new LaunchStepRow(
            "l" + (index + 1).ToString(CultureInfo.InvariantCulture), step.Label, step.Milliseconds, step.SincePreviousMilliseconds,
            origin is { } start ? session.ToCapture(start + step.Milliseconds) : null, step.ThreadId, step.Count)).ToList();
        var firstFrame = ProfilerFrames.First(await ProfilerFrames.ReadAsync(session, token));
        return new()
        {
            Rows = rows,
            Range = origin is { } from && rows.Count > 0 ? new(session.ToCapture(from), session.ToCapture(from) + rows.Max(row => row.Ms)) : null,
            Launch = new(
                answer.Origin switch
                {
                    "ProcessCreated" => "process start",
                    "LauncherMilestone" => "launch request",
                    _ => "recording start",
                },
                origin is { } zero ? session.ToCapture(zero) : null,
                rows.Where(row => row.SincePreviousMs > 0).MaxBy(row => row.SincePreviousMs)?.Id,
                [.. answer.NotReached.Where(step => step.From != "Launcher").Select(step => step.Label ?? step.LabelFrom).OfType<string>()],
                firstFrame?.Id),
            Limitations = ["Each time is when the step was recorded. The time since the previous step includes everything the app did in between."],
        };
    }

    /// <summary>When the times of the launch start, in the session. Only the process start is known there.</summary>
    private static double? Origin(LaunchAnswer answer, double? processStart) => answer.Origin switch
    {
        "ProcessCreated" => processStart,
        "RecordingStart" => 0,
        _ => processStart - answer.Milestones.Find(step => step.Definition?.BuiltIn == "ProcessCreated")?.Milliseconds,
    };
}
