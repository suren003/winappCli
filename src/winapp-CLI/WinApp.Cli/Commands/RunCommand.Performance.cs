// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

internal partial class RunCommand
{
    internal static bool IsProfileInvocation(ParseResult parse) =>
        parse.CommandResult.Command.Name == "run" && parse.GetResult(ProfileOption) is not null;

    internal static void EmitProfileParseError(string message) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(new RunCommandResult { Error = message },
            RunCommandJsonContext.Default.RunCommandResult));

    public static Option<string?> ProfileOption { get; } = new("--profile")
    {
        HelpName = "folder",
        Description = "Record WinUI 3 performance ETW to an empty directory. By default it attaches after the app starts, so early startup events may be missed; use --profile-mode elevated to record startup. The recording holds texts from the app, including what is typed into text boxes.",
    };
    public static Option<string> ProfileModeOption { get; } = new Option<string>("--profile-mode")
    {
        Description = "With --profile: 'attach' (default) records after the app starts, without elevation. 'elevated' asks for administrator approval (UAC) for the recorder only, and starts recording before launch so startup is captured. It also records GPU memory, and the names of other programs that open a window meanwhile.",
        DefaultValueFactory = _ => PerfProfileModes.Attach,
    }.AcceptOnlyFromAmong(PerfProfileModes.Attach, PerfProfileModes.Elevated);
    public static Option<string> ProfileStacksOption { get; } = new Option<string>("--profile-stacks")
    {
        Description = "With --profile: 'none' (default), or 'all' to also record which C++ and C# functions each thread runs, DLL loads, and hard page faults. 'all' turns on --profile-mode elevated. The recording then also holds the names and command lines of all running programs.",
        DefaultValueFactory = _ => PerfStackModes.None,
    }.AcceptOnlyFromAmong(PerfStackModes.None, PerfStackModes.All);
    public static Option<bool> ProfileWaitsOption { get; } = new("--profile-waits")
    {
        Description = "With --profile: also record where threads wait, such as for a lock or for another thread, and what wakes them. Turns on --profile-stacks all, and records 10 seconds unless you set --profile-duration-sec.",
    };
    public static Option<string> ProfileMarkersOption { get; } = new("--profile-markers")
    {
        HelpName = "file",
        Description = "With --profile: record your own launch steps, such as an event that your app writes. Start with a copy of markers.json from an elevated recording, and add your steps. Turns on --profile-mode elevated.",
    };
    public static Option<int> ProfileDurationOption { get; } = new("--profile-duration-sec")
    {
        HelpName = "seconds",
        Description = "With --profile: trace for 1-300 seconds; stopping the trace does not stop the app.",
        DefaultValueFactory = _ => 30,
    };
    public static Option<int> ProfileSizeOption { get; } = new("--profile-max-size-mib")
    {
        HelpName = "MiB",
        Description = "With --profile: maximum raw ETL size, 1-1024 MiB.",
        DefaultValueFactory = _ => 512,
    };

    public partial class Handler
    {
        private PerfRunCapture? profileRun;

        public override async Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken = default)
        {
            profileRun = null;
            var directory = parseResult.GetValue(ProfileOption);
            var json = parseResult.GetValue(WinAppRootCommand.JsonOption);
            if (directory is null)
            {
                if (parseResult.GetResult(ProfileDurationOption) is { Implicit: false } ||
                    parseResult.GetResult(ProfileSizeOption) is { Implicit: false } ||
                    parseResult.GetResult(ProfileModeOption) is { Implicit: false } ||
                    parseResult.GetResult(ProfileStacksOption) is { Implicit: false } ||
                    parseResult.GetResult(ProfileWaitsOption) is { Implicit: false } ||
                    parseResult.GetResult(ProfileMarkersOption) is not null ||
                    parseResult.GetResult(ProfileWinUIOption) is not null)
                {
                    return Fail("--profile-duration-sec, --profile-max-size-mib, --profile-mode, --profile-stacks, --profile-waits, --profile-markers and --profile-winui require --profile.", json);
                }
                return await InvokeCoreAsync(parseResult, cancellationToken);
            }
            if (!ExecutionTargetSelection.Resolve(parseResult).IsLocal)
            {
                return Fail("--profile only records on this machine. Remove --on sandbox or --profile.", json);
            }
            var duration = parseResult.GetValue(ProfileDurationOption);
            var size = parseResult.GetValue(ProfileSizeOption);
            if (duration is < 1 or > 300 || size is < 1 or > 1024 || parseResult.GetValue(NoLaunchOption))
            {
                return Fail("--profile requires launching the app, a duration of 1-300 seconds and a size of 1-1024 MiB.", json);
            }
            if (perfCaptureService is null)
            {
                return Fail("The performance capture service is unavailable.", json);
            }
            string mode;
            PerfRecordingOptions options;
            try
            {
                (mode, options) = PerfCommand.RecordingOptions(parseResult, ProfileModeOption, ProfileStacksOption, ProfileWaitsOption, ProfileMarkersOption);
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message, json);
            }
            try
            {
                profileRun = new(perfCaptureService, directory, PerfCommand.DurationSec(parseResult, ProfileDurationOption, options),
                    size, mode, parseResult.GetValue(DebugOutputOption), options);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Fail("Invalid profile directory: " + ex.Message, json);
            }
            using var gatedCancellation = new CancellationTokenSource();
            var cancelTask = Task.CompletedTask;
            using var registration = cancellationToken.Register(() => cancelTask = CancelAfterCaptureAsync());
            var exit = 1;
            try
            {
                exit = await InvokeCoreAsync(parseResult, gatedCancellation.Token);
            }
            finally
            {
                registration.Dispose();
                await cancelTask;
                if (!parseResult.GetValue(DetachOption) || exit != 0 || profileRun.Error is not null)
                {
                    await profileRun.CloseAsync();
                }
            }
            if (profileRun.Error is { } error)
            {
                PerfCommand.EmitError(json, "profile_incomplete", error, true);
                return exit == 0 ? 1 : exit;
            }
            return exit;

            async Task CancelAfterCaptureAsync()
            {
                await profileRun.StopAsync();
                await gatedCancellation.CancelAsync();
            }
        }

        /// <param name="scope">The app about to launch, so an elevated capture records only that app.</param>
        private async Task PrepareProfileAsync(PerfEtwScope scope, CancellationToken token)
        {
            if (profileRun is not null)
            {
                await profileRun.PrepareAsync(scope, token);
            }
        }

        /// <summary>Scopes an elevated capture to the current user's registration of the package.</summary>
        private Task PreparePackageProfileAsync(string? packageFamilyName, CancellationToken token)
        {
            if (profileRun is not { Elevated: true })
            {
                return PrepareProfileAsync(new(), token);
            }
            var fullName = string.IsNullOrWhiteSpace(packageFamilyName)
                ? null
                : appLauncherService.GetRegisteredPackageOrThrow(packageFamilyName)?.FullName;
            return PrepareProfileAsync(new(PackageFullName: fullName), token);
        }

        private async Task BindProfileAsync(uint pid, DateTime launchedAfter, CancellationToken token)
        {
            if (profileRun is null)
            {
                return;
            }
            await profileRun.BindAsync(pid, launchedAfter, token);
            if (profileRun.Error is null)
            {
                if (profileRun.Elevated)
                {
                    logger.LogInformation("Performance capture {CaptureId}: {Directory}. Recording from launch.",
                        profileRun.CaptureId, profileRun.Directory);
                }
                else
                {
                    logger.LogInformation("Performance capture {CaptureId}: {Directory}. Early startup may be missing; use --profile-mode elevated to record it.",
                        profileRun.CaptureId, profileRun.Directory);
                }
                if (profileRun.PrivateWinUI is { } own)
                {
                    logger.LogInformation("The app runs with WinUI from {Folder}.", own.Source.Folder);
                }
                if (profileRun.Debugger)
                {
                    logger.LogWarning("Debugger pauses perturb performance timings.");
                }
            }
            else
            {
                logger.LogError("Performance capture failed: {Error}", profileRun.Error);
            }
        }
    }
}

