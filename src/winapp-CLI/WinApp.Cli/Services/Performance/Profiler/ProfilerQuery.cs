// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Collections;
using System.Text;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What a view found, before <see cref="ProfilerQuery"/> cuts it to one page.</summary>
internal sealed class ProfilerFindings
{
    /// <summary>All rows, or only the requested page when <see cref="Total"/> is set.</summary>
    public required IReadOnlyList<ProfilerRow> Rows { get; init; }
    public long? Total { get; init; }
    /// <summary>The part of the recording the rows are about; null for the whole recording.</summary>
    public PerfRange? Range { get; init; }
    public LaunchSummary? Launch { get; init; }
    public ExplainSummary? Explain { get; init; }
    public CpuSummary? Cpu { get; init; }
    public WaitsSummary? Waits { get; init; }
    public AnimationsSummary? Animations { get; init; }
    public StoryboardRow? Storyboard { get; init; }
    public ObjectRow? Object { get; init; }
    public SnapshotSummary? Snapshot { get; init; }
    public SnapshotNodeDetails? Node { get; init; }
    /// <summary>Why the recording can't answer the question.</summary>
    public string? Unavailable { get; init; }
    public string[] Limitations { get; set; } = [];
}

/// <summary>The views of <c>winapp perf analyze</c> that WinUI Profiler answers.</summary>
internal sealed class ProfilerQuery(ProfilerSessions sessions, SnapshotViews snapshots)
{
    /// <param name="Options">The options the view takes besides <c>--limit</c>, <c>--offset</c> and <c>--max-bytes</c>.</param>
    /// <param name="NeedsFrameIds">Whether its answer names frames the way winapp's other views do.</param>
    /// <param name="Read">Null for the views that don't need the recording's events. <see cref="SnapshotViews"/> answers them.</param>
    private sealed record View(string[] Options, bool NeedsFrameIds,
        Func<ProfilerSession, PerfQueryOptions, CancellationToken, Task<ProfilerFindings>>? Read)
    {
        /// <summary>What <c>--sort</c> accepts.</summary>
        public string[] Sorts { get; init; } = [];
        /// <summary>Refuses option values the view can't use.</summary>
        public Action<PerfQueryOptions>? Validate { get; init; }
        /// <summary>Whether a recording has what the view shows. Null when every recording does.</summary>
        public Func<PerfCaptureDocument, bool>? IsRecorded { get; init; }
        /// <summary>Refuses recordings the view can't answer for.</summary>
        public Action<PerfCaptureDocument>? Check { get; init; }
    }

    private static readonly string[] Range = ["--from-ms", "--to-ms", "--from-marker", "--to-marker"];
    private static readonly string[] Symbols = ["--symbols", "--symbol-path"];

    private static readonly Dictionary<string, View> Views = new(StringComparer.Ordinal)
    {
        ["launch"] = new([], true, LaunchView.ReadAsync) { IsRecorded = LaunchView.IsRecorded, Check = LaunchView.Check },
        ["explain"] = new(["--id", "--thread", "--min-frame-ms", .. Symbols, .. Range], true, ExplainView.ReadAsync) { Validate = ExplainView.Validate },
        ["cpu"] = new(["--id", "--thread", "--filter", "--sort", "--depth", .. Symbols, .. Range], false, CpuView.ReadAsync)
        {
            Sorts = ["self", "inclusive"],
            IsRecorded = HasFunctions,
            Validate = CpuView.Validate,
        },
        ["waits"] = new(["--id", "--thread", .. Symbols, .. Range], true, WaitsView.ReadAsync)
        {
            IsRecorded = capture => capture.Waits == true,
            Validate = WaitsView.Validate,
        },
        ["dlls"] = new(["--filter", "--sort", .. Range], false, DllsView.ReadAsync)
        {
            Sorts = [DllsView.DiskReads],
            IsRecorded = capture => capture.Imported?.DllLoads ?? HasFunctions(capture),
        },
        ["regions"] = new(["--id", "--thread", .. Range], true, RegionsView.ReadAsync) { Validate = RegionsView.Validate },
        ["objects"] = new(["--id", "--element", "--family", "--type", "--filter"], false, ObjectsView.ReadAsync) { Validate = ObjectsView.Validate },
        ["raw-events"] = new(["--id", "--thread", "--family", "--filter", .. Range], true, RawEventsView.ReadAsync) { Validate = RawEventsView.Validate },
        ["composition"] = new(["--id", "--family"], false, CompositionView.ReadAsync)
        {
            IsRecorded = capture => HasAny(capture, PerfProviders.DirectComposition, PerfProviders.XamlProfiler, PerfProviders.XamlProfilerEarlier),
            Validate = CompositionView.Validate,
        },
        ["textures"] = new(["--id", "--element", "--family"], false, TexturesView.ReadAsync)
        {
            IsRecorded = capture => HasAny(capture, PerfProviders.XamlProfiler, PerfProviders.XamlProfilerEarlier),
            Validate = TexturesView.Validate,
        },
        ["animations"] = new(["--id"], false, AnimationsView.ReadAsync)
        {
            IsRecorded = capture => HasAny(capture, PerfProviders.XamlProfiler, PerfProviders.XamlProfilerEarlier),
            Validate = AnimationsView.Validate,
        },
        ["snapshots"] = new([], false, null) { IsRecorded = HasSnapshots },
        ["tree"] = new(["--id", "--family", "--element", "--type", "--filter", "--depth"], false, null)
        {
            IsRecorded = HasSnapshots,
            Validate = SnapshotViews.ValidateTree,
        },
        ["tree-resources"] = new(["--id"], false, null) { IsRecorded = HasSnapshots },
    };

