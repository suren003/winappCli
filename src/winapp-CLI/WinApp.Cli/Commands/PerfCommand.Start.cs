// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Diagnostics;
using Spectre.Console;
using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand
{
    private static Command CreateStart(PerfCaptureService service, IUiTargetResolver targetResolver, IAnsiConsole console)
    {
        var start = new Command("start", "Start recording a running app in the background. Returns when the recording runs.");
        var app = new Option<string>("--app", "-a") { Description = "Target WinUI 3 app (process name, window title, or PID).", Required = true };
        var output = new Option<string>("--output") { Description = "Empty capture directory to create.", Required = true };
        var mode = new Option<string>("--mode")
        {
            Description = "'attach' (default) records without elevation. 'elevated' asks for administrator approval (UAC) for the recorder only. It also records window focus changes, and the names of other programs that open a window meanwhile.",
            DefaultValueFactory = _ => PerfProfileModes.Attach,
        }.AcceptOnlyFromAmong(PerfProfileModes.Attach, PerfProfileModes.Elevated);
        var stacks = new Option<string>("--stacks")
        {
            Description = "'none' (default), or 'all' to also record which C++ and C# functions each thread runs, DLL loads, and hard page faults. 'all' turns on --mode elevated. The recording then also holds the names and command lines of all running programs.",
            DefaultValueFactory = _ => PerfStackModes.None,
        }.AcceptOnlyFromAmong(PerfStackModes.None, PerfStackModes.All);
        var waits = new Option<bool>("--waits") { Description = "Also record where threads wait, such as for a lock or for another thread, and what wakes them. Turns on --stacks all, and records 10 seconds unless you set --duration-sec." };
        var duration = new Option<int>("--duration-sec") { Description = "Capture duration: 1-300 seconds.", DefaultValueFactory = _ => 30 };
        var size = new Option<int>("--max-size-mib") { Description = "Maximum raw ETL size: 1-1024 MiB.", DefaultValueFactory = _ => 512 };
        start.Options.Add(app);
        start.Options.Add(output);
        start.Options.Add(mode);
        start.Options.Add(stacks);
        start.Options.Add(waits);
        start.Options.Add(duration);
        start.Options.Add(size);
        Configure(start);
        start.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var (recordingMode, options) = RecordingOptions(parse, mode, stacks, waits);
            var resolved = await targetResolver.ResolveProcessAsync(parse.GetRequiredValue(app), token);
            using var target = Process.GetProcessById(resolved.ProcessId);
            var identity = PerfProcessIdentity.Read(target);
            var registration = await service.PrepareAsync(parse.GetRequiredValue(output), DurationSec(parse, duration, options), parse.GetValue(size), recordingMode, token, options);
            var capture = await PerfCaptureService.BindAsync(registration, identity, "attached; startup not recorded", false, token);
            PrintCapture(capture, parse.GetValue(WinAppRootCommand.JsonOption), console, "start");
            return 0;
        }));
        return start;
    }

    /// <summary>
    /// Reads the recording options of <c>perf start</c> and <c>run --profile</c>. Options that only work together with
    /// others turn those on.
    /// </summary>
    internal static (string Mode, PerfRecordingOptions Options) RecordingOptions(ParseResult parse, Option<string> mode,
        Option<string> stacks, Option<bool> waits)
    {
        var options = new PerfRecordingOptions(parse.GetRequiredValue(stacks), parse.GetValue(waits));
        if (options.Waits && options.Stacks != PerfStackModes.All)
        {
            if (parse.GetResult(stacks) is { Implicit: false })
            {
                throw new ArgumentException($"{waits.Name} needs {stacks.Name} all. Leave out {stacks.Name}, or use {stacks.Name} all.");
            }
            options = options with { Stacks = PerfStackModes.All };
        }
        if (options.Stacks != PerfStackModes.All)
        {
            return (parse.GetRequiredValue(mode), options);
        }
        if (parse.GetResult(mode) is { Implicit: false } && parse.GetRequiredValue(mode) != PerfProfileModes.Elevated)
        {
            var reason = options.Waits ? waits.Name : $"{stacks.Name} all";
            throw new ArgumentException($"{reason} needs an elevated recording. Leave out {mode.Name}, or use {mode.Name} elevated.");
        }
        return (PerfProfileModes.Elevated, options);
    }

    /// <summary>How long to record. Waits fill the trace several times as fast, so by default those recordings are short.</summary>
    internal static int DurationSec(ParseResult parse, Option<int> duration, PerfRecordingOptions options) =>
        options.Waits && parse.GetResult(duration) is not { Implicit: false } ? 10 : parse.GetValue(duration);
}
