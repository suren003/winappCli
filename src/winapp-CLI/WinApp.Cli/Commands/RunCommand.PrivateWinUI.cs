// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

internal partial class RunCommand
{
    public static Option<string?> ProfileWinUIOption { get; } = new("--profile-winui")
    {
        HelpName = "folder",
        Description = "With --profile: start the app with your own build of WinUI, without changing the app. The folder must hold Microsoft.UI.Xaml.dll and Microsoft.UI.Xaml.Controls.dll.",
    };

    public partial class Handler
    {
        private string? winUIFolder;

        /// <summary>Checks --profile-winui before anything is built.</summary>
        /// <returns>The exit code when the command can't go on.</returns>
        private async Task<int?> CheckPrivateWinUIAsync(ParseResult parse, bool json, CancellationToken token)
        {
            winUIFolder = null;
            if (parse.GetValue(ProfileWinUIOption) is not { } folder)
            {
                return null;
            }
            if (parse.GetValue(WithAliasOption))
            {
                return Fail("--profile-winui can't start the app through its alias. Remove --with-alias or --profile-winui.", json);
            }
            if (privateWinUI is null)
            {
                return Fail("Starting an app with your own WinUI DLLs is unavailable.", json);
            }
            try
            {
                winUIFolder = await privateWinUI.CheckAsync(folder, json, token);
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or ProfilerException or IOException or NotSupportedException)
            {
                if (json && ex is ProfilerException profiler)
                {
                    PerfCommand.EmitError(true, profiler.Code, profiler.Message);
                }
                return Fail(ex.Message, json);
            }
        }

        private async Task PreparePrivateWinUIAsync(PerfLaunchTarget app, bool json, CancellationToken token)
        {
            if (winUIFolder is not null)
            {
                profileRun!.PrivateWinUI = await privateWinUI!.PrepareAsync(app, winUIFolder, json, token);
            }
        }

        /// <summary>Starts the app with the user's own WinUI DLLs. Null when it starts the normal way.</summary>
        private async Task<ILaunchedProcess?> StartWithPrivateWinUIAsync(CancellationToken token) =>
            profileRun?.PrivateWinUI is { } own ? await own.StartAsync(token) : null;
    }
}