    public static IEnumerable<string> ViewNames => Views.Keys;

    public static bool Has(string view) => Views.ContainsKey(view);

    /// <summary>The views that have something to show for a recording.</summary>
    public static IEnumerable<string> ViewsOf(PerfCaptureDocument capture) =>
        Views.Where(view => view.Value.IsRecorded?.Invoke(capture) ?? true).Select(view => view.Key);

    private static bool HasFunctions(PerfCaptureDocument capture) => capture.Stacks == PerfStackModes.All;

    private static bool HasSnapshots(PerfCaptureDocument capture) => capture.Snapshots is { Count: > 0 };

    private static bool HasAny(PerfCaptureDocument capture, params Guid[] sources) =>
        capture.Providers.Any(provider => sources.Contains(provider.Id));

    /// <param name="sortGiven">Whether the user gave <c>--sort</c>, which has a default value.</param>
    public static void Validate(PerfQueryOptions options, bool sortGiven)
    {
        var view = Views[options.View];
        if (options.Limit is < 1 or > 100 || options.Offset < 0 || options.MaxBytes is < 4096 or > 1048576)
        {
            throw new ArgumentException("--limit must be 1-100, --offset 0 or more, and --max-bytes 4096-1048576.");
        }
        (string Name, bool Given)[] all =
        [
            ("--id", options.Id is not null),
            ("--element", options.Element is not null),
            ("--thread", options.Thread is not null),
            ("--from-ms", options.FromMs is not null),
            ("--to-ms", options.ToMs is not null),
            ("--from-marker", options.FromMarker is not null),
            ("--to-marker", options.ToMarker is not null),
            ("--min-frame-ms", options.MinFrameMs is not null),
            ("--family", options.Family is not null),
            ("--type", options.Type is not null),
            ("--filter", options.Filter is not null),
            ("--depth", options.Depth is not null),
            ("--provider", options.Provider is not null),
            ("--event", options.Event is not null),
            ("--sort", sortGiven),
            ("--symbols", options.Symbols),
            ("--symbol-path", options.SymbolPath is not null),
        ];
        foreach (var (name, given) in all)
        {
            if (given && !view.Options.Contains(name))
            {
                throw new ArgumentException($"{name} does not apply to --view {options.View}.");
            }
        }
        if (sortGiven && !view.Sorts.Contains(options.Sort))
        {
            throw new ArgumentException($"--sort must be {string.Join(" or ", view.Sorts)} with --view {options.View}.");
        }
        if (options is { FromMs: not null, FromMarker: not null } or { ToMs: not null, ToMarker: not null })
        {
            throw new ArgumentException("Give each end of the time range once, in milliseconds or as a marker.");
        }
        if (options.MinFrameMs is { } minimum && !(double.IsFinite(minimum) && minimum >= 0))
        {
            throw new ArgumentException("--min-frame-ms must be 0 or more.");
        }
        if (options.SymbolPath is not null && string.IsNullOrWhiteSpace(options.SymbolPath))
        {
            throw new ArgumentException("--symbol-path must name a folder or a symbol server.");
        }
        view.Validate?.Invoke(options);
    }

