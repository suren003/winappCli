// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand : Command, IShortDescription
{
    public string ShortDescription => "Record WinUI timings, GC context, and process counters";

    public PerfCommand(PerfCaptureService service, SnapshotService snapshots, ProfilerQuery profiler, CompareService comparison,
        PerfImporter importer, PrivateWinUI privateWinUI, ProfilerDesktopApp desktopApp, IUiTargetResolver targetResolver,
        IAppLauncherService launcher, IAnsiConsole console)
        : base("perf", "Record a WinUI 3 app's ETW events, app-side composition activity, and process resource counters, then query compact offline performance evidence. Recording a running app needs no elevation; recording an app's launch (--launch), functions (--stacks all) or waits (--waits) does. The recorded trace.etl holds texts from the app, including what is typed into text boxes; elapsed timings are not CPU/GPU measurements or display latency.")
    {
        Options.Add(WinAppRootCommand.JsonOption);
        SetAction(parse =>
        {
            EmitError(parse.GetValue(WinAppRootCommand.JsonOption), "invalid_arguments",
                "Choose a perf operation: start, status, mark, snapshot, stop, analyze, compare, import, or open.");
            return 1;
        });
        Subcommands.Add(CreateStart(service, privateWinUI, targetResolver, launcher, console));

        foreach (var operation in new[] { "status", "mark", "stop" })
        {
            var command = new Command(operation, operation switch
            {
                "status" => "Read current or final capture status. Readiness is not proof of decoded coverage.",
                "mark" => "Record a uniquely named marker using the worker's QPC clock.",
                _ => "Finalize an owned capture without closing the app; repeated stops are safe.",
            });
            var id = new Argument<string>("capture-id") { Description = "ID returned by perf start." };
            var name = new Option<string>("--name") { Description = "Unique marker name (1-128 characters).", Required = true };
            command.Arguments.Add(id);
            if (operation == "mark")
            {
                command.Options.Add(name);
            }
            if (operation == "status")
            {
                command.Options.Add(FollowOption);
            }
            Configure(command);
            command.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
            {
                var markerName = operation == "mark" ? parse.GetRequiredValue(name) : null;
                var capture = operation == "status" && parse.GetValue(FollowOption)
                    ? await FollowAsync(service, console, parse.GetRequiredValue(id), parse.GetValue(WinAppRootCommand.JsonOption), token)
                    : await service.ControlAsync(parse.GetRequiredValue(id), operation, markerName, token);
                if (capture is null)
                {
                    return 0;
                }
                PrintCapture(capture, parse.GetValue(WinAppRootCommand.JsonOption), console, operation, markerName);
                if (capture.State == "failed")
                {
                    EmitError(parse.GetValue(WinAppRootCommand.JsonOption), "capture_incomplete", capture.Error ?? "Capture failed.", true);
                    return 1;
                }
                return 0;
            }));
            Subcommands.Add(command);
        }
        Subcommands.Add(CreateSnapshotCommand(snapshots, targetResolver, console));

        var analyze = new Command("analyze", "Answer questions about a recording from its capture directory. The answers are kept there, and the ETL files stay as they are. Some views use WinUI Profiler (see --view), which winapp builds once after you allow it. A partial answer returns a nonzero exit code.");
        var directory = new Argument<string>("directory") { Description = "Capture directory containing capture.json and its ETL files, or a snapshot file from perf snapshot --output." };
        var view = new Option<string>("--view") { Description = "summary, parsing, elements, element, frames, hotspots, events, calls, call, gc, resources, or components (Microsoft.UI.Reactor apps). These use WinUI Profiler: launch, explain, cpu, waits, dlls, regions, objects, raw-events, composition, textures, animations, snapshots, tree, or tree-resources. The default for a snapshot file is tree.", DefaultValueFactory = _ => "summary" };
        var limit = new Option<int>("--limit") { Description = "Rows per page, 1-100. The default is 100 for --view launch, snapshots, tree, and tree-resources, for --view cpu with --depth or --filter, and for --view composition without --family.", DefaultValueFactory = _ => 10 };
        var offset = new Option<int>("--offset") { Description = "Zero-based row offset.", DefaultValueFactory = _ => 0 };
        var maxBytes = new Option<int>("--max-bytes") { Description = "Whole JSON response byte budget, 4096-1048576.", DefaultValueFactory = _ => 16384 };
        var from = new Option<double?>("--from-ms") { Description = "Range start relative to capture readiness." };
        var to = new Option<double?>("--to-ms") { Description = "Range end relative to capture readiness." };
        var fromMarker = new Option<string?>("--from-marker") { Description = "Range start at a recorded marker." };
        var toMarker = new Option<string?>("--to-marker") { Description = "Range end at a recorded marker." };
        var elementId = new Option<string?>("--id") { Description = "ID from this capture: an element for --view element, a call for --view call, a frame (c11) or region (r262) for --view explain, cpu, waits, or raw-events, a region for --view regions, an object (o17) for --view objects, a composition object (n34) for --view composition, a texture (t374) for --view textures, a storyboard (a7) for --view animations, a snapshot (s1; default: the newest) for --view tree or tree-resources, or optionally an interval for --view gc." };
        var type = new Option<string?>("--type") { Description = "Part of an observed type name for --view elements, element, objects, or tree." };
        var elementFilter = new Option<string?>("--element") { Description = "Trace-local element ID for --view events, or an element's address in the app, such as 0x22E82A10B40, for --view objects or textures. --view textures also accepts its ID (o17). For --view tree, the ID of a node, to see its properties and what is inside it." };
        var filter = new Option<string?>("--filter") { Description = "Part of a function's name for --view cpu, to see what called it and what it called; of a DLL's path for --view dlls; of an x:Name for --view objects or tree; or of an event name for --view raw-events." };
        var thread = new Option<uint?>("--thread") { Description = "Restrict to an ETW thread ID." };
        var provider = new Option<string?>("--provider") { Description = "Provider GUID for the events view." };
        var eventFilter = new Option<string?>("--event") { Description = "Exact event name or evidence ID for the events view." };
        var sort = new Option<string>("--sort") { Description = "Ranking: self, inclusive, or count for summary/elements/components; self or inclusive for cpu; disk-reads for dlls; duration for gc.", DefaultValueFactory = _ => "self" };
        var depth = new Option<int?>("--depth") { Description = "Expansion depth, 0-4 for --view call (default 2) and element (default 0), which show instrumented operations. 1-64 for --view cpu, to see its functions as a tree of calls. 0-64 for --view tree (default: all levels, or 1 with --element)." };
        var family = new Option<string?>("--family") { Description = "Exact operation family for --view calls, for example layout, frames, composition, input, or initialization; element or visual for --view objects; xaml, composition, or other for --view raw-events; winui or native for --view composition; textures, surfaces, or shared for --view textures; xaml (elements, the default) or composition (visuals) for --view tree." };
        var symbols = new Option<bool>("--symbols") { Description = "Download the names of Windows, WinUI, and .NET functions for --view cpu, waits, and explain --id from the Microsoft Symbol Server, and look for the app's own symbol files (PDBs) next to its exe. The capture keeps the names." };
        var symbolPath = new Option<string?>("--symbol-path") { Description = "Folders or symbol servers with more symbol files, separated by semicolons. Also works without --symbols, and then downloads nothing from Microsoft." };
        var minFrameMs = new Option<double?>("--min-frame-ms") { Description = "Minimum complete Frame or Reactor render-pass duration for --view hotspots (default: 16.67 ms), or minimum duration to list for --view explain (default: 0)." };
        analyze.Arguments.Add(directory);
        foreach (var option in new Option[] { view, limit, offset, maxBytes, from, to, fromMarker, toMarker,
            elementId, type, elementFilter, filter, thread, provider, eventFilter, sort, depth, family, minFrameMs, symbols, symbolPath })
        {
            analyze.Options.Add(option);
        }
        Configure(analyze);
        analyze.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var options = new PerfQueryOptions(parse.GetRequiredValue(view), parse.GetValue(limit), parse.GetValue(offset),
                parse.GetValue(maxBytes), parse.GetValue(from), parse.GetValue(to), parse.GetValue(fromMarker),
                parse.GetValue(toMarker), parse.GetValue(elementId), parse.GetValue(type), parse.GetValue(elementFilter),
                parse.GetValue(thread), parse.GetValue(provider), parse.GetValue(eventFilter), parse.GetRequiredValue(sort),
                parse.GetValue(depth), parse.GetValue(family), parse.GetValue(minFrameMs), parse.GetValue(filter),
                parse.GetValue(symbols), parse.GetValue(symbolPath));
            var sortGiven = parse.GetResult(sort) is { Implicit: false };
            options = SnapshotViews.ForFile(parse.GetRequiredValue(directory), options, parse.GetResult(view) is { Implicit: false });
            if (ProfilerQuery.Has(options.View))
            {
                ProfilerQuery.Validate(options, sortGiven);
                if (ProfilerQuery.NeedsLongPages(options) && parse.GetResult(limit) is not { Implicit: false })
                {
                    options = options with { Limit = 100 };
                }
                return await PrintProfilerViewAsync(parse, profiler, console, parse.GetRequiredValue(directory), options, token);
            }
            PerfQuery.Validate(options);
            if (sortGiven &&
                !(options.View is "summary" or "elements" or "element" or "components" && options.Sort is "self" or "inclusive" or "count") &&
                !(options.View == "gc" && options.Sort == "duration"))
            {
                throw new ArgumentException("--sort accepts self/inclusive/count for summary, element, and component rankings, or duration for GC. Calls, frames, and hotspots are longest-first; events and unsorted GC intervals are chronological.");
            }
            var result = options.View == "resources"
                ? PerfQuery.ExecuteResources(PerfCaptureDocument.Load(parse.GetRequiredValue(directory)), options)
                : PerfQuery.Execute(PerfAnalysisStore.Open(parse.GetRequiredValue(directory), token), options);
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            if (json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(result, PerfJsonContext.Default.PerfQueryResult));
            }
            else
            {
                var threadDescription = result.PrimaryUiThread is { } primaryThread
                    ? $", primary UI thread {primaryThread}"
                    : "";
                console.MarkupLineInterpolated($"[dim]Capture {result.CaptureId}: {result.View}{threadDescription}, {result.Range.FromMs:F2}-{result.Range.ToMs:F2} ms[/]");
                PrintWinUIFolder(console, result.WinUIFolder);
                if (result.DirectCompositionProvider is { } composition &&
                    (options.View == "summary" || options.Family == "composition" ||
                        options.Provider is not null && Guid.Parse(options.Provider) == PerfProviders.DirectComposition))
                {
                    console.WriteLine($"DirectComposition provider: {composition.State}. {composition.Error}");
                }
                if (result.ProcessResources is { } processResources)
                {
                    PrintResources(console, processResources);
                }
                if (result.WindowExperience is { } window)
                {
                    WriteSection(console, "Window experience");
                    if (window.Status == "not-recorded")
                    {
                        console.WriteLine("Window evidence was not recorded for this capture.");
                    }
                    else if (window.Status == "not-observed")
                    {
                        console.WriteLine("No target top-level window was observed in the selected range.");
                    }
                    else
                    {
                        console.WriteLine($"First window observed: {Timing(window.FirstWindowObservedMs)} ms");
                        console.WriteLine($"First visible observation: {Timing(window.FirstVisibleMs)} ms");
                        console.WriteLine($"First responsive observation: {Timing(window.FirstResponsiveMs)} ms");
                        console.WriteLine(
                            $"Response delays: {window.ResponseDelayCount}; " +
                            $"longest sampled interval: {Timing(window.LongestObservedResponseDelayMs)} ms; " +
                            $"unrecovered: {window.UnrecoveredResponseDelayCount}");
                        console.WriteLine(
                            $"Sampling cadence: {window.RequestedCadenceMs} ms; " +
                            $"response-probe timeout: {window.ProbeTimeoutMs} ms");
                        if (window.ProbeErrorCount > 0)
                        {
                            console.WriteLine($"Response probe errors: {window.ProbeErrorCount}");
                        }
                        if (window.ResponseDelays.Count > 0)
                        {
                            console.WriteLine("Longest sampled response intervals (times relative to recording readiness):");
                            foreach (var delay in window.ResponseDelays)
                            {
                                console.WriteLine(FormattableString.Invariant(
                                    $"  {delay.FromMs:F3}-{delay.ToMs:F3} ms ({delay.DurationMs:F3} ms); window {delay.WindowHandle}; thread {delay.ThreadId}; {(delay.Recovered ? "recovered" : "unrecovered")} ({delay.EndReason})"));
                                if (delay.FromMs != delay.ObservedFromMs || delay.ToMs != delay.ObservedToMs)
                                {
                                    console.WriteLine(FormattableString.Invariant(
                                        $"    Observed span: {delay.ObservedFromMs:F3}-{(delay.ObservedToMs is { } end ? end.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) : "not recovered")} ms; clipped to the selected range."));
                                }
                            }
                            console.WriteLine("Use --from-ms and --to-ms with an interval above to query its XAML/GC evidence.");
                        }
                        if (window.ResponseDelaysOmitted > 0)
                        {
                            console.WriteLine($"{window.ResponseDelaysOmitted} more response intervals; narrow the time range or increase --max-bytes.");
                        }
                    }
                }
                if (result.Activity is { } activity)
                {
                    WriteSection(console, "Observed UI-thread activity");
                    console.MarkupLine("[dim]Elapsed occupancy, not CPU utilization[/]");
                    console.MarkupLineInterpolated($"[grey]{"Category",-28} {"Observed ms",11} {"Range %",8}[/]");
                    foreach (var category in activity)
                    {
                        console.WriteLine($"{category.Category,-28} {category.ObservedMs,11:F3} {(category.RangePercent is { } percent ? percent.ToString("F1") : "n/a"),8}");
                    }
                    if (result.ParsingResources is { Count: > 0 } resources)
                    {
                        WriteSection(console, "Parsing by resource");
                        console.MarkupLineInterpolated($"[grey]{"Resource",-42} {"Observed ms",11} {"Count",7}[/]");
                        foreach (var resource in resources)
                        {
                            console.WriteLine($"{ResourceLabel(resource.Resource, 42),-42} {resource.ObservedMs,11:F3} {resource.Count,7}");
                        }
                        if (result.ParsingResourcesOmitted is > 0)
                        {
                            console.WriteLine($"{result.ParsingResourcesOmitted} more resources; use --view parsing for the complete pageable list.");
                        }
                    }
                    WriteSection(console, "Detailed summary");
                }
                if (result.ReactorPasses is { } passes)
                {
                    WriteSection(console, "Reactor render passes");
                    console.WriteLine($"{Passes(passes.Count)}, {passes.TotalMs:F3} ms total; mean={Timing(passes.MeanMs)}; max={Timing(passes.MaxMs)}; p95={Timing(passes.P95Ms)} ms");
                    if (passes.LongestPasses.Count > 0)
                    {
                        console.WriteLine("Longest passes (expand with --view call --id <id>):");
                        foreach (var pass in passes.LongestPasses)
                        {
                            console.WriteLine($"  {pass.Id} {pass.DurationMs:F3} ms" +
                                (ReactorPassRequest(pass.RequesterId, pass.RequesterName, pass.RequestCount) is { } request ? "; " + request : ""));
                        }
                    }
                    if (passes.Requesters is { } requesters)
                    {
                        console.WriteLine("Passes requested by:" + (requesters.Count == 0 ? " no component" : ""));
                        foreach (var requester in requesters)
                        {
                            console.WriteLine($"  {requester.Name}: {Passes(requester.Passes)} ({requester.TotalMs:F3} ms), " +
                                RendersPerPass(requester.Renders, requester.Passes) +
                                (requester.WastedRenders is { } wastedRenders ? $" ({PerPass(wastedRenders, requester.Passes)} wasted)" : ""));
                        }
                        if (passes.UnrequestedPasses is > 0 and var unrequested)
                        {
                            console.WriteLine($"  not requested by a component: {Passes(unrequested)}");
                        }
                    }
                    if (passes.ReconcileEdits is { } edits)
                    {
                        console.WriteLine("Reconcile edits: " + string.Join(", ", edits.Select(edit => $"{edit.Key} {edit.Value}")));
                    }
                    if (passes.WastedWork is { } waste)
                    {
                        console.WriteLine($"Updates that changed nothing: {waste.WastedRenders} of {waste.Updates}; " +
                            (waste.MemoHitRate is { } hitRate
                                ? $"memo hit rate {Percent(hitRate)} ({waste.MemoSkips} skipped, {waste.MemoMisses} rendered past the memo); "
                                : "no memo gate ran; ") +
                            $"setState calls in renders and effects: {waste.StateSets}");
                        foreach (var insight in waste.Insights)
                        {
                            console.WriteLine(insight.Kind == "wasted-renders"
                                ? $"  Wasted renders: {insight.Component}, {insight.WastedRenders} of {insight.Updates} updates changed nothing"
                                : $"  SetState fan-out: {insight.Component}, {insight.MaxStateSets} setState calls in one render or effects run ({insight.StateSets} in range)");
                        }
                    }
                    if (passes.OutsidePassReconciles > 0)
                    {
                        console.WriteLine($"Rows reconciled outside a pass (for example, virtualized list realization): {passes.OutsidePassReconciles}, {passes.OutsidePassReconcileMs:F3} ms");
                    }
                    WriteSection(console, "Components");
                }
                var columnHeaders = result.View == "resources"
                    ? ResourceHeader
                    : result.View == "parsing"
                    ? $"{"Resource",-42} {"Observed ms",11} {"Count",7}"
                    : result.View == "components"
                    ? $"{"Component",-42} {"Inclusive",9} {"Exclusive",10} {"Renders",9}"
                    : $"{"Operation / element",-42} {"Elapsed ms",9} {"Exclusive",10} {"Elem self",9}";
                console.MarkupLineInterpolated($"[grey]{columnHeaders}[/]");
                foreach (var row in result.Rows)
                {
                    if (row.ResourceSample is { } sample)
                    {
                        console.WriteLine(ResourceRow(row.TimeMs, sample));
                        continue;
                    }
                    if (result.View == "parsing")
                    {
                        console.WriteLine($"{ResourceLabel(row.Name ?? row.Id, 42),-42} {row.InclusiveMs,11:F3} {row.Count,7}");
                        continue;
                    }
                    if (row.Kind == "component")
                    {
                        console.WriteLine($"{ResourceLabel(row.Name ?? row.Id, 42),-42} {Timing(row.InclusiveMs),9} {Timing(row.ExclusiveMs),10} {row.Count,9}");
                        console.WriteLine($"  mean={Timing(row.MeanMs)}; max={Timing(row.MaxMs)}; p95={Timing(row.P95Ms)} ms; instances={row.Instances}; elements created={row.CreatedElements}");
                        if (row.Reasons is { Count: > 0 } reasons)
                        {
                            console.WriteLine("  reasons: " + string.Join(", ", reasons.Select(reason => $"{reason.Key} {reason.Value}")));
                        }
                        if (row.CallSites is { Length: > 0 } sites)
                        {
                            console.WriteLine("  created at: " + string.Join(", ", sites));
                        }
                        if (row.WastedRenders is { } wasted)
                        {
                            console.WriteLine($"  changed nothing={wasted}; " +
                                (row.MemoHitRate is { } hitRate ? $"memo hit rate={Percent(hitRate)} ({row.MemoSkips} skipped, {row.MemoMisses} rendered past the memo); " : "") +
                                $"setState calls={row.StateSets} (max {row.MaxStateSets} in one run)");
                        }
                        if (row.BoundaryOverlaps is > 0)
                        {
                            console.WriteLine($"  boundary overlaps={row.BoundaryOverlaps}; clipped overlap={Timing(row.ClippedOverlapMs)} ms");
                        }
                        if (row.Evidence.Length > 0)
                        {
                            console.WriteLine("  evidence: " + string.Join(", ", row.Evidence));
                        }
                        continue;
                    }
                    var indent = new string(' ', (row.Depth ?? 0) * 2);
                    var label = indent + row.Id + " " +
                        (row.Name ?? row.Event?.Name ?? row.Element?.Type);
                    if (label.Length > 42)
                    {
                        label = label[..39] + "...";
                    }
                    console.WriteLine($"{label,-42} {Timing(row.InclusiveMs),9} {Timing(row.ExclusiveMs),10} {Timing(row.SelfMs),9}");
                    if (row.Call is { } call)
                    {
                        console.WriteLine($"{indent}  thread {call.Thread}, {call.Status}, parent {call.ParentCallId ?? "none"}, {row.ChildCount?.ToString() ?? "unknown"} children");
                        if (ReactorDetail(call.Name, call.Attributes) is { } reactorDetail)
                        {
                            console.WriteLine($"{indent}  {reactorDetail}");
                        }
                        if (row.ClippedOverlapMs != call.DurationMs)
                        {
                            console.WriteLine($"{indent}  overlap with query: {Timing(row.ClippedOverlapMs)} ms");
                        }
                    }
                    if (row.Element is { } element)
                    {
                        console.WriteLine($"{indent}  {element.Id} {element.Type ?? "type not observed"} {element.Source}:{element.Line}" +
                            (element.Component is { } component
                                ? $" (created by Reactor component {component}" +
                                    (element.ComponentCallSite is { } site ? $" at {site})" : ")")
                                : ""));
                    }
                    if (result.View != "summary" && row.Count is { } count)
                    {
                        console.WriteLine($"  count={count}; mean={Timing(row.MeanMs)}; max={Timing(row.MaxMs)}; p95={Timing(row.P95Ms)} ms");
                    }
                    if (row.BoundaryOverlaps is > 0)
                    {
                        console.WriteLine($"  boundary overlaps={row.BoundaryOverlaps}; clipped overlap={Timing(row.ClippedOverlapMs)} ms");
                    }
                    if (row.Event is { } perfEvent)
                    {
                        console.WriteLine($"  time={perfEvent.TimeMs:F3} ms; phase={perfEvent.Phase}; thread={perfEvent.Thread}");
                        if (perfEvent.Fields.Count > 0)
                        {
                            console.WriteLine("  fields: " + string.Join(", ",
                                perfEvent.Fields.OrderBy(field => field.Key, StringComparer.Ordinal)
                                    .Select(field => field.Key + "=" + field.Value)));
                        }
                    }
                    if (row.GcInterval is { } gc)
                    {
                        console.WriteLine($"  CLR instance={gc.ClrInstanceId}; status={gc.Status}; fully suspended={Timing(gc.FullySuspendedMs)} ms; clipped overlap={Timing(row.ClippedOverlapMs)} ms");
                    }
                    if (row.GcOverlap is { } overlap)
                    {
                        console.WriteLine($"  observed GC suspension overlap={overlap.ObservedOverlapMs:F3} ms; intervals={string.Join(", ", overlap.IntervalIds)}; omitted={overlap.OmittedIntervals}");
                    }
                    foreach (var operation in row.DominantOperations ?? [])
                    {
                        console.WriteLine($"{indent}  {operation.Id} {operation.Name} ({operation.Family}): {operation.DurationMs:F3} ms elapsed, {Timing(operation.ExclusiveMs)} ms exclusive");
                        if (ReactorDetail(operation.Name, operation.Attributes) is { } operationDetail)
                        {
                            console.WriteLine($"{indent}    {operationDetail}");
                        }
                        if (operation.Evidence.Length > 0)
                        {
                            console.WriteLine(indent + "    evidence: " + string.Join(", ", operation.Evidence));
                        }
                    }
                    if (result.View != "summary" && row.Evidence.Length > 0)
                    {
                        console.WriteLine(indent + "  evidence: " + string.Join(", ", row.Evidence));
                    }
                    if (row.DepthLimited)
                    {
                        console.WriteLine($"  More children: query --view call --id {row.Id} --depth 2.");
                    }
                }
                if (result.View is not ("summary" or "resources"))
                {
                    console.WriteLine($"GC coverage: {result.GcCoverage?.Availability}; selected-range complete={result.GcCoverage?.Complete}. {result.GcCoverage?.Error}");
                }
                console.WriteLine();
                console.MarkupLineInterpolated($"[dim]Returned {result.Returned}/{result.Total}[/]");
                WriteNextPage(parse, console, parse.GetRequiredValue(directory), result.NextOffset);
            }
            return CoverageExitCode(result.Coverage, json);
        }));
        Subcommands.Add(analyze);
        Subcommands.Add(CreateCompareCommand(comparison, console));
        Subcommands.Add(CreateImportCommand(importer, console));
        Subcommands.Add(CreateOpenCommand(desktopApp, console));
    }

    private static void WriteNextPage(ParseResult parse, IAnsiConsole console, string directory, int? nextOffset) =>
        WriteNextPage(parse, console, ["perf", "analyze", directory], nextOffset);

    /// <summary>Prints the same command with the offset of the next page.</summary>
    /// <param name="command">Its beginning, up to the options.</param>
    private static void WriteNextPage(ParseResult parse, IAnsiConsole console, string[] command, int? nextOffset)
    {
        if (nextOffset is not { } offset)
        {
            return;
        }
        List<string> arguments = [.. command];
        foreach (var option in parse.CommandResult.Command.Options.Where(option => option.Name != "--offset"))
        {
            if (parse.GetResult(option) is { Implicit: false } supplied)
            {
                arguments.Add(option.Name);
                arguments.AddRange(supplied.Tokens.Select(token => token.Value));
            }
        }
        arguments.Add("--offset");
        arguments.Add(offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteCommandLine(console, "Next page", arguments);
    }

    /// <summary>Writes a command to copy. It goes around the console's word wrap, which would cut it into pieces.</summary>
    private static void WriteCommandLine(IAnsiConsole console, string label, IEnumerable<string> arguments) =>
        console.Profile.Out.Writer.WriteLine($"{label}: winapp {string.Join(' ', arguments.Select(Quote))}");

    private static readonly System.Buffers.SearchValues<char> ShellCharacters = System.Buffers.SearchValues.Create("'&|;,()<>{}@#");

    /// <summary>
    /// Quotes an argument so that PowerShell passes it on unchanged. Function names and lists of folders can have characters
    /// that would otherwise start something else, such as a second command.
    /// </summary>
    internal static string Quote(string argument)
    {
        if (argument.AsSpan().IndexOfAny('`', '$') >= 0)
        {
            return $"'{argument.Replace("'", "''", StringComparison.Ordinal)}'";
        }
        var quoted = WindowsCommandLine.EscapeArgument(argument);
        if (quoted != argument || argument.AsSpan().IndexOfAny(ShellCharacters) < 0)
        {
            return quoted;
        }
        var backslashes = argument.Length - argument.TrimEnd('\\').Length;
        return $"\"{argument}{new string('\\', backslashes)}\"";
    }

    /// <summary>Says what is missing from a partial answer. Returns the command's exit code.</summary>
    private static int CoverageExitCode(PerfCoverage coverage, bool json)
    {
        if (coverage.Complete)
        {
            return 0;
        }
        var message = json
            ? "Partial evidence returned. See coverage.reasons and the capture/cache manifests."
            : "Results may be incomplete:" + Environment.NewLine +
                string.Join(Environment.NewLine, coverage.Reasons.Select(reason => "- " + reason));
        EmitError(json, "partial_data", message, true);
        return 1;
    }

    private static void Configure(Command command)
    {
        command.Options.Add(WinAppRootCommand.JsonOption);
        command.Options.Add(WinAppRootCommand.VerboseOption);
        command.Options.Add(WinAppRootCommand.QuietOption);
    }

    internal static void PrintResources(IAnsiConsole console, PerfResourceSummary resources)
    {
        WriteSection(console, "Process resources");
        console.MarkupLineInterpolated($"[dim]{resources.SampleCount} samples; {resources.Availability}; sampling failures: {resources.FailedSamples}[/]");
        if (resources.LastError is { } error)
        {
            console.WriteLine("Process counter error: " + error);
        }
        if (resources.First is not { } first || resources.Last is not { } last ||
            resources.MaximumObserved is not { } maximum)
        {
            return;
        }
        console.WriteLine($"Observed span: {resources.FirstSampleMs:F2}-{resources.LastSampleMs:F2} ms; CPU: {Timing(resources.TotalCpuMs)} ms (user {Timing(resources.UserCpuMs)}, kernel {Timing(resources.KernelCpuMs)}).");
        const string columns = "{0,-24} {1,12:F2} {2,12:F2} {3,14:F2}";
        console.WriteLine(TableRow(columns, "Metric", "First", "Last", "Observed max"));
        console.WriteLine(TableRow(columns, "Private MiB", MiB(first.PrivateBytes), MiB(last.PrivateBytes), MiB(maximum.PrivateBytes)));
        console.WriteLine(TableRow(columns, "Working set MiB", MiB(first.WorkingSetBytes), MiB(last.WorkingSetBytes), MiB(maximum.WorkingSetBytes)));
        console.WriteLine(TableRow(columns, "Private working set MiB", MiB(first.PrivateWorkingSetBytes), MiB(last.PrivateWorkingSetBytes), MiB(maximum.PrivateWorkingSetBytes)));
        console.WriteLine($"{"Threads",-24} {first.ThreadCount,12} {last.ThreadCount,12} {maximum.ThreadCount,14}");
        console.WriteLine($"{"Handles",-24} {first.HandleCount,12} {last.HandleCount,12} {maximum.HandleCount,14}");
        if (resources.PrivateWorkingSet.Availability != "observed")
        {
            console.WriteLine("Private working set: " + MissingCounter(resources.PrivateWorkingSet));
        }
        console.WriteLine("GPU use: " + (resources.Gpu.AveragePercent is { } average
            ? $"average {average:F1}%, highest {maximum.GpuPercent:F1}% (busiest GPU engine, as in Task Manager)."
            : MissingCounter(resources.Gpu)));
        console.WriteLine("Counters cover the bound process only. One-second sampling can miss spikes; CPU spans observed samples, not the entire startup. Timeline CPU values are cumulative since process creation.");
    }

    private static string MissingCounter(PerfCounterCoverage counter) => counter.Availability switch
    {
        "unavailable" => "not available. " + counter.Reason,
        "not-observed" => "no value in this time range.",
        _ => "not recorded.",
    };

    private const string ResourceColumns = "{0,9:F2} {1,10:F1} {2,10:F1} {3,7:F1} {4,7:F1} {5,7:F1} {6,5:F1} {7,7} {8,7}";

    private static string ResourceHeader => string.Join('\n',
        TableRow(ResourceColumns, "", "", "", "", "Working", "Private", "", "", ""),
        TableRow(ResourceColumns, "", "User", "Kernel", "Private", "set", "working", "", "", ""),
        TableRow(ResourceColumns, "Time ms", "CPU ms", "CPU ms", "MiB", "MiB", "set MiB", "GPU %", "Threads", "Handles"));

    private static string ResourceRow(double? timeMs, PerfResourceSample sample) => TableRow(ResourceColumns,
        timeMs, sample.UserCpuMs, sample.KernelCpuMs, MiB(sample.Values.PrivateBytes), MiB(sample.Values.WorkingSetBytes),
        MiB(sample.Values.PrivateWorkingSetBytes), sample.Values.GpuPercent, sample.Values.ThreadCount, sample.Values.HandleCount);

    /// <summary>Fills a table row. A missing value is shown as a dash.</summary>
    private static string TableRow(string columns, params object?[] cells) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, columns, [.. cells.Select(cell => cell ?? "-")]).TrimEnd();

    private static double? MiB(long? bytes) => bytes / 1048576.0;

    private static string ResourceLabel(string value, int width)
    {
        if (value.Length <= width)
        {
            return value;
        }
        var available = width - 3;
        var fileNameLength = value.Length - Math.Max(value.LastIndexOf('/'), value.LastIndexOf('\\')) - 1;
        var suffixLength = Math.Min(available, Math.Max(available / 2, fileNameLength));
        return value[..(available - suffixLength)] + "..." + value[^suffixLength..];
    }

    private static void WriteSection(IAnsiConsole console, string title)
    {
        console.WriteLine();
        console.Write(new Rule($"[bold]{Markup.Escape(title)}[/]").LeftJustified().RuleStyle("grey35"));
    }

    private static async Task<int> ExecuteAsync(ParseResult parse, Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex)
        {
            EmitError(parse.GetValue(WinAppRootCommand.JsonOption), ex switch
            {
                ProfilerException profiler => profiler.Code,
                ArgumentException => "invalid_arguments",
                OperationCanceledException => "cancelled",
                _ => "performance_error",
            }, ex.Message);
            return 1;
        }
    }

    internal static void EmitError(bool json, string code, string message, bool partial = false)
    {
        if (json)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new PerfCommandError(code, message, partial),
                PerfJsonContext.Default.PerfCommandError));
        }
        else
        {
            Console.Error.WriteLine(message);
        }
    }

    internal static string StillStopping(string id) =>
        "Windows is still closing the trace. The capture is complete at the latest when the app closes.\n" +
        $"Check it with: winapp perf status {id}";

    internal static void PrintCapture(PerfCaptureDocument capture, bool json, IAnsiConsole console,
        string operation, string? markerName = null)
    {
        if (json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(capture, PerfJsonContext.Default.PerfCaptureDocument));
        }
        else
        {
            if (operation == "status")
            {
                console.WriteLine($"Capture state: {capture.State}.");
                if (capture.StopReason is { } reason)
                {
                    console.WriteLine($"Stop reason: {reason}.");
                }
            }
            else if (capture.State != "failed")
            {
                switch (operation)
                {
                    case "start":
                        console.WriteLine($"Capture ID: {capture.Id}");
                        console.WriteLine($"Stop: winapp perf stop {capture.Id}");
                        break;
                    case "mark":
                        console.WriteLine($"Added mark {markerName}");
                        break;
                    case "stop":
                        console.WriteLine(capture.State == "stopping" ? StillStopping(capture.Id) : "Recording stopped.");
                        break;
                }
            }
            if (operation == "mark")
            {
                // Capture warnings were reported by start and are repeated by status and stop.
                return;
            }
            foreach (var warning in capture.Warnings)
            {
                console.WriteLine(warning);
            }
            foreach (var state in capture.ProviderStates.Where(p => p.State == "unavailable"))
            {
                console.WriteLine($"Optional provider {state.Id} unavailable: {state.Error}");
            }
            if (capture.ProcessResources is { FailedSamples: > 0 } resources)
            {
                console.WriteLine($"Process resource sampling failed {resources.FailedSamples} times: {resources.LastError}");
            }
        }
    }

    private static string Timing(double? value) => value?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";

    private static string Percent(double fraction) => (fraction * 100).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static string Passes(int count) => $"{count} {(count == 1 ? "pass" : "passes")}";

    /// <summary>An average with at most one decimal, so a rare but real cost never reads as 0.</summary>
    private static string PerPass(int total, int passes) => total > 0 && total * 20L < passes
        ? "<0.1"
        : ((double)total / passes).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    internal static string RendersPerPass(int renders, int passes) =>
        PerPass(renders, passes) is var average && average == "1" ? "1 render per pass" : $"{average} renders per pass";

    private static string? ReactorPassRequest(string? requesterId, string? requesterName, int? requestCount) =>
        requesterId is null ? null :
        (requesterId == "0" ? "not requested by a component" : $"requested by {requesterName} (component {requesterId})") +
        (requestCount is { } count ? $", {count} {(count == 1 ? "request" : "requests")}" : "");

    /// <summary>One line describing what a Reactor span recorded, or null when it recorded nothing extra.</summary>
    private static string? ReactorDetail(string name, Dictionary<string, string>? attributes)
    {
        if (attributes is null)
        {
            return null;
        }
        if (name == ReactorEventDecoder.RenderPass)
        {
            return ReactorPassRequest(attributes.GetValueOrDefault("requesterId"), attributes.GetValueOrDefault("requesterName"),
                int.TryParse(attributes.GetValueOrDefault("requestCount"), out var count) ? count : null);
        }
        if (name == ReactorEventDecoder.Reconcile && attributes.ContainsKey("inserted"))
        {
            return "edits: " + string.Join(", ", PerfQuery.ReconcileEditNames
                .Select(edit => $"{edit} {attributes.GetValueOrDefault(edit, "?")}"));
        }
        var details = new List<string>();
        if (ReactorEventDecoder.ComponentName(name) is not null)
        {
            if (ReactorEventDecoder.CallSite(attributes) is { } site)
            {
                details.Add("created at " + site);
            }
            // Schema revision 3: what the render changed and whether a memo gate let it through.
            if (ReactorEventDecoder.Count(attributes, "changes") is { } changes)
            {
                details.Add(changes == 0 && attributes.GetValueOrDefault("reason") != "mount"
                    ? "changed nothing"
                    : $"{changes} {(changes == 1 ? "control" : "controls")} changed in its subtree");
            }
            if (ReactorEventDecoder.Flag(attributes, "memoMiss") == true)
            {
                details.Add("rendered past its memo");
            }
        }
        if ((ReactorEventDecoder.ComponentName(name) is not null || name == ReactorEventDecoder.Effects) &&
            ReactorEventDecoder.Count(attributes, "ownStateSets") is { } stateSets && stateSets > 0)
        {
            details.Add($"{stateSets} setState {(stateSets == 1 ? "call" : "calls")}");
        }
        return details.Count > 0 ? string.Join("; ", details) : null;
    }

    internal static bool IsDescendant(ParseResult parse)
    {
        for (Command? command = parse.CommandResult.Command; command is not null;
            command = command.Parents.OfType<Command>().FirstOrDefault())
        {
            if (command.Name == "perf")
            {
                return true;
            }
        }
        return false;
    }
}
