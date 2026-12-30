// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>winapp's IDs of the profiler's frames, kept with the session.</summary>
internal sealed class FrameIds
{
    internal const string FileName = "frame-ids.json";

    /// <summary>The winapp version whose analysis gave the frames these IDs.</summary>
    public required string Winapp { get; init; }
    public required Dictionary<long, string> Ids { get; init; }
}

/// <param name="Id">
/// The ID in winapp's other views, such as <c>c11</c>. A frame only the profiler sees has its own, such as <c>f3</c>.
/// </param>
internal sealed record ProfilerFrame(string Id, FrameAnswer Answer);

internal static class ProfilerFrames
{
    // Both read the same two events per frame. Their times differ by the rounding of two clock conversions only.
    private const double ToleranceMs = 0.5;

    public static async Task<List<ProfilerFrame>> ReadAsync(ProfilerSession session, CancellationToken token)
    {
        var frames = await session.AskAsync("frames", [], ProfilerAnswersContext.Default.ListFrameAnswer, "frames", token);
        if (session.HasOlderEvents)
        {
            // With events missing in between, their start and end may not belong together.
            frames.RemoveAll(frame => session.ToCapture(frame.StartMilliseconds ?? frame.EndMilliseconds) < 0);
        }
        var ids = await ReadIdsAsync(session, frames, token);
        return [.. frames.Select(frame => new ProfilerFrame(ids.GetValueOrDefault(frame.FrameId) ?? ProfilerId(frame), frame))];
    }

    public static ProfilerFrame Find(List<ProfilerFrame> frames, string id) =>
        frames.Find(frame => frame.Id == id || ProfilerId(frame.Answer) == id)
        ?? throw new ArgumentException($"{id} is not a frame of this recording. List its frames with --view explain.");

    /// <summary>The first frame that drew something.</summary>
    public static ProfilerFrame? First(List<ProfilerFrame> frames) => frames.Find(frame => frame.Answer.Drawn == true);

    private static string ProfilerId(FrameAnswer frame) => "f" + frame.FrameId.ToString(CultureInfo.InvariantCulture);

    private static async Task<Dictionary<long, string>> ReadIdsAsync(ProfilerSession session, List<FrameAnswer> frames,
        CancellationToken token)
    {
        if (session.ReadKept(FrameIds.FileName, ProfilerFilesContext.Default.FrameIds) is { } kept &&
            kept.Winapp == VersionHelper.GetVersionString())
        {
            return kept.Ids;
        }
        if (await session.AnalysisAsync(token) is not { } analysis)
        {
            return [];
        }
        var calls = PerfAnalysisStore.Read(analysis, "calls.ndjson", PerfJsonContext.Default.PerfCall)
            .Where(call => call is { Family: "frames", Name: "Frame" })
            .ToList();
        var ids = Match(frames, calls, session.ToCapture);
        session.Keep(FrameIds.FileName, JsonSerializer.Serialize(
            new FrameIds { Winapp = VersionHelper.GetVersionString(), Ids = ids }, ProfilerFilesContext.Default.FrameIds));
        return ids;
    }

    /// <summary>
    /// Pairs frames of the same thread that start at the same time or, when a start wasn't recorded, end at the same time.
    /// A frame with two candidates gets none.
    /// </summary>
    internal static Dictionary<long, string> Match(List<FrameAnswer> frames, List<PerfCall> calls, Func<double, double> toCapture)
    {
        var byThread = calls.GroupBy(call => call.Thread).ToDictionary(group => group.Key, group => group.OrderBy(Time).ToArray());
        var ids = new Dictionary<long, string>();
        foreach (var frame in frames)
        {
            if (!byThread.TryGetValue((uint)frame.ThreadId, out var candidates) ||
                (frame.StartMilliseconds ?? frame.EndMilliseconds) is not { } inSession)
            {
                continue;
            }
            var time = toCapture(inSession);
            var near = candidates.SkipWhile(call => Time(call) < time - ToleranceMs).TakeWhile(call => Time(call) <= time + ToleranceMs).ToArray();
            if (near.Length == 1 && (near[0].StartMs is null) == (frame.StartMilliseconds is null))
            {
                ids.Add(frame.FrameId, near[0].Id);
            }
        }
        // Two profiler frames can't be the same winapp frame.
        foreach (var twice in ids.GroupBy(pair => pair.Value).Where(group => group.Count() > 1).SelectMany(group => group).ToArray())
        {
            ids.Remove(twice.Key);
        }
        return ids;

        static double? Time(PerfCall call) => call.StartMs ?? call.EndMs;
    }
}
