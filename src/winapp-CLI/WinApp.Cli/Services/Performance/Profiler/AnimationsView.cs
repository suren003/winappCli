// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The storyboards that still ran when the recording ended or, for one storyboard, its animations and what happened to it.</summary>
internal static class AnimationsView
{
    /// <summary>How many records of one storyboard the profiler returns.</summary>
    private const int MaximumRecords = 500;

    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is { } id && !ProfilerIds.Is(id, 'a'))
        {
            throw new ArgumentException("--id must name a storyboard, such as a7. List them with --view animations.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        if (options.Id is { } id)
        {
            return await ReadOneAsync(session, id, token);
        }
        var answer = await session.AskAsync("animations", [], ProfilerAnswersContext.Default.AnimationsAnswer, "animations", token);
        if (answer.Storyboards == 0 && await GraphicsEvents.WhyMissingAsync(session, "storyboards", token) is { } missing)
        {
            return new() { Rows = [], Unavailable = missing };
        }
        return new()
        {
            Rows = [.. answer.Active.Select(storyboard => Row(session, storyboard))],
            Animations = new(answer.Storyboards, answer.Active.Count, answer.DestroyedWhileActive),
            Limitations =
            [
                "A running storyboard can keep the UI thread busy while nothing on the screen changes. WinUI doesn't tell which one asked for " +
                    "a frame, so stop it and record again to be sure.",
            ],
        };
    }

    private static async Task<ProfilerFindings> ReadOneAsync(ProfilerSession session, string id, CancellationToken token)
    {
        StoryboardAnswer answer;
        try
        {
            answer = await session.AskAsync("animations", ["--storyboard", id[1..]], ProfilerAnswersContext.Default.StoryboardAnswer, null, token);
        }
        catch (ProfilerException ex) when (ex.Message.Contains("names storyboard", StringComparison.Ordinal))
        {
            answer = new(null, [], []);
        }
        // Newer WinUI versions report what a storyboard did a second time, in the event for animations.
        var records = answer.Records.Where(record => record.Source == "StoryboardActivity").ToList();
        if (records.Count == 0)
        {
            return await GraphicsEvents.WhyMissingAsync(session, "storyboards", token) is { } missing
                ? new() { Rows = [], Unavailable = missing }
                : throw new ArgumentException($"No recorded storyboard is {id}. List those that still ran at the end with --view animations.");
        }
        var animations = answer.Timelines.Where(timeline => timeline.InCurrentRun)
            .Select(timeline => new AnimationReference(Id(timeline.TimelineId), timeline.Name, timeline.TargetName, timeline.PropertyPath)).ToList();
        return new()
        {
            Rows = [.. records.Select(record => new StoryboardEventRow(session.ToCapture(record.Milliseconds),
                GraphicsEvents.Words(record.Operation)!, GraphicsEvents.Words(record.State)))],
            Storyboard = (answer.Storyboard is { } running
                ? Row(session, running)
                : new(id, records.LastOrDefault(record => record.Name is { Length: > 0 })?.Name, false)) with
            {
                Animations = animations.Count > 0 ? animations : null,
            },
            Limitations = answer.Records.Count < MaximumRecords ? [] : ["Only the storyboard's latest events are listed."],
        };
    }

    private static StoryboardRow Row(ProfilerSession session, RunningStoryboard storyboard) => new(Id(storyboard.StoryboardId), storyboard.Name,
        true, session.ToCapture(storyboard.ActiveSinceMs), storyboard.ActiveForMs, session.ToCapture(storyboard.LastObservedMs),
        storyboard.Unconfirmed ? true : null, storyboard.HasIndependentAnimation, storyboard.ChildCount);

    private static string Id(ulong timeline) => "a" + timeline.ToString(CultureInfo.InvariantCulture);
}
