// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The UI elements and composition visuals that recorded events name or, for one of them, those events.</summary>
internal static class ObjectsView
{
    public static void Validate(PerfQueryOptions options)
    {
        if (options.Family is not (null or "element" or "visual"))
        {
            throw new ArgumentException("--family for --view objects must be element or visual.");
        }
        if (options.Id is null && options.Element is null)
        {
            return;
        }
        if (options.Id is not null && options.Element is not null || options.Family is not null || options.Type is not null ||
            options.Filter is not null)
        {
            throw new ArgumentException("Give --id or --element alone to get the events of one object.");
        }
        if (options.Id is { } id && !(id.StartsWith('o') && long.TryParse(id[1..], NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            throw new ArgumentException("--id must name an object, such as o17. List them with --view objects.");
        }
        if (options.Element is { } address && ParseAddress(address) is null)
        {
            throw new ArgumentException("--element for --view objects must be an address, such as 0x22E82A10B40.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        if (options.Id is not null || options.Element is not null)
        {
            return await ReadOneAsync(session, options, token);
        }
        var objects = await session.AskAsync("objects", [], ProfilerAnswersContext.Default.ListObjectAnswer, "objects", token);
        return new()
        {
            Rows = [.. objects
                .Where(item => (options.Family is null || item.Kind.Equals(options.Family, StringComparison.OrdinalIgnoreCase)) &&
                    Contains(item.Type, options.Type) && Contains(item.Name, options.Filter))
                .OrderByDescending(item => item.Events)
                .ThenBy(item => item.ObjectId)
                .Select(item => Row(session, item))],
            Limitations = ["Only objects that a recorded event names are listed. Windows can reuse the address of a deleted object; each object has its own ID."],
        };
    }

    public static string Id(long objectId) => "o" + objectId.ToString(CultureInfo.InvariantCulture);

    private static async Task<ProfilerFindings> ReadOneAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        string[] which = options.Id is { } id
            ? ["--object", id[1..]]
            : ["--address", ParseAddress(options.Element!)!.Value.ToString(CultureInfo.InvariantCulture)];
        var answers = await session.AskAsync("timeline",
            [.. which, "--offset", options.Offset.ToString(CultureInfo.InvariantCulture), "--count", options.Limit.ToString(CultureInfo.InvariantCulture)],
            ProfilerAnswersContext.Default.ListTimelineAnswer, null, token);
        if (answers.Count == 0)
        {
            throw new ArgumentException($"No recorded object is {options.Id ?? options.Element}. List them with --view objects.");
        }
        if (answers.Count > 1)
        {
            return new()
            {
                Rows = [.. answers.Select(answer => Row(session, answer.Object))],
                Limitations = ["These objects had this address one after the other. Pass the ID of one of them with --id to get its events."],
            };
        }
        var one = answers[0];
        return new()
        {
            Rows = [.. one.Events.Select(entry => RawEventsView.Row(session, entry.Event, entry.FrameNumber, null, entry.Fields))],
            Total = one.Total,
            Range = new(session.ToCapture(one.Object.FirstMilliseconds), session.ToCapture(one.Object.LastMilliseconds)),
            Object = Row(session, one.Object),
        };
    }

    private static ObjectRow Row(ProfilerSession session, ObjectAnswer item) => new(Id(item.ObjectId), item.Kind.ToLowerInvariant(), item.Type,
        item.Name, string.Create(CultureInfo.InvariantCulture, $"0x{item.Address:X}"), item.Events, session.ToCapture(item.FirstMilliseconds),
        session.ToCapture(item.LastMilliseconds));

    private static long? ParseAddress(string text)
    {
        var isHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return long.TryParse(isHex ? text[2..] : text, isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var address) && address > 0 ? address : null;
    }

    private static bool Contains(string? text, string? part) => part is null || text?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
}
