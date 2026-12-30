// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>How often each event was recorded or, for a frame, region, thread or time range, the events themselves.</summary>
internal static class RawEventsView
{
    private const int LongestText = 500;

    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is { } id)
        {
            ProfilerIntervals.ValidateId(id, "cfr");
            if (options.Thread is not null || HasRange(options))
            {
                throw new ArgumentException("--id already names one frame or region. Leave out --thread and the time range.");
            }
        }
        if (options.Family is not (null or "xaml" or "composition" or "other"))
        {
            throw new ArgumentException("--family for --view raw-events must be xaml, composition or other.");
        }
        if (options.Family is not null && options is { Id: null, Thread: null } && !HasRange(options))
        {
            throw new ArgumentException("--family needs the events of a frame, thread or time range. Add --id, --thread or --from-ms.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        if (options is { Id: null, Thread: null } && !HasRange(options))
        {
            return await CountAsync(session, options, token);
        }
        List<string> query = [];
        if (options.Id is { } id)
        {
            var interval = await ProfilerIntervals.FindAsync(session, id, token);
            query.AddRange([interval.IsFrame ? "--frame" : "--region", interval.NumberText]);
            range = new(interval.Row.FromMs ?? session.Whole.FromMs, interval.Row.ToMs ?? session.Whole.ToMs);
        }
        if (options.Thread is { } thread)
        {
            query.AddRange(["--thread", thread.ToString(CultureInfo.InvariantCulture)]);
        }
        if (options.FromMs is not null || options.FromMarker is not null || (session.HasOlderEvents && options.Id is null))
        {
            query.AddRange(["--from-ms", Exact(session.ToSession(range.FromMs))]);
        }
        if (options.ToMs is not null || options.ToMarker is not null)
        {
            query.AddRange(["--to-ms", Exact(session.ToSession(range.ToMs))]);
        }
        if (options.Family is { } family)
        {
            query.AddRange(["--bucket", family]);
        }
        if (options.Filter is { } filter)
        {
            query.AddRange(["--filter", filter]);
        }
        query.AddRange(["--offset", options.Offset.ToString(CultureInfo.InvariantCulture), "--count", options.Limit.ToString(CultureInfo.InvariantCulture)]);
        var answer = await session.AskAsync("events", query, ProfilerAnswersContext.Default.EventsAnswer, null, token);
        return new()
        {
            Rows = [.. answer.Events.Select(entry => Row(session, entry.Event, null, entry.Objects, null))],
            Total = answer.Total,
            Range = range,
            Limitations = options.Id is null
                ? []
                : ["A frame's events include those since the previous frame, so they can start before the frame does."],
        };
    }

    public static RawEventRow Row(ProfilerSession session, ProfilerEvent item, long? frameNumber, List<EventObject>? objects,
        List<string>? objectFields)
    {
        Dictionary<string, JsonElement>? fields = null;
        foreach (var field in item.Fields ?? [])
        {
            fields ??= new(StringComparer.Ordinal);
            var name = field.Name;
            for (var number = 2; !fields.TryAdd(name, Shorten(field.Value)); number++)
            {
                name = $"{field.Name}#{number}";
            }
        }
        return new(session.ToCapture(item.RelativeMilliseconds), item.ThreadId, item.ProviderName ?? item.Provider ?? "unknown", item.Name,
            frameNumber, fields,
            objects is { Count: > 0 }
                ? [.. objects.Select(item => new EventObjectReference(item.ObjectId is { } id ? ObjectsView.Id(id) : null, item.Field, item.Type, item.Name))]
                : null,
            objectFields is { Count: > 0 } ? objectFields : null);
    }

    private static async Task<ProfilerFindings> CountAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var answer = await session.AskAsync("summary", [], ProfilerAnswersContext.Default.SummaryAnswer, "summary", token);
        return new()
        {
            Rows = [.. answer.Counts
                .Where(count => options.Filter is null || count.Name.Contains(options.Filter, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(count => count.Count)
                .Select(count => new EventCountRow(count.Provider, count.Name, count.Count, count.Fields is { Length: > 0 } ? count.Fields : null,
                    count.Launcher ? true : null))],
            Limitations = ["These are counts. Add --id with a frame or region, --thread, or a time range to get the events themselves."],
        };
    }

    private static bool HasRange(PerfQueryOptions options) => options.FromMs is not null || options.ToMs is not null ||
        options.FromMarker is not null || options.ToMarker is not null;

    private static string Exact(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Some events carry whole texts of the app, which would leave no room for other events.</summary>
    private static JsonElement Shorten(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > LongestText } text
        ? JsonSerializer.SerializeToElement(text[..LongestText] + "…", ProfilerResultContext.Default.String)
        : value;
}
