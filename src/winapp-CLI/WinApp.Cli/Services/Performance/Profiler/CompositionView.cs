// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json.Serialization.Metadata;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// How many composition objects of each type the app created and released or, for one family or one object, the objects.
/// WinUI reports the names of their types, and DirectComposition, which owns the objects, their lifetimes.
/// </summary>
internal static class CompositionView
{
    private const string WinUI = "winui";
    private const string Native = "native";
    private const string NoLeak = "An object without a release isn't a leak. Most live as long as the app, and the recording can miss a release.";

    public static void Validate(PerfQueryOptions options)
    {
        if (options.Family is not (null or WinUI or Native))
        {
            throw new ArgumentException("--family for --view composition must be winui or native.");
        }
        if (options is { Id: not null, Family: not null })
        {
            throw new ArgumentException("--id already names one object. Leave out --family.");
        }
        if (options.Id is { } id && !ProfilerIds.Is(id, 'n'))
        {
            throw new ArgumentException("--id must name a composition object, such as n34. List them with --view composition --family native.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        string[] page = ["--offset", options.Offset.ToString(CultureInfo.InvariantCulture), "--count", options.Limit.ToString(CultureInfo.InvariantCulture)];
        if (options.Family == Native)
        {
            var native = await AskNativeAsync(session, page, token);
            return new() { Rows = [.. native.Rows.Select(item => Row(session, item))], Total = native.Total, Limitations = [NoLeak] };
        }
        if (options.Family == WinUI)
        {
            var winui = await AskWinUIAsync(session, page, token);
            if (winui.Total == 0 && await GraphicsEvents.WhyMissingAsync(session, "new composition objects", token) is { } missing)
            {
                return new() { Rows = [], Unavailable = missing };
            }
            return new()
            {
                Rows = [.. winui.Rows.Select(item => Row(session, item))],
                Total = winui.Total,
                Limitations = ["The IDs are inferred. DirectComposition created that object at the same moment on the same thread."],
            };
        }
        string[] which = options.Id is { } id ? ["--resource", id[1..], "--count", "0"] : ["--count", "0"];
        var ofNative = AskNativeAsync(session, which, token);
        var ofWinUI = AskWinUIAsync(session, which, token);
        await Task.WhenAll(ofNative, ofWinUI);
        return options.Id is null
            ? await CountAsync(session, (await ofWinUI).Rows, (await ofNative).Rows, token)
            : One(session, options.Id, (await ofWinUI).Rows, (await ofNative).Rows);
    }

    private static async Task<ProfilerFindings> CountAsync(ProfilerSession session, List<WinUICompositionObject> winui,
        List<NativeCompositionObject> native, CancellationToken token)
    {
        if (winui.Count == 0 && native.Count == 0)
        {
            var missing = await GraphicsEvents.WhyMissingAsync(session, "new composition objects", token) ??
                "WinUI created no composition objects in this time.";
            return new()
            {
                Rows = [],
                Unavailable = session.Capture.Mode == PerfProfileModes.Attach
                    ? missing + " Recordings made as administrator have those of DirectComposition, for every WinUI version."
                    : missing,
            };
        }
        // DirectComposition only numbers its types. Objects that WinUI created at the same moment tell which type a number is.
        var names = winui.Where(item => item.ResourceType is not null).GroupBy(item => item.ResourceType!.Value)
            .Where(type => type.Count() > 1 && type.All(item => item.ResourceName == type.First().ResourceName))
            .ToDictionary(type => type.Key, type => Name(type.First().ResourceName));
        var ofWinUI = winui.GroupBy(item => Name(item.ResourceName))
            .Select(type => new CompositionCountRow(WinUI, type.Key, null, type.Count(), null));
        var ofNative = native.GroupBy(item => item.ResourceType)
            .Select(type => new CompositionCountRow(Native, type.Key is { } number ? names.GetValueOrDefault(number) : null, type.Key,
                type.Count(item => item.CreationMilliseconds is not null), type.Count(item => item.ReleaseMilliseconds is not null)));
        List<string> limitations = [];
        if (names.Count > 0)
        {
            limitations.Add("DirectComposition only numbers its types. Their names are inferred from what WinUI created at the same moment.");
        }
        else if (winui.Count == 0)
        {
            limitations.Add("DirectComposition only numbers its types. " + (await GraphicsEvents.WhyMissingAsync(session, "their names", token) ??
                "WinUI reported no objects in this time that would tell their names."));
        }
        limitations.Add(NoLeak);
        return new()
        {
            Rows = [.. ofWinUI.OrderByDescending(type => type.Created), .. ofNative.OrderByDescending(type => type.Created)],
            Limitations = [.. limitations],
        };
    }

    private static ProfilerFindings One(ProfilerSession session, string id, List<WinUICompositionObject> winui, List<NativeCompositionObject> native)
    {
        if (native.Count == 0)
        {
            throw new ArgumentException($"No recorded composition object is {id}. List them with --view composition --family native.");
        }
        return new()
        {
            Rows = [.. native.Select(item => Row(session, item)), .. winui.Select(item => Row(session, item))],
            Limitations = winui.Count == 0
                ? [NoLeak]
                : ["That WinUI's object is the same one is inferred. It was created at the same moment on the same thread.", NoLeak],
        };
    }

    private static CompositionObjectRow Row(ProfilerSession session, NativeCompositionObject item) => new(Id(item.NativeResourceId), Native,
        null, item.ResourceType, session.ToCapture(item.CreationMilliseconds), session.ToCapture(item.ReleaseMilliseconds), null);

    private static CompositionObjectRow Row(ProfilerSession session, WinUICompositionObject item) => new(
        item.NativeResourceId is { } id ? Id(id) : null, WinUI, Name(item.ResourceName), item.ResourceType,
        session.ToCapture(item.WinUIMilliseconds), session.ToCapture(item.ReleaseMilliseconds), item.ThreadId);

    private static string Id(long number) => "n" + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Turns <c>Composition.SpriteVisual</c> into <c>SpriteVisual</c>.</summary>
    private static string Name(string resource) => resource[(resource.LastIndexOf('.') + 1)..];

    private static Task<RowsAnswer<NativeCompositionObject>> AskNativeAsync(ProfilerSession session, string[] options, CancellationToken token) =>
        AskAsync(session, Native, options, ProfilerAnswersContext.Default.RowsAnswerNativeCompositionObject, token);

    private static Task<RowsAnswer<WinUICompositionObject>> AskWinUIAsync(ProfilerSession session, string[] options, CancellationToken token) =>
        AskAsync(session, WinUI, options, ProfilerAnswersContext.Default.RowsAnswerWinUICompositionObject, token);

    private static Task<T> AskAsync<T>(ProfilerSession session, string family, string[] options, JsonTypeInfo<T> type, CancellationToken token) =>
        session.AskAsync("composition", ["--view", family, .. options], type, null, token);
}
