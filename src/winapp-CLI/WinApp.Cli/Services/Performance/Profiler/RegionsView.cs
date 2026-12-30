// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What the user waited for: page changes, flyouts and dialogs, each until the frame that showed it.</summary>
internal static class RegionsView
{
    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is not null)
        {
            ProfilerIntervals.ValidateId(options.Id, "r");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        if (options.Id is { } id)
        {
            // Finds the ID or says that it doesn't exist.
            await ProfilerIntervals.FindAsync(session, id, token);
        }
        var frames = await ProfilerFrames.ReadAsync(session, token);
        var rows = (await ProfilerIntervals.InterestingAsync(session, token)).Select(row => ProfilerIntervals.Row(session, row, frames));
        return new()
        {
            Rows = [.. rows
                .Where(row => options.Id is { } region ? row.Id == region || row.RegionId == region : row.Kind == "region" || row.RegionId is null)
                .Where(row => ProfilerIntervals.IsSelected(row, options, range))
                .OrderBy(row => row.FromMs)
                .ThenBy(row => row.Id is null)],
            Range = range,
            Limitations =
            [
                "A region starts at a navigation, the first load, a flyout or dialog that opens, or a window focus change, and ends with the frame after it.",
            ],
        };
    }
}
