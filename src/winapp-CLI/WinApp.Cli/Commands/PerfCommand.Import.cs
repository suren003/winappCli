// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand
{
    private const int MaxListedApps = 20;

    private static Command CreateImportCommand(PerfImporter importer, IAnsiConsole console)
    {
        var import = new Command("import", "Make a capture from a trace that another tool recorded, such as Windows Performance Recorder, or from a WinUI Profiler session, and use it with perf analyze. Without --app, list the apps in the trace. The file is copied into the capture and stays as it is.");
        var file = new Argument<string>("file") { Description = "Trace (.etl) or WinUI Profiler session (.sqlite) to import." };
        var app = new Option<string?>("--app", "-a") { Description = "App to import, by process name or PID. A session has only one app, so it isn't needed there." };
        var output = new Option<string?>("--output") { Description = "Capture directory to create. It must be new or empty." };
        import.Arguments.Add(file);
        import.Options.Add(app);
        import.Options.Add(output);
        Configure(import);
        import.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            var path = parse.GetRequiredValue(file);
            var name = parse.GetValue(app);
            var directory = parse.GetValue(output);
            if (directory is null && name is not null)
            {
                throw new ArgumentException("--app also needs --output, the directory for the capture.");
            }
            if (directory is null || name is null && !PerfImporter.IsSession(path))
            {
                var list = await importer.ListAsync(path, json, token);
                if (json)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(list, PerfImportJsonContext.Default.PerfImportList));
                }
                else
                {
                    PrintImportList(console, list, directory);
                }
                return 0;
            }
            var result = await importer.ImportAsync(path, name, directory, json, token);
            if (json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(result, PerfImportJsonContext.Default.PerfImportResult));
            }
            else
            {
                PrintImported(console, result, Path.GetFileName(path));
            }
            return 0;
        }));
        return import;
    }

    private static void PrintImportList(IAnsiConsole console, PerfImportList list, string? directory)
    {
        if (list.Processes.Count > 0)
        {
            console.MarkupLineInterpolated($"[dim]{Path.GetFileName(list.File)}, {Inv($"{list.DurationMs / 1000:F1}")} s[/]");
            console.WriteLine();
            WriteColumns(console, $"{"App",-30}", $"{"PID",8}{"WinUI events",14}  {"Launch",-10}WinUI");
            foreach (var process in list.Processes.Take(MaxListedApps))
            {
                console.WriteLine(($"  {Cell(process.Name ?? "(no name in the trace)", 28)}{Inv($"{process.Pid,8}{process.Events,14:N0}")}" +
                    $"  {(process.StartRecorded ? "recorded" : ""),-10}{WinUI(process)}").TrimEnd());
            }
            if (list.Processes.Count > MaxListedApps)
            {
                console.WriteLine(Inv($"  and {list.Processes.Count - MaxListedApps} more. --json lists all of them."));
            }
            console.WriteLine();
        }
        PrintImportWarnings(console, list.Warnings);
        if (list.Processes.Count > 0)
        {
            // Parts of Windows such as Explorer often have the most events.
            var app = list.Processes.Find(process => process.Framework == PerfTraceRuntime.WinUI3) ?? list.Processes[0];
            WriteCommandLine(console, list.Processes.Count == 1 ? "Import it" : "Import one",
            [
                "perf", "import", list.File, "--app", app.Pid.ToString(CultureInfo.InvariantCulture),
                "--output", directory ?? @".\traces\" + FolderName(app),
            ]);
        }
    }

    /// <summary>
    /// The app's name, unless it has characters that a shell acts on: people copy the command, and a trace from someone else can have
    /// any text as the name.
    /// </summary>
    private static string FolderName(PerfImportProcess app) =>
        Path.GetFileNameWithoutExtension(app.Name) is { Length: > 0 } name && name.All(c => char.IsLetterOrDigit(c) || " .-_".Contains(c))
            ? name : Inv($"app-{app.Pid}");

    private static void PrintImported(IAnsiConsole console, PerfImportResult result, string file)
    {
        // A path must stay in one piece, so it goes around the console's word wrap.
        void Write(string label, string text) => console.Profile.Out.Writer.WriteLine($"  {label,-14}{text}");

        console.WriteLine($"Imported {result.Process.Name ?? "the app"} (PID {result.Process.Pid}) from {file}.");
        Write("Directory", result.Directory);
        Write("Copied", string.Join(", ", result.Files));
        Write("Recording", Inv($"{result.DurationMs / 1000:F1} s") +
            (result.StartedUtc is { } started ? $", from {started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}" : ""));
        Write("Launch", result.Process.StartRecorded ? "recorded" : "not recorded");
        if (WinUI(result.Process) is { Length: > 0 } version)
        {
            Write("WinUI", version);
        }
        if (result.Coverage.NotRecorded.Count > 0)
        {
            console.Write(new Grid()
                .AddColumn(new GridColumn().Width(12).Padding(2, 0, 2, 0)).AddColumn(new GridColumn().Padding(0, 0, 0, 0))
                .AddRow(new Text("Not in it"), new Text(string.Join(", ", result.Coverage.NotRecorded))));
        }
        console.WriteLine();
        PrintImportWarnings(console, result.Warnings);
        WriteNext(console, result.Directory, result.Views.Contains("summary") ? [] :
            ["--view", result.Views.Contains("launch") ? "launch" : "explain"]);
    }

    private static void PrintImportWarnings(IAnsiConsole console, List<string> warnings)
    {
        foreach (var warning in warnings)
        {
            console.MarkupLineInterpolated($"[yellow]Note:[/] {warning}");
        }
        if (warnings.Count > 0)
        {
            console.WriteLine();
        }
    }

    private static string WinUI(PerfImportProcess process) =>
        process.WinUIVersion ?? (process.Framework == PerfTraceRuntime.WindowsXaml ? "in Windows" : "");
}
