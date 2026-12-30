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
    /// <summary>A build of WinUI other than the app's own can be much slower, so nobody should read the times without knowing.</summary>
    private static void PrintWinUIFolder(IAnsiConsole console, string? folder)
    {
        if (folder is not null)
        {
            console.WriteLine($"Recorded with WinUI from {folder}, not with the app's own.");
        }
    }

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
        if (result.Range is not { } range)
        {
            PrintSnapshotView(parse, console, directory, result);
            return CoverageExitCode(result.Coverage, json);
        }
        console.MarkupLineInterpolated($"[dim]Capture {result.CaptureId}: {result.View}, {range.FromMs:F2}-{range.ToMs:F2} ms[/]");
        PrintWinUIFolder(console, result.WinUIFolder);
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
                PrintExplained(console, result, explained, directory);
                break;
            case "explain":
                PrintIntervals(console, "Longest frames and regions", result);
                if (result.Rows.OfType<IntervalRow>().FirstOrDefault() is { Id: { } longest })
                {
                    WriteNext(console, directory, "--view", "explain", "--id", longest);
                }
                break;
            case "cpu" when result.Cpu is { } cpu:
                PrintCpu(console, result, cpu);
                break;
            case "waits" when result.Waits is { } waits:
                PrintWaits(console, result, waits);
                break;
            case "dlls" when result.Unavailable is null:
                PrintDlls(console, result);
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
            case "composition" or "textures" or "animations":
                PrintGraphics(console, result, directory);
                break;
        }
        if (result.Unavailable is { } reason)
        {
            console.WriteLine(reason);
        }
        else if (result.Rows.Count == 0 && result.Waits is not { Count: 0 })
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

    private static void PrintExplained(IAnsiConsole console, ProfilerResult result, ExplainSummary explained, string directory)
    {
        var what = explained.Kind == "frame"
            ? explained.FirstFrame == true ? $"Frame {explained.Id}, the first frame" : $"Frame {explained.Id}"
            : $"Region {explained.Id}, {explained.Name}";
        WriteInterval(console, what, explained.DurationMs, Inv($"UI thread {explained.ThreadId}"),
            ("Running on the CPU", explained.Cpu?.RunningMs), ("Not running", explained.Cpu?.NotRunningMs));
        WriteColumns(console, $"{"Where the time went",-46}", $"{"ms",10}{"times",15}");
        foreach (var step in result.Rows.OfType<StepTimeRow>())
        {
            console.WriteLine(Inv($"  {Cell(step.Name, 44)}{Ms(step.Ms, 10)}{Percentage(step.Percent),7}{(step.Kind == "outside" ? "" : step.Occurrences.ToString("N0", CultureInfo.InvariantCulture)),8}"));
        }
        if (explained is not { AppFunctions: { } own, HottestFunctions: { } hottest })
        {
            return;
        }
        console.WriteLine();
        WriteFunctions(console, "Your app's functions, including what they call", own);
        console.WriteLine();
        WriteFunctions(console, "Hottest functions", hottest);
        WriteNext(console, directory, own.FirstOrDefault(function => function.Name is not null) is { } first
            ? ["--view", "cpu", "--id", explained.Id, "--filter", $"{first.Module}!{first.Name}"]
            : ["--view", "cpu", "--id", explained.Id]);
    }

    /// <summary>Writes what a view is about, and how its duration divides into parts.</summary>
    private static void WriteInterval(IAnsiConsole console, string what, double durationMs, string thread, params (string Name, double? Ms)[] parts)
    {
        console.WriteLine(Inv($"{what}: {durationMs:N1} ms on {thread}"));
        foreach (var (name, ms) in parts.Where(part => part.Ms is not null))
        {
            console.WriteLine($"  {Cell(name, 44)}{Ms(ms, 10)}{Percentage(ms * 100 / durationMs),7}");
        }
        console.WriteLine();
    }

    private static void PrintWaits(IAnsiConsole console, ProfilerResult result, WaitsSummary waits)
    {
        var (what, thread) = waits.Kind switch
        {
            "range" => (Inv($"From {waits.FromMs:N1} to {waits.ToMs:N1} ms"), Inv($"thread {waits.ThreadId}")),
            "frame" => ("Frame " + waits.Id, Inv($"UI thread {waits.ThreadId}")),
            _ => ($"Region {waits.Id}, {waits.Name}", Inv($"UI thread {waits.ThreadId}")),
        };
        WriteInterval(console, what, waits.DurationMs, thread,
            ("Running on the CPU", waits.RunningMs), ("Waiting", waits.WaitingMs), ("Ready, but no CPU was free", waits.ReadyMs),
            ("Not in the recording", waits.UnknownMs >= 0.05 ? waits.UnknownMs : null));
        if (waits.Count == 0)
        {
            console.WriteLine("The thread didn't wait in this time.");
            return;
        }
        WriteColumns(console, $"{"Where the thread waited",-46}", $"{"ms",10}{"times",15}");
        foreach (var row in result.Rows.OfType<WaitRow>())
        {
            console.WriteLine(Inv($"  {Cell(FunctionName(row.Module, row.Name), 44)}{Ms(row.Ms, 10)}{Percentage(row.Percent),7}{row.Count,8:N0}"));
            var ended = row is { WaitedFor: WaitsView.OtherThread, Longest.WokenBy: { Module: { } module, Name: var name } }
                ? (row.Count > 1 ? ", the longest one until it ran " : ", until it ran ") + (name is null ? module : FunctionName(module, name))
                : "";
            // A long name only makes the line longer.
            console.Profile.Out.Writer.WriteLine($"    for {row.WaitedFor}{ended}");
        }
        if (result.Offset > 0)
        {
            return;
        }
        if (waits.Steps.Count > 0)
        {
            console.WriteLine();
            WriteColumns(console, $"{"WinUI steps with the most waiting",-46}", $"{"ms",10}");
            foreach (var step in waits.Steps)
            {
                console.WriteLine($"  {Cell(step.Name, 44)}{Ms(step.WaitingMs, 10)}{Percentage(step.Percent),7}");
            }
        }
        if (waits.CriticalPath is { } path)
        {
            console.WriteLine();
            WriteColumns(console, "", $"{"ms",12}{"from ms",12}  Critical path");
            foreach (var step in path)
            {
                console.Profile.Out.Writer.WriteLine($"  {Ms(step.Ms, 10)}{Ms(step.FromMs, 12)}  {new string(' ', 2 * step.Depth)}{step.Description}");
            }
        }
    }

    private static void WriteFunctions(IAnsiConsole console, string title, List<FunctionTime> functions)
    {
        WriteColumns(console, $"{title,-58}", $"{"ms",10}");
        foreach (var function in functions)
        {
            console.WriteLine($"  {Cell(FunctionName(function.Module, function.Name), 56)}{Ms(function.Ms, 10)}{Percentage(function.Percent),7}");
        }
        if (functions.Count == 0)
        {
            console.WriteLine("  None were seen in this time.");
        }
    }

    private static void PrintCpu(IAnsiConsole console, ProfilerResult result, CpuSummary cpu)
    {
        var threads = cpu.ThreadId is { } thread
            ? (cpu.Threads.Any(busy => busy.ThreadId == thread && busy.UiThread == true) ? "UI thread " : "thread ") + Inv($"{thread}")
            : "all threads";
        console.WriteLine(cpu.Ms is { } total
            ? Inv($"CPU time of {threads}: {total:N1} ms")
            : Inv($"CPU samples of {threads}: {cpu.Samples:N0}"));
        console.WriteLine();
        if (cpu.Function is { } one)
        {
            console.WriteLine(FunctionName(one.Module, one.Name));
            console.WriteLine($"  {Cell("In the function itself", 44)}{Ms(one.SelfMs, 10)}{Percentage(one.SelfPercent),7}");
            console.WriteLine($"  {Cell("Including what it calls", 44)}{Ms(one.InclusiveMs, 10)}{Percentage(one.InclusivePercent),7}");
            foreach (var (kind, title) in new[] { ("caller", "Called by"), ("callee", "Calls") })
            {
                console.WriteLine();
                WriteCalls(console, title, result.Rows.OfType<CallRow>().Where(row => row.Kind == kind));
            }
            return;
        }
        if (result.Rows.OfType<CallRow>().Any())
        {
            WriteCalls(console, "Calls", result.Rows.OfType<CallRow>());
            return;
        }
        if (cpu.ThreadId is null && cpu.Threads.Count > 1)
        {
            WriteColumns(console, $"{"Busiest threads",-46}", $"{"ms",10}");
            foreach (var busy in cpu.Threads.Take(5))
            {
                console.WriteLine($"  {Cell(Inv($"{busy.ThreadId}") + (busy.UiThread == true ? ", UI thread" : ""), 44)}{Ms(busy.Ms, 10)}{Percentage(busy.Percent),7}");
            }
            console.WriteLine();
        }
        WriteColumns(console, $"{"Functions",-42}", $"{"self ms",9}{"",6}{"inclusive ms",14}");
        foreach (var function in result.Rows.OfType<FunctionRow>())
        {
            console.WriteLine($"  {Cell(FunctionName(function.Module, function.Name), 40)}{Ms(function.SelfMs, 9)}{Percentage(function.SelfPercent),6}{Ms(function.InclusiveMs, 14)}{Percentage(function.InclusivePercent),6}");
        }
    }

    /// <summary>Writes a tree with the numbers first. Deep calls and long names then only make the line longer.</summary>
    private static void WriteCalls(IAnsiConsole console, string title, IEnumerable<CallRow> calls)
    {
        WriteColumns(console, "", $"{"ms",12}{"",6}{"self ms",10}  {title}");
        foreach (var call in calls)
        {
            console.Profile.Out.Writer.WriteLine($"  {Ms(call.Ms, 10)}{Percentage(call.Percent),6}{Ms(call.SelfMs, 10)}  " +
                new string(' ', 2 * call.Depth) + FunctionName(call.Module, call.Name) + (call.More == true ? " ..." : ""));
        }
    }

    private static void PrintDlls(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"DLL",-52}", $"{"loaded at ms",14}{"disk reads",12}");
        foreach (var dll in result.Rows.OfType<DllRow>())
        {
            console.WriteLine($"  {Cell(dll.Name, 50)}{Ms(dll.LoadMs, 14)}{dll.HardFaults?.ToString("N0", CultureInfo.InvariantCulture),12}");
        }
    }

    /// <summary>C# names say where they are from. Others need their module.</summary>
    private static string FunctionName(string module, string? name) => (module, name) switch
    {
        (ProfilerSymbols.UnknownModule, _) => name ?? "unknown code",
        (_, null) => module + " (no symbols)",
        _ => name.Contains('.', StringComparison.Ordinal) && !name.Contains("::", StringComparison.Ordinal) ? name : $"{module}!{name}",
    };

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
