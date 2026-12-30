// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using Spectre.Console;
using WinApp.Cli.Telemetry;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>A WinUI Profiler this winapp can run.</summary>
/// <param name="Directory">The folder with its program.</param>
/// <param name="Identity">Differs between profilers that can read a trace differently.</param>
/// <param name="FileName">The name of the program: the command line, or the desktop app.</param>
internal sealed record ProfilerInstallation(string Directory, string Identity, string FileName = ProfilerToolCache.Executable)
{
    public string Executable => Path.Join(Directory, FileName);
}

/// <summary>
/// Finds WinUI Profiler, or gets it after the user agreed, and runs its command line. winapp starts it with the user's
/// own rights and never asks Windows for more.
/// </summary>
internal sealed class ProfilerTool(ProfilerToolCache cache, UserSettings settings, IProcessRunner runner, IAnsiConsole console)
{
    /// <summary>A folder with the user's own WinUI Profiler build, used instead of the version winapp builds.</summary>
    internal const string DirectoryVariable = "WINAPP_PROFILER_DIR";

    internal const string TelemetryOptOutVariable = "WINUI_TOOLS_TELEMETRY_OPTOUT";
    private const string OwnAppFolder = "App";
    private const string AllowCommand = "winapp config set perf.profiler allow";

    // The .NET host's exit codes for "no .NET found" and "not the .NET version this program needs".
    private const int NoDotNet = unchecked((int)0x80008083);
    private const int NoDotNetVersion = unchecked((int)0x80008096);

    private bool _ownBuildNoted;

    public async Task<ProfilerInstallation> LocateAsync(ProfilerParts parts, bool json, CancellationToken token)
    {
        var permission = settings.Get(UserSettings.PerfProfiler).Value;
        if (permission == "off")
        {
            throw new ProfilerException(ProfilerException.Unavailable,
                $"This needs WinUI Profiler, which is turned off for winapp. Turn it on with: {AllowCommand}");
        }
        if (Environment.GetEnvironmentVariable(DirectoryVariable) is { } own && !string.IsNullOrWhiteSpace(own))
        {
            return UseOwnBuild(own.Trim(), parts, json);
        }
        if (cache.Find(parts) is not { } directory)
        {
            if (permission != "allow")
            {
                await AskAsync(parts, json, token);
            }
            directory = await BuildAsync(parts, json, token);
        }
        return parts == ProfilerParts.App
            ? new(directory, "", ProfilerToolCache.AppExecutable)
            : new(directory, Version(directory));
    }

    /// <summary>Runs one profiler command and returns what it printed to standard output.</summary>
    /// <param name="progress">
    /// Gets each line of standard error as soon as it is written. Without it, the user sees them at the end.
    /// </param>
    public async Task<string> RunAsync(ProfilerInstallation profiler, IReadOnlyList<string> arguments, bool json, CancellationToken token,
        Action<string>? progress = null)
    {
        var result = await ExecuteAsync(profiler, arguments, json, null, token, progress);
        if (result.ExitCode == 3 && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            // The answer says which data the recording lacks.
            return result.StandardOutput;
        }
        if (result.ExitCode != 0)
        {
            throw Failure(profiler, result);
        }
        if (!json && progress is null && result.StandardError.Trim() is { Length: > 0 } notes)
        {
            await Console.Error.WriteLineAsync(notes);
        }
        return result.StandardOutput;
    }

