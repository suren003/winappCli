// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand
{
    private static Command CreateOpenCommand(ProfilerDesktopApp desktopApp, IAnsiConsole console)
    {
        var open = new Command("open", "Open a finished recording in a window, in the desktop app of WinUI Profiler. winapp starts the app and returns. The app shows the recording, but not the process counters and snapshots that winapp keeps next to it. winapp builds the app once after you allow it, which needs Visual Studio.");
        var directory = new Argument<string>("directory") { Description = "Capture directory containing capture.json." };
        open.Arguments.Add(directory);
        Configure(open);
        open.SetAction(async (parse, token) => await ExecuteAsync(parse, async () =>
        {
            var json = parse.GetValue(WinAppRootCommand.JsonOption);
            var path = parse.GetRequiredValue(directory);
            var result = await desktopApp.OpenAsync(path, json, token);
            if (json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(result, PerfOpenJsonContext.Default.PerfOpenResult));
                return 0;
            }
            PrintWarnings(console, result.Warnings);
            // A path must stay in one piece, so it goes around the console's word wrap.
            console.Profile.Out.Writer.WriteLine(Inv($"Opened {path} in WinUI Profiler (PID {result.Pid})."));
            return 0;
        }));
        return open;
    }
}
