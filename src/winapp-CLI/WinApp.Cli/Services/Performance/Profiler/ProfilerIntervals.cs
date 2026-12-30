// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>A frame or a region that <c>--id</c> names.</summary>
/// <param name="Row">What the lists show for it.</param>
/// <param name="Number">The profiler's own number of it.</param>
internal sealed record ProfilerInterval(IntervalRow Row, bool IsFrame, long Number)
{
    public string NumberText => Number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The frames of the recording, and its regions: each starts at a navigation, the first load, a flyout or dialog that
/// opens, or a window that gets or loses the focus, and lasts until the frame that shows the result has ended.
/// </summary>
internal static class ProfilerIntervals
{
    /// <param name="kinds">The first letters that are allowed: c and f for frames, r for regions.</param>
    public static bool IsId(string id, string kinds) => id.Length > 1 && kinds.Contains(id[0]) &&
        long.TryParse(id[1..], NumberStyles.None, CultureInfo.InvariantCulture, out _);

    public static void ValidateId(string id, string kinds)
    {
        if (!IsId(id, kinds))
        {
            var what = kinds == "r" ? "a region, such as r262" : "a frame, such as c11, or a region, such as r262";
            throw new ArgumentException($"--id must name {what}. List them with --view {(kinds == "r" ? "regions" : "explain")}.");
        }
    }

    /// <summary>The regions, what happened in them, and interesting operations outside them, in the order they started.</summary>
    public static async Task<List<InterestingRow>> InterestingAsync(ProfilerSession session, CancellationToken token)
    {
        var rows = await session.AskAsync("interesting", [], ProfilerAnswersContext.Default.ListInterestingRow, "interesting", token);
        if (session.HasOlderEvents)
        {
            // As for the frames.
            rows.RemoveAll(row => session.ToCapture(row.StartMilliseconds) < 0);
        }
        return rows;
    }

    public static async Task<ProfilerInterval> FindAsync(ProfilerSession session, string id, CancellationToken token)
    {
        var frames = await ProfilerFrames.ReadAsync(session, token);
        if (id[0] != 'r')
        {
            var frame = ProfilerFrames.Find(frames, id);
            return new(Row(session, frame), true, frame.Answer.FrameId);
        }
        var region = (await InterestingAsync(session, token)).Find(row => row.Type == "Region" && RegionId(row) == id)
            ?? throw new ArgumentException($"{id} is not a region of this recording. List its regions with --view regions.");
        return new(Row(session, region, frames), false, region.RegionId!.Value);
    }

    /// <summary>Finds a frame or region, and refuses a frame that the recording has only partly.</summary>
    public static async Task<ProfilerInterval> FindWholeAsync(ProfilerSession session, string id, CancellationToken token)
    {
        var interval = await FindAsync(session, id, token);
        return interval.Row switch
        {
            { DurationMs: not null } => interval,
            { FromMs: null } => throw new InvalidDataException(
                $"Frame {id} was already running when the recording began, so the recording doesn't have all of it."),
            _ => throw new InvalidDataException(
                $"Frame {id} was still running when the recording ended, so the recording doesn't have all of it."),
        };
    }

    public static IntervalRow Row(ProfilerSession session, ProfilerFrame frame) => new(frame.Id, "frame", "Frame", frame.Answer.ThreadId,
        session.ToCapture(frame.Answer.StartMilliseconds), session.ToCapture(frame.Answer.EndMilliseconds),
        frame.Answer.EndMilliseconds - frame.Answer.StartMilliseconds, frame.Answer.FrameNumber, frame.Answer.Drawn,
        Events: frame.Answer.Events);

    public static IntervalRow Row(ProfilerSession session, InterestingRow row, List<ProfilerFrame> frames)
    {
        var frame = row.TickId is { } tick ? frames.Find(candidate => candidate.Answer.FrameId == tick) : null;
        if (row.Type == "Frame" && frame is not null)
        {
            return Row(session, frame) with { RegionId = RegionId(row) };
        }
        var isRegion = row.Type == "Region";
        return new(isRegion ? RegionId(row) : null, JsonNamingPolicy.KebabCaseLower.ConvertName(row.Type),
            isRegion ? row.Trigger ?? row.Name : row.Name, row.ThreadId, session.ToCapture(row.StartMilliseconds),
            session.ToCapture(row.StopMilliseconds), row.DurationMilliseconds, row.FrameNumber, FrameId: frame?.Id,
            RegionId: isRegion ? null : RegionId(row));
    }

    /// <summary>Whether a row is on the selected thread and at least partly in the selected time.</summary>
    public static bool IsSelected(IntervalRow row, PerfQueryOptions options, PerfRange range) =>
        (options.Thread is null || options.Thread == (uint)row.ThreadId) &&
        (row.FromMs ?? range.FromMs) <= range.ToMs && (row.ToMs ?? range.ToMs) >= range.FromMs;

    private static string? RegionId(InterestingRow row) => row.RegionId is { } id ? "r" + id.ToString(CultureInfo.InvariantCulture) : null;
}