    /// <summary>Runs one profiler command to its end and hands over each line it prints as soon as it is there.</summary>
    public async Task<ProcessRunResult> ExecuteAsync(ProfilerInstallation profiler, IReadOnlyList<string> arguments, bool json,
        Action<string>? onOutputLine, CancellationToken token, Action<string>? onErrorLine = null)
    {
        var environment = new Dictionary<string, string>();
        // With --json nobody sees the profiler's one-time telemetry notice, so it sends nothing until it was shown.
        if (!TelemetryFactory.Get<ITelemetry>().IsTelemetryOn || (json && !TelemetryNoticeShown()))
        {
            environment[TelemetryOptOutVariable] = "1";
        }
        ProcessRunResult result;
        try
        {
            result = await runner.RunAsync(new(profiler.Executable, arguments, Environment: environment), onOutputLine, onErrorLine, cancellationToken: token);
            if (result.ExitCode is NoDotNet or NoDotNetVersion && Environment.GetEnvironmentVariable("DOTNET_ROOT") is null &&
                ProfilerSourceBuild.FindTool("dotnet.exe") is { } dotnet)
            {
                // A .NET installed for one user is on PATH but unknown to programs that need it.
                environment["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet)!;
                result = await runner.RunAsync(new(profiler.Executable, arguments, Environment: environment), onOutputLine, onErrorLine, cancellationToken: token);
            }
        }
        catch (Win32Exception ex)
        {
            throw new ProfilerException(ProfilerException.Unavailable, $"WinUI Profiler could not be started: {ex.Message}", ex);
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>What to tell the user about a profiler command that ended with an error.</summary>
    public static ProfilerException Failure(ProfilerInstallation profiler, ProcessRunResult result)
    {
        var lines = result.StandardError.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return result.ExitCode switch
        {
            NoDotNet or NoDotNetVersion => new ProfilerException(ProfilerException.Unavailable,
                "WinUI Profiler needs the .NET 10 runtime. Install it with: winget install Microsoft.DotNet.Runtime.10"),
            // Its usage text follows the first line.
            2 => new ProfilerException(ProfilerException.Failed,
                $"WinUI Profiler in {profiler.Directory} doesn't match this winapp version: {lines.FirstOrDefault() ?? "it refused the request."}"),
            3 => new ProfilerException(ProfilerException.Failed, "WinUI Profiler could not answer. " + string.Join(' ', lines)),
            var code => new ProfilerException(ProfilerException.Failed,
                $"WinUI Profiler stopped unexpectedly with exit code {code}. {lines.LastOrDefault()}".TrimEnd()),
        };
    }

    private ProfilerInstallation UseOwnBuild(string directory, ProfilerParts parts, bool json)
    {
        var profiler = new ProfilerInstallation(directory, "");
        if (!Path.IsPathFullyQualified(directory) || !File.Exists(profiler.Executable))
        {
            throw new ProfilerException(ProfilerException.Unavailable,
                $"{DirectoryVariable} is set to '{directory}', but there is no {ProfilerToolCache.Executable} in it. Set it to the full path of a WinUI Profiler build, or clear it.");
        }
        if (parts == ProfilerParts.App)
        {
            var app = new ProfilerInstallation(Path.Join(directory, OwnAppFolder), "", ProfilerToolCache.AppExecutable);
            return File.Exists(app.Executable) ? app : throw new ProfilerException(ProfilerException.Unavailable,
                $"The WinUI Profiler in {DirectoryVariable} ('{directory}') has no desktop app. Build it with its scripts\\Build-App.ps1 and copy the folder with {ProfilerToolCache.AppExecutable} to {app.Directory}.");
        }
        if (parts == ProfilerParts.Full && !File.Exists(Path.Join(directory, "ConnectionPayloads", "manifest.json")))
        {
            throw new ProfilerException(ProfilerException.Unavailable,
                $"The WinUI Profiler in {DirectoryVariable} ('{directory}') has no native parts, so it can't connect to an app. Build it with its scripts\\Build-Cli.ps1.");
        }
        var version = Version(directory);
        if (!json && !_ownBuildNoted && !version.EndsWith("+" + ProfilerSourceBuild.Revision, StringComparison.OrdinalIgnoreCase))
        {
            _ownBuildNoted = true;
            Console.Error.WriteLine($"Using WinUI Profiler {version} from {DirectoryVariable}, not the version this winapp was tested with.");
        }
        // Two builds of one commit can differ while someone works on the profiler.
        var built = File.GetLastWriteTimeUtc(Path.Join(directory, "WinUIProfiler.Core.dll"));
        return profiler with { Identity = $"{version} {built:yyyy-MM-ddTHH:mm:ss.fffffffZ}" };
    }

    private async Task AskAsync(ProfilerParts parts, bool json, CancellationToken token)
    {
        var what = "This needs WinUI Profiler. winapp downloads its source code from github.com/microsoft/microsoft-ui-xaml and builds it on this PC, once for each winapp version.";
        if (json || !console.Profile.Capabilities.Interactive)
        {
            throw new ProfilerException(ProfilerException.ConsentRequired, $"{what} To allow that, run: {AllowCommand}");
        }
        console.WriteLine(what);
        console.WriteLine(ProfilerSourceBuild.Requirements(parts));
        if (!await console.PromptAsync(new ConfirmationPrompt("Build and use WinUI Profiler?"), token))
        {
            throw new ProfilerException(ProfilerException.ConsentRequired, $"WinUI Profiler was not built. To allow it later, run: {AllowCommand}");
        }
        settings.Set(UserSettings.PerfProfiler, new("allow"));
    }

    private async Task<string> BuildAsync(ProfilerParts parts, bool json, CancellationToken token)
    {
        if (!json)
        {
            await Console.Error.WriteLineAsync($"Building {ProfilerSourceBuild.Name(parts)} for the first use...");
        }
        try
        {
            return await cache.GetAsync(parts, json ? null : Console.Error.WriteLine, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            PlatformNotSupportedException or Win32Exception)
        {
            throw new ProfilerException(ProfilerException.Unavailable, $"WinUI Profiler could not be built. {ex.Message}", ex);
        }
    }

    private static string Version(string directory) =>
        FileVersionInfo.GetVersionInfo(Path.Join(directory, "WinUIProfiler.Cli.dll")).ProductVersion ?? "unknown";

    private static bool TelemetryNoticeShown() => File.Exists(Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUITools", "notice-shown"));
}
