// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// `perf snapshot`: saves the element tree of an app.
internal sealed partial class PerfCommand
{
    private const int MaxSnapshotCount = 100;
    private const int MaxSnapshotSeconds = 3600;

    private static Command CreateSnapshotCommand(SnapshotService snapshots, IUiTargetResolver targetResolver, IAnsiConsole console)
    {
        var command = new Command("snapshot", "Save the elements and visuals that a WinUI 3 app has at the moment, in a running recording or in a file. Look at them with winapp perf analyze --view tree. A snapshot has the texts the app shows, and the app's UI thread waits while it is taken. This uses WinUI Profiler, which winapp builds once after you allow it.");
        var id = new Argument<string?>("capture-id")
        {
            Description = "A running recording (ID returned by perf start). The snapshot is saved in its snapshots folder.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var app = new Option<string?>("--app", "-a") { Description = "Without a recording: the WinUI 3 app (process name, window title, or PID)." };
        var output = new Option<string?>("--output") { Description = "With --app: the file to create. The other files of a series get -2, -3, ... after their name." };
        var name = new Option<string?>("--name") { Description = "What to call the snapshot, 1-64 characters. A series adds -2, -3, ... In a recording it is also the file's name, and the default is snapshot-1, snapshot-2, ..." };
        var every = new Option<double?>("--every") { Description = $"For a series, with --count: seconds from the start of one snapshot to the start of the next, 1-{MaxSnapshotSeconds}." };
        var count = new Option<int?>("--count") { Description = $"For a series, with --every: how many snapshots to take, 1-{MaxSnapshotCount}. It ends early when the app closes or its recording ends." };
        command.Arguments.Add(id);
        foreach (var option in new Option[] { app, output, name, every, count })
        {
            command.Options.Add(option);
        }
        Configure(command);
        command.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            var target = parse.GetValue(app);
            var request = new SnapshotRequest(parse.GetValue(id), 0, parse.GetValue(output), parse.GetValue(name), parse.GetValue(every),
                parse.GetValue(count) ?? 1);
            Validate(request, target, parse.GetValue(count) is not null);
            if (target is not null)
            {
                request = request with { Pid = (await targetResolver.ResolveProcessAsync(target, token)).ProcessId };
            }
            SnapshotRun run;
            try
            {
                run = await snapshots.TakeAsync(request, json, saved =>
                {
                    if (!json)
                    {
                        PrintSaved(console, saved);
                    }
                }, token);
            }
            catch (OperationCanceledException ex)
            {
                throw new OperationCanceledException("Stopped. No snapshot was saved.", ex, token);
            }
            if (json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(run.Result, SnapshotResultContext.Default.SnapshotResult));
            }
            else if (run.Result is { Directory: { } directory, Snapshots: [.., var newest] })
            {
                WriteNext(console, directory, "--view", "tree", "--id", newest.Id);
            }
            else
            {
                WriteNext(console, run.Result.Snapshots[^1].File, "--view", "tree");
            }
            if (run.ProblemCode is null)
            {
                return 0;
            }
            EmitError(json, run.ProblemCode, run.Problem!, true);
            return 1;
        }));
        return command;
    }

    private static void Validate(SnapshotRequest request, string? app, bool countGiven)
    {
        if (request.CaptureId is null == app is null)
        {
            throw new ArgumentException("Give the ID of a running recording, or --app and --output to save a file without a recording.");
        }
        if (app is null != request.Output is null)
        {
            throw new ArgumentException(app is null
                ? "--output needs --app. The snapshots of a recording are saved in its snapshots folder."
                : "--app needs --output, the file to create.");
        }
        if (request.EverySec is null == countGiven)
        {
            throw new ArgumentException("A series needs both --every and --count.");
        }
        if (request.EverySec is { } every && !(every is >= 1 and <= MaxSnapshotSeconds) || request.Count is < 1 or > MaxSnapshotCount)
        {
            throw new ArgumentException($"--every must be 1-{MaxSnapshotSeconds} seconds and --count 1-{MaxSnapshotCount}.");
        }
        if (request.Name is { } name && (name.Length > 64 || name != name.Trim() || !NewCommand.IsValidProjectName(name)))
        {
            throw new ArgumentException("--name must have 1-64 characters that are allowed in a file name.");
        }
        if (request.Name is ['s' or 'S', .. var number] && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            throw new ArgumentException($"--name {request.Name} looks like the ID of a snapshot. Choose another name.");
        }
    }

    private static void PrintSaved(IAnsiConsole console, SavedSnapshot saved) => WriteLine(console,
        (saved.TimeMs is { } time ? Inv($"{saved.Id} at {time:N0} ms: ") : "") +
        $"{Count(saved.Elements, "element")} and {Count(saved.Visuals, "visual")} saved to {saved.File}");

    private static string Count(int number, string what) => Inv($"{number:N0} {what}{(number == 1 ? "" : "s")}");

    /// <summary>Writes a line without the console's word wrap, which would break paths and long rows into pieces.</summary>
    private static void WriteLine(IAnsiConsole console, string text) =>
        console.Profile.Out.Writer.WriteLine(string.Concat(text.Select(character => char.IsControl(character) ? ' ' : character)));
}
