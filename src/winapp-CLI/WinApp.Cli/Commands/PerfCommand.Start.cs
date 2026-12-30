// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Diagnostics;
using Spectre.Console;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand
{
    private static Command CreateStart(PerfCaptureService service, PrivateWinUI privateWinUI, IUiTargetResolver targetResolver,
        IAppLauncherService launcher, IAnsiConsole console)
    {
        var start = new Command("start", "Start recording an app in the background: a running app (--app), or one that winapp starts (--launch). Returns when the recording runs.");
        var app = new Option<string>("--app", "-a") { Description = "Running WinUI 3 app to record (process name, window title, or PID)." };
        var launch = new Option<string>("--launch") { Description = "Start this app and record its launch. Give the path of its .exe, or the app ID of an installed app; 'winapp devtools list --installed' shows app IDs. Turns on --mode elevated, unless you set --mode attach.", HelpName = "exe or app ID" };
        var arguments = new Option<string>("--args") { Description = "Command-line arguments for the app that --launch starts, for example --args=\"--page Settings\"." };
        var workingDirectory = new Option<string>("--working-directory") { Description = "Folder in which --launch starts an .exe. Default: the current folder.", HelpName = "folder" };
        var winui = new Option<string>("--winui") { Description = "With --launch: start the app with your own build of WinUI, without changing the app. The folder must hold Microsoft.UI.Xaml.dll and Microsoft.UI.Xaml.Controls.dll.", HelpName = "folder" };
        var output = new Option<string>("--output") { Description = "Empty capture directory to create.", Required = true };
        var mode = new Option<string>("--mode")
        {
            Description = "'attach' (default with --app) records without elevation. With --launch, it can miss the first moments of the app. 'elevated' (default with --launch) asks for administrator approval (UAC) for the recorder only. It also records GPU memory, window focus changes, and the names of other programs that open a window meanwhile.",
        }.AcceptOnlyFromAmong(PerfProfileModes.Attach, PerfProfileModes.Elevated);
        var stacks = new Option<string>("--stacks")
        {
            Description = "'none' (default), or 'all' to also record which C++ and C# functions each thread runs, DLL loads, and hard page faults. 'all' turns on --mode elevated. The recording then also holds the names and command lines of all running programs.",
            DefaultValueFactory = _ => PerfStackModes.None,
        }.AcceptOnlyFromAmong(PerfStackModes.None, PerfStackModes.All);
        var waits = new Option<bool>("--waits") { Description = "Also record where threads wait, such as for a lock or for another thread, and what wakes them. Turns on --stacks all, and records 10 seconds unless you set --duration-sec." };
        var markers = new Option<string>("--markers") { Description = "Record your own launch steps, such as an event that your app writes. Start with a copy of markers.json from an elevated recording, and add your steps. Turns on --mode elevated.", HelpName = "file" };
        var duration = new Option<int>("--duration-sec") { Description = "Capture duration: 1-300 seconds.", DefaultValueFactory = _ => 30 };
        var size = new Option<int>("--max-size-mib") { Description = "Maximum raw ETL size: 1-1024 MiB.", DefaultValueFactory = _ => 512 };
        start.Options.Add(app);
        start.Options.Add(launch);
        start.Options.Add(arguments);
        start.Options.Add(workingDirectory);
        start.Options.Add(winui);
        start.Options.Add(output);
        start.Options.Add(mode);
        start.Options.Add(stacks);
        start.Options.Add(waits);
        start.Options.Add(markers);
        start.Options.Add(duration);
        start.Options.Add(size);
        Configure(start);
        start.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            var directory = parse.GetRequiredValue(output);
            if (parse.GetValue(launch) is { } appToStart)
            {
                if (parse.GetValue(app) is not null)
                {
                    throw new ArgumentException("Use either --app or --launch, not both.");
                }
                var (launchMode, launchOptions) = RecordingOptions(parse, mode, stacks, waits, markers, PerfProfileModes.Elevated);
                var target = PerfLaunchTarget.Find(appToStart, parse.GetValue(arguments), parse.GetValue(workingDirectory), launcher);
                var recording = new PerfRunCapture(service, directory, DurationSec(parse, duration, launchOptions),
                    parse.GetValue(size), launchMode, debugger: false, launchOptions);
                if (parse.GetValue(winui) is { } folder)
                {
                    if (target.WorkingDirectory is not null)
                    {
                        throw new ArgumentException($"{winui.Name} can't be combined with {workingDirectory.Name}. With your own WinUI DLLs, an app starts in the folder of its .exe.");
                    }
                    recording.PrivateWinUI = await privateWinUI.PrepareAsync(target, folder, json, token);
                }
                var started = await LaunchAsync(target, launcher, recording, token);
                if (!json)
                {
                    console.WriteLine(started.Launcher is null
                        ? $"{target.Name} was already running (PID {started.Target?.Pid}), so its launch isn't in the recording. To record it, close the app first."
                        : $"Started {target.Name} (PID {started.Target?.Pid}){(started.WinUIFolder is { } own ? $" with WinUI from {own}" : null)}.");
                }
                PrintCapture(started, json, console, "start");
                return 0;
            }
            if (parse.GetValue(arguments) is not null || parse.GetValue(workingDirectory) is not null || parse.GetValue(winui) is not null)
            {
                throw new ArgumentException("--args, --working-directory and --winui only work together with --launch.");
            }
            var runningApp = parse.GetValue(app) ??
                throw new ArgumentException("Choose the app to record: --app for a running app, or --launch to start one.");
            var (recordingMode, options) = RecordingOptions(parse, mode, stacks, waits, markers);
            var resolved = await targetResolver.ResolveProcessAsync(runningApp, token);
            using var process = Process.GetProcessById(resolved.ProcessId);
            var identity = PerfProcessIdentity.Read(process);
            var registration = await service.PrepareAsync(directory, DurationSec(parse, duration, options), parse.GetValue(size), recordingMode, token, options);
            var capture = await PerfCaptureService.BindAsync(registration, identity, "attached; startup not recorded", false, token);
            PrintCapture(capture, json, console, "start");
            return 0;
        }));
        return start;
    }

    private static async Task<PerfCaptureDocument> LaunchAsync(PerfLaunchTarget app, IAppLauncherService launcher, PerfRunCapture recording, CancellationToken token)
    {
        try
        {
            await recording.PrepareAsync(app.Scope, token);
            var launchedAfter = DateTime.UtcNow;
            using var process = recording.PrivateWinUI is { } own ? await own.StartAsync(token) : app.Start(launcher);
            await recording.BindAsync(process.ProcessId, launchedAfter, token);
            token.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                // .NET knows the exit code only of a process that it started itself.
                throw app.Exited(app.Executable is null ? null : process.ExitCode);
            }
            if (recording.Error is { } error)
            {
                throw new InvalidOperationException($"{error} {app.Name} is still running (PID {process.ProcessId}).");
            }
            return recording.Capture!;
        }
        catch
        {
            await recording.CloseAsync();
            throw;
        }
    }

    /// <summary>
    /// Reads the recording options of <c>perf start</c> and <c>run --profile</c>, and checks the launch steps file.
    /// Options that only work together with others turn those on.
    /// </summary>
    internal static (string Mode, PerfRecordingOptions Options) RecordingOptions(ParseResult parse, Option<string> mode,
        Option<string> stacks, Option<bool> waits, Option<string> markers, string defaultMode = PerfProfileModes.Attach)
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
        var launchSteps = parse.GetValue(markers);
        if (options.Stacks != PerfStackModes.All && launchSteps is null)
        {
            return (parse.GetValue(mode) ?? defaultMode, options);
        }
        if (parse.GetResult(mode) is { Implicit: false } && parse.GetValue(mode) != PerfProfileModes.Elevated)
        {
            var reason = options.Waits ? waits.Name : options.Stacks == PerfStackModes.All ? $"{stacks.Name} all" : markers.Name;
            throw new ArgumentException($"{reason} needs an elevated recording. Leave out {mode.Name}, or use {mode.Name} elevated.");
        }
        if (launchSteps is not null)
        {
            options = options with { LaunchSteps = PerfLaunchSteps.Read(launchSteps) };
            PerfLaunchSteps.Parse(options.LaunchSteps, launchSteps);
        }
        return (PerfProfileModes.Elevated, options);
    }

    /// <summary>How long to record. Waits fill the trace several times as fast, so by default those recordings are short.</summary>
    internal static int DurationSec(ParseResult parse, Option<int> duration, PerfRecordingOptions options) =>
        options.Waits && parse.GetResult(duration) is not { Implicit: false } ? 10 : parse.GetValue(duration);
}
