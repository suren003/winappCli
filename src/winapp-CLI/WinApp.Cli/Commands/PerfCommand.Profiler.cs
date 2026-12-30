// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// The views of `perf analyze` that WinUI Profiler answers. Tables stay below 80 columns, the width of redirected output.
internal sealed partial class PerfCommand
{
    private static async Task<int> PrintProfilerViewAsync(ParseResult parse, ProfilerQuery profiler, IAnsiConsole console,
        string directory, PerfQueryOptions options, CancellationToken token)
    {
        var json = parse.GetValue(WinAppRootCommand.JsonOption);
        var result = await profiler.ExecuteAsync(directory, options, json, token);
        if (json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(result, ProfilerResultContext.Default.ProfilerResult));
            return CoverageExitCode(result.Coverage, json);
        }
        console.MarkupLineInterpolated($"[dim]Capture {result.CaptureId}: {result.View}, {result.Range.FromMs:F2}-{result.Range.ToMs:F2} ms[/]");
        if (result.StillRecording == true)
        {
            console.WriteLine("Still recording. This is what the app did so far.");
        }
        console.WriteLine();
        switch (result.View)
        {
            case "launch":
                PrintLaunch(console, result, directory);
                break;
            case "explain" when result.Explain is { } explained:
                PrintExplained(console, result, explained);
                break;
            case "explain":
                PrintIntervals(console, "Longest frames and regions", result);
                if (result.Rows.OfType<IntervalRow>().FirstOrDefault() is { Id: { } longest })
                {
                    WriteNext(console, directory, "--view", "explain", "--id", longest);
                }
                break;
            case "regions":
                PrintIntervals(console, options.Id is null ? "Regions, and operations outside them" : "Region " + options.Id, result);
                break;
            case "objects" when result.Object is { } one:
                console.WriteLine(Inv($"Object {one.Id}: {Named(one.Type, one.Name)} at {one.Address}, {one.Events:N0} events"));
                PrintEvents(console, result);
                break;
            case "objects":
                PrintObjects(console, result);
                break;
            case "raw-events" when result.Rows.OfType<EventCountRow>().Any():
                PrintEventCounts(console, result);
                break;
            case "raw-events":
                PrintEvents(console, result);
                break;
        }
        if (result.Rows.Count == 0)
        {
            console.WriteLine("  Nothing in this recording matches.");
        }
        console.WriteLine();
        foreach (var limitation in result.Limitations)
        {
            console.MarkupLineInterpolated($"[dim]{limitation}[/]");
        }
        console.MarkupLineInterpolated($"[dim]Returned {result.Returned}/{result.Total}[/]");
        WriteNextPage(parse, console, directory, result.NextOffset);
        return CoverageExitCode(result.Coverage, json);
    }

    private static void PrintLaunch(IAnsiConsole console, ProfilerResult result, string directory)
    {
        var launch = result.Launch!;
        WriteColumns(console, $"{"Launch, from " + launch.From,-34}", $"{"ms",10}{"+ms",10}");
        foreach (var step in result.Rows.OfType<LaunchStepRow>())
        {
            console.WriteLine($"  {Cell(step.Name, 32)}{Ms(step.Ms, 10)}{Ms(step.SincePreviousMs, 10)}" +
                (step.Id == launch.LongestStepId ? "   <- longest step" : ""));
        }
        if (launch.NotReached.Length > 0)
        {
            console.WriteLine("Not in this recording: " + string.Join(", ", launch.NotReached));
        }
        if (launch.FirstFrameId is { } frame)
        {
            WriteNext(console, directory, "--view", "explain", "--id", frame);
        }
    }

    private static void PrintExplained(IAnsiConsole console, ProfilerResult result, ExplainSummary explained)
    {
        var what = explained.Kind == "frame"
            ? explained.FirstFrame == true ? $"Frame {explained.Id}, the first frame" : $"Frame {explained.Id}"
            : $"Region {explained.Id}, {explained.Name}";
        console.WriteLine(Inv($"{what}: {explained.DurationMs:N1} ms on UI thread {explained.ThreadId}"));
        console.WriteLine();
        WriteColumns(console, $"{"Where the time went",-46}", $"{"ms",10}{"times",15}");
        foreach (var step in result.Rows.OfType<StepTimeRow>())
        {
            console.WriteLine(Inv($"  {Cell(step.Name, 44)}{Ms(step.Ms, 10)}{Percentage(step.Percent),7}{(step.Kind == "outside" ? "" : step.Occurrences.ToString("N0", CultureInfo.InvariantCulture)),8}"));
        }
    }

    private static void PrintIntervals(IAnsiConsole console, string title, ProfilerResult result)
    {
        WriteColumns(console, $"{title,-42}", $"{"ms",10}{"from ms",12}{"thread",8}{"frame",7}");
        foreach (var row in result.Rows.OfType<IntervalRow>())
        {
            var name = row.Kind == "frame" ? Inv($"Frame {row.FrameNumber}") + (row.Drew == false ? " (drew nothing)" : "") : row.Name;
            console.WriteLine($"  {IdAndName(row.Id, name, 40)}{Ms(row.DurationMs, 10)}{Ms(row.FromMs, 12)}{row.ThreadId,8} {(row.Kind == "frame" ? "" : row.FrameId),6}");
        }
    }

    private static void PrintObjects(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"Objects",-9}{"type",-38}{"name",-20}", $"{"events",9}");
        foreach (var row in result.Rows.OfType<ObjectRow>())
        {
            console.WriteLine(Inv($"  {IdAndName(row.Id, row.Type ?? "type not recorded", 44)} {Cell(row.Name, 19)} {row.Events,9:N0}"));
        }
    }

    private static void PrintEventCounts(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"Recorded events",-44}", $"{"count",10}  {"source",-20}");
        foreach (var row in result.Rows.OfType<EventCountRow>())
        {
            console.WriteLine(Inv($"  {Cell(row.Event, 42)}{row.Count,10:N0}  {row.Provider}{(row.Launcher == true ? " (launcher)" : "")}"));
        }
    }

    private static void PrintEvents(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"",2}{"time ms",12}{"thread",8}", "  event");
        foreach (var row in result.Rows.OfType<RawEventRow>())
        {
            console.WriteLine($"  {row.TimeMs.ToString("N3", CultureInfo.InvariantCulture),12}{row.ThreadId,8}  {row.Event} ({row.Provider})");
            if (row.Objects is { Count: > 0 } objects)
            {
                console.WriteLine("    " + string.Join(", ", objects.Select(item => Named(item.Type, item.Name) + (item.Id is { } id ? $" ({id})" : ""))));
            }
            if (row.Fields is { Count: > 0 } fields)
            {
                console.WriteLine("    " + string.Join(", ", fields.Select(field => $"{field.Key}={field.Value}")));
            }
        }
    }

    private static void WriteColumns(IAnsiConsole console, string title, string columns) =>
        console.MarkupLineInterpolated($"[bold]{title}[/][grey]{columns}[/]");

    private static void WriteNext(IAnsiConsole console, string directory, params string[] options) =>
        WriteCommandLine(console, "Next", ["perf", "analyze", directory, .. options]);

    private static string Cell(string? text, int width) => ResourceLabel(text ?? "", width).PadRight(width);

    /// <summary>One column for both, as the IDs of a long recording take space from the names.</summary>
    private static string IdAndName(string? id, string? name, int width) => $"{id,-6} " + Cell(name, width - 1 - Math.Max(6, id?.Length ?? 0));

    private static string Ms(double? value, int width) => (value?.ToString("N1", CultureInfo.InvariantCulture) ?? "").PadLeft(width);

    private static string Percentage(double? value) => value is { } percent ? percent.ToString("F0", CultureInfo.InvariantCulture) + "%" : "";

    private static string Named(string? type, string? name) => (type ?? "type not recorded") + (name is { Length: > 0 } ? " " + name : "");

    private static string Inv(FormattableString text) => FormattableString.Invariant(text);
}
