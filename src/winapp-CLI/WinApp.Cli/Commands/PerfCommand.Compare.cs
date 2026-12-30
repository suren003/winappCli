// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// `perf compare`: what differs between recordings. PerfCommand.CompareSnapshots.cs prints the difference of two snapshots.
internal sealed partial class PerfCommand
{
    private static Command CreateCompareCommand(CompareService comparison, IAnsiConsole console)
    {
        var command = new Command("compare", "Compare recordings, or two snapshots of an app's element tree. For recordings from launch: which launch steps and which parts of the first frame got slower or faster. For another frame or region, name it in each recording with --before-id and --after-id. For two snapshot files: which elements were added, removed, moved, or changed. This uses WinUI Profiler, which winapp builds once after you allow it.");
        var before = Side("before", "The recording from before the change (its folder), or a snapshot file.");
        var after = Side("after", "The recording from after the change, or a later snapshot file of the same running app.");
        var befores = Several("--before", "The recordings from before the change (their folders), when you compare several on each side. Also takes one snapshot file.");
        var afters = Several("--after", "The recordings from after the change, or one snapshot file.");
        var beforeIds = Several("--before-id", "The frame or region to compare in each recording before, in the same order, such as c11 or r262. --view explain lists them. Needed for recordings that don't have the launch.");
        var afterIds = Several("--after-id", "The frame or region in each recording after.");
        var family = new Option<string?>("--family") { Description = "For snapshots: xaml for the elements (default), composition for the visuals." };
        var element = new Option<string?>("--element") { Description = "For snapshots, with --side: the ID of one element or visual. Shows its properties and what changed inside it." };
        var side = new Option<string?>("--side") { Description = "The snapshot that has the ID of --element: before or after." };
        var properties = new Option<string?>("--properties") { Description = "For snapshots: all or changed property values. Default: changed, and all for --element." };
        var changes = new Option<string?>("--changes") { Description = "For snapshots: the elements to show. A comma-separated list of added, removed, properties, moved, reordered, and replaced (another object at the same place), or unchanged, or all. Default: what changed, without those that were only replaced; an added or removed element then stands for everything inside it." };
        var limit = new Option<int>("--limit") { Description = "Maximum returned rows: 1-100.", DefaultValueFactory = _ => 20 };
        var offset = new Option<int>("--offset") { Description = "Row offset for paging." };
        var maxBytes = new Option<int>("--max-bytes") { Description = "Maximum UTF-8 JSON bytes: 4096-1048576.", DefaultValueFactory = _ => 16384 };
        command.Arguments.Add(before);
        command.Arguments.Add(after);
        foreach (var option in new Option[] { befores, afters, beforeIds, afterIds, family, element, side, properties, changes, limit, offset, maxBytes })
        {
            command.Options.Add(option);
        }
        Configure(command);
        command.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            string[] positional = [.. new[] { parse.GetValue(before), parse.GetValue(after) }.OfType<string>()];
            var (one, two) = (parse.GetValue(befores) ?? [], parse.GetValue(afters) ?? []);
            if (positional.Length == 2 && one.Length + two.Length == 0)
            {
                (one, two) = ([positional[0]], [positional[1]]);
            }
            else if (positional.Length > 0 || one.Length == 0 || two.Length == 0)
            {
                throw new ArgumentException("Give two recordings or two snapshot files: winapp perf compare <before> <after>. For several recordings on each side: winapp perf compare --before <folder> <folder> --after <folder> <folder>");
            }
            var result = await comparison.CompareAsync(new(one, two, parse.GetValue(beforeIds) ?? [], parse.GetValue(afterIds) ?? [],
                parse.GetValue(family), parse.GetValue(element), parse.GetValue(side), parse.GetValue(properties), parse.GetValue(changes),
                parse.GetValue(limit), parse.GetValue(offset), parse.GetValue(maxBytes)), json, token);
            if (json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(result, CompareResultContext.Default.CompareResult));
            }
            else
            {
                if (result.Snapshots is { } snapshots)
                {
                    PrintSnapshotComparison(console, result, snapshots);
                }
                else
                {
                    PrintRecordingComparison(console, result, result.Recordings!);
                }
                WriteNextPage(parse, console, ["perf", "compare", .. positional], result.NextOffset);
            }
            return CoverageExitCode(new(result.Coverage.Complete, "", 0, null, null, [], result.Coverage.Reasons), json);
        }));
        return command;

        static Argument<string?> Side(string name, string description) =>
            new(name) { Description = description, Arity = ArgumentArity.ZeroOrOne };

        static Option<string[]> Several(string name, string description) =>
            new(name) { Description = description, Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true };
    }

    private static void PrintRecordingComparison(IAnsiConsole console, CompareResult result, CompareSides<List<ComparedRecording>> recordings)
    {
        var interval = result.Interval;
        var what = interval?.Kind switch
        {
            "region" => "Region" + (interval.Name is { } name ? $" ({name})" : ""),
            "frame" => "Frame",
            _ => "First frame",
        };
        if (result.Launch is { } launched)
        {
            WriteLine(console, "Launch: " + Summary(launched.Total));
        }
        if (interval is not null)
        {
            WriteLine(console, $"{what}: {Summary(interval)}");
        }
        foreach (var warning in result.Warnings)
        {
            console.WriteLine("Warning: " + warning);
        }
        console.WriteLine();
        PrintRecordings(console, result, recordings);
        if (recordings.Before.Count > 1 || recordings.After.Count > 1)
        {
            console.WriteLine();
            PrintSpread(console, result.Launch?.Total, interval, what);
        }
        if (result.Launch is { } launch)
        {
            console.WriteLine();
            WriteColumns(console, $"{"Launch, from " + launch.From,-36}", ChangeColumns);
            foreach (var step in launch.Steps)
            {
                WriteChange(console, step.Name, step);
            }
            WriteChange(console, "Total", launch.Total);
            if (launch.NotCompared.Length > 0)
            {
                console.WriteLine("Not in all recordings: " + string.Join(", ", launch.NotCompared));
            }
        }
        if (result.Rows.Count > 0)
        {
            console.WriteLine();
            WriteColumns(console, $"{$"Where the {(interval!.Kind == "first-frame" ? "first frame" : interval.Kind)}'s time went",-36}", ChangeColumns);
            foreach (var step in result.Rows.OfType<StepDifferenceRow>())
            {
                WriteChange(console, step.Name, new(step.Before, step.After));
            }
        }
        if (recordings.After[0] is { Id: { } id } first)
        {
            WriteNext(console, first.Directory, "--view", "explain", "--id", id);
        }
        console.WriteLine();
        if (interval is { BeforeEvents: { } before, AfterEvents: { } after })
        {
            console.MarkupLineInterpolated($"[dim]{Inv($"Events recorded in it: {before:N0} before, {after:N0} after.")}[/]");
        }
        WriteLimitations(console, result);
    }

    private static void PrintRecordings(IAnsiConsole console, CompareResult result, CompareSides<List<ComparedRecording>> recordings)
    {
        var folder = result.Launch is null ? 47 : 36;
        WriteColumns(console, "Recordings".PadRight(10 + folder), (result.Launch is null ? "" : $"{"launch ms",11}") +
            (result.Interval is { } interval ? $"{"ID",8}{(interval.Kind == "region" ? "region ms" : "frame ms"),11}" : ""));
        foreach (var (side, list) in new[] { ("before", recordings.Before), ("after", recordings.After) })
        {
            foreach (var recording in list)
            {
                console.WriteLine($"  {side,-8}{Cell(recording.Directory, folder)}" + (result.Launch is null ? "" : Ms(recording.LaunchMs, 11)) +
                    (result.Interval is null ? "" : $"{recording.Id,8}{Ms(recording.DurationMs, 11)}"));
            }
        }
    }

    private static void PrintSpread(IAnsiConsole console, TimeDifference? launch, TimeDifference? interval, string what)
    {
        WriteColumns(console, $"{"All recordings of a side, ms",-34}", $"{"lowest",11}{"median",11}{"highest",11}{"P95",11}");
        Write("Launch", launch);
        Write(what, interval);

        void Write(string name, TimeDifference? difference)
        {
            foreach (var (side, times) in new[] { ("before", difference?.Before), ("after", difference?.After) })
            {
                if (times is not null)
                {
                    console.WriteLine($"  {Cell($"{name} {side}", 32)}{Ms(times.MinMs, 11)}{Ms(times.MedianMs, 11)}{Ms(times.MaxMs, 11)}{Ms(times.P95Ms, 11)}");
                }
            }
        }
    }

    private static string ChangeColumns => $"{"before ms",11}{"after ms",11}{"change ms",11}{"%",8}";

    private static void WriteChange(IAnsiConsole console, string name, TimeDifference times) => console.WriteLine(
        $"  {Cell(name, 34)}{Ms(times.Before?.MedianMs, 11)}{Ms(times.After?.MedianMs, 11)}{Signed(times.ChangeMs, "0.0"),11}{SignedPercent(times),8}".TrimEnd());

    private static string Summary(TimeDifference times)
    {
        var (before, after) = (times.Before!, times.After!);
        var change = IsSmall(times)
            ? "no difference"
            : Inv($"{Math.Abs(times.ChangeMs):N1} ms {(times.ChangeMs > 0 ? "slower" : "faster")} ({SignedPercent(times)})");
        return (before.Count > 1 || after.Count > 1 ? "median " : "") + Inv($"{before.MedianMs:N1} ms before, {after.MedianMs:N1} ms after, {change}");
    }

    private static string SignedPercent(TimeDifference times) =>
        times.ChangePercent is { } percent && !IsSmall(times) ? Signed(percent, "0") + "%" : "";

    /// <summary>Whether the change is printed as 0.0.</summary>
    private static bool IsSmall(TimeDifference times) => Math.Abs(times.ChangeMs) < 0.05;

    /// <param name="digits">How to write the last digits: <c>0</c>, or <c>0.0</c> for one decimal.</param>
    private static string Signed(double value, string digits) =>
        value.ToString($"+#,{digits};-#,{digits};{digits}", CultureInfo.InvariantCulture);

    private static void WriteLimitations(IAnsiConsole console, CompareResult result)
    {
        foreach (var limitation in result.Limitations)
        {
            console.MarkupLineInterpolated($"[dim]{limitation}[/]");
        }
        console.MarkupLineInterpolated($"[dim]Returned {result.Returned}/{result.Total}[/]");
    }
}