    /// <summary>Whether the rows belong together, so that a page of ten would show too little.</summary>
    internal static bool NeedsLongPages(PerfQueryOptions options) => options.View switch
    {
        "launch" or "snapshots" or "tree" or "tree-resources" => true,
        "cpu" => options.Depth is not null || options.Filter is not null,
        "composition" => options.Family is null,
        _ => false,
    };

    public async Task<ProfilerResult> ExecuteAsync(string directory, PerfQueryOptions options, bool json, CancellationToken token)
    {
        var view = Views[options.View];
        if (view.Read is not { } read)
        {
            return await snapshots.ExecuteAsync(directory, options, json, token);
        }
        var capture = PerfCaptureDocument.Load(directory);
        view.Check?.Invoke(capture);
        // A wrong marker shouldn't cost the time to read the recording.
        _ = SelectedRange(capture, options, new(double.MinValue, double.MaxValue));
        await using var session = await sessions.OpenAsync(capture, view.NeedsFrameIds, json, token);
        await ProfilerSymbols.AddAsync(session, options, json, token);
        var findings = await read(session, options, token);
        if (session.HasOlderEvents && findings is { Range: null, Unavailable: null })
        {
            findings.Limitations = [.. findings.Limitations,
                "The recorder replaced many events from before 0 ms. What is left of them is included here."];
        }
        return Page(findings, options, session.Capture.Id, session.Whole, session.Coverage, session.StillRecording, session.Capture.WinUIFolder);
    }

    /// <summary>One page of what a view found, no longer than the options allow.</summary>
    internal static ProfilerResult Page(ProfilerFindings findings, PerfQueryOptions options, string? captureId, PerfRange? whole,
        PerfCoverage coverage, bool stillRecording, string? winUIFolder = null)
    {
        var rows = findings.Total is null ? findings.Rows.Skip(options.Offset).Take(options.Limit).ToList() : [.. findings.Rows];
        var total = (int)Math.Min(findings.Total ?? findings.Rows.Count, int.MaxValue);
        var result = new ProfilerResult
        {
            CaptureId = captureId,
            View = options.View,
            Range = findings.Range ?? whole,
            WinUIFolder = winUIFolder,
            Coverage = coverage,
            StillRecording = stillRecording ? true : null,
            Unavailable = findings.Unavailable,
            Launch = findings.Launch,
            Explain = findings.Explain,
            Cpu = findings.Cpu,
            Waits = findings.Waits,
            Animations = findings.Animations,
            Storyboard = findings.Storyboard,
            Object = findings.Object,
            Snapshot = findings.Snapshot,
            Node = findings.Node,
            Rows = rows,
            Total = total,
            Offset = options.Offset,
            NextOffset = options.Offset + rows.Count < total && rows.Count > 0 ? options.Offset + rows.Count : null,
            Limitations = findings.Limitations,
        };
        Fit(result, options.MaxBytes);
        return result;
    }

    /// <summary>The part of the recording the options select, on the clock of winapp's other views.</summary>
    internal static PerfRange SelectedRange(PerfCaptureDocument capture, PerfQueryOptions options, PerfRange whole)
    {
        var from = PerfQuery.Marker(capture, options.FromMarker) ?? options.FromMs ?? whole.FromMs;
        var to = PerfQuery.Marker(capture, options.ToMarker) ?? options.ToMs ?? whole.ToMs;
        return double.IsFinite(from) && double.IsFinite(to) && from <= to
            ? new(from, to)
            : throw new ArgumentException("The time range must be finite and ordered.");
    }

    internal static void Fit(ProfilerResult result, int maxBytes)
    {
        maxBytes -= Encoding.UTF8.GetByteCount(Environment.NewLine);
        IList?[] lists = [result.Explain?.AppFunctions, result.Explain?.HottestFunctions, result.Waits?.CriticalPath, result.Storyboard?.Animations];
        while (JsonSerializer.SerializeToUtf8Bytes(result, ProfilerResultContext.Default.ProfilerResult).Length > maxBytes)
        {
            // The longest list gives way first. Only the rows have another page.
            if (lists.MaxBy(list => list?.Count ?? 0) is { Count: > 1 } longest && longest.Count >= result.Rows.Count)
            {
                longest.RemoveAt(longest.Count - 1);
            }
            else if (result.Rows.Count > 1)
            {
                result.Rows.RemoveAt(result.Rows.Count - 1);
                result.NextOffset = result.Offset + result.Rows.Count;
            }
            else
            {
                throw new ArgumentException("The query envelope cannot fit --max-bytes; increase the budget or narrow the query.");
            }
            result.ByteBudgetLimited = true;
        }
    }
}