internal sealed record RunProfileResult(string? CaptureId, string Directory, string State, string StartupCoverage, string? Error,
    string[]? Warnings = null, string? WinUIFolder = null);

internal sealed class PerfRunCapture(PerfCaptureService service, string directory, int duration, int size, string mode,
    bool debugger, PerfRecordingOptions? options = null)
{
    private PerfControlRegistration? registration;
    private PerfCaptureDocument? capture;
    private Task? stopping;
    private readonly object gate = new();
    // Starting an app with other WinUI DLLs can take WinUI Profiler almost a minute.
    private const int PrivateWinUIBindTimeoutSec = 120;
    /// <summary>Set when the app starts with the user's own WinUI DLLs.</summary>
    public PrivateWinUILaunch? PrivateWinUI { get; set; }
    public string Directory { get; } = Path.GetFullPath(directory);
    public string? CaptureId => registration?.Id;
    public bool Debugger { get; } = debugger;
    public bool Elevated { get; } = mode == PerfProfileModes.Elevated;
    public string? Error { get; private set; }
    public PerfCaptureDocument? Capture => capture;
    public RunProfileResult Result => new(CaptureId, Directory, Error is not null ? "failed" : capture?.State ?? "starting",
        capture?.StartupCoverage ?? "unknown", Error,
        capture is null ? null : [.. capture.Warnings, .. capture.ProviderStates.Where(p => p.Error is not null).Select(p => p.Error!)],
        PrivateWinUI?.Source.Folder);

    public async Task PrepareAsync(PerfEtwScope scope, CancellationToken token)
    {
        if (Elevated && scope.IsEmpty)
        {
            throw new InvalidOperationException(
                "Cannot identify the app for elevated performance recording. To record after launch, use --profile-mode attach and leave out options that need an elevated recording.");
        }
        registration = await service.PrepareAsync(Directory, duration, size, mode, token,
            PrivateWinUI is null ? options : (options ?? new()) with { BindTimeoutSec = PrivateWinUIBindTimeoutSec });
        if (Elevated)
        {
            capture = await PerfCaptureService.ArmAsync(registration, scope, token, Winapp(), PrivateWinUI?.Source);
        }
    }

    public async Task BindAsync(uint pid, DateTime launchedAfter, CancellationToken token)
    {
        try
        {
            var identity = PrivateWinUI?.Process ?? Identify(checked((int)pid));
            var existing = identity.CreationUtc < launchedAfter;
            capture = await PerfCaptureService.BindAsync(registration!, identity,
                existing ? "attached-to-existing; startup not recorded" :
                Elevated ? "recorded from launch (elevated session)" : "post-launch attachment; early startup may be missing",
                Debugger, token, existing ? null : Winapp(), PrivateWinUI?.Source);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private static PerfProcessIdentity Winapp() => Identify(Environment.ProcessId);

    private static PerfProcessIdentity Identify(int pid)
    {
        using var process = Process.GetProcessById(pid);
        return PerfProcessIdentity.Read(process);
    }

    /// <summary>Ends the recording, and removes what was made for the start of the app once the app has closed.</summary>
    public async Task CloseAsync()
    {
        await StopAsync();
        if (PrivateWinUI is { } own)
        {
            await own.RemoveAsync();
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            if (registration is null)
            {
                return Task.CompletedTask;
            }
            return stopping ??= StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        if (registration is null)
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            capture = await service.ControlAsync(registration.Id, "stop", null, timeout.Token);
            if (capture.State != "completed")
            {
                Error ??= capture.State == "stopping" ? PerfCommand.StillStopping(capture.Id)
                    : capture.Error ?? "The requested performance capture is incomplete.";
            }
        }
        catch (Exception ex)
        {
            Error ??= "Could not finalize the performance capture: " + ex.Message;
        }
    }
}
