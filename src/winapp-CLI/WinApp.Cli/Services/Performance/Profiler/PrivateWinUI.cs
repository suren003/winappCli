// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// Starts an app with the user's own WinUI DLLs. WinUI Profiler makes a folder with copies of them for this one start, so
/// the app and its Windows App SDK stay as they are.
/// </summary>
internal sealed class PrivateWinUI(ProfilerTool tool)
{
    /// <summary>
    /// Starts a packaged app, because WinUI Profiler asks Windows for it through a COM surrogate. Other apps are started by
    /// the profiler itself, which reports no launch steps.
    /// </summary>
    internal const string PackagedAppLauncher = "dllhost.exe";

    private static readonly string[] Dlls = ["Microsoft.UI.Xaml.dll", "Microsoft.UI.Xaml.Controls.dll"];
    private static readonly TimeSpan RemovalTimeout = TimeSpan.FromSeconds(15);

    private ProfilerInstallation? _profiler;

    /// <summary>
    /// Checks what doesn't depend on the app: the user's folder, and WinUI Profiler with its native parts, which the user is
    /// asked for if they aren't there yet.
    /// </summary>
    /// <returns>The full path of the user's folder.</returns>
    public async Task<string> CheckAsync(string folder, bool json, CancellationToken token)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(path))
        {
            throw new ArgumentException($"The WinUI folder '{path}' doesn't exist.");
        }
        if (Array.Find(Dlls, dll => !File.Exists(Path.Join(path, dll))) is { } missing)
        {
            throw new ArgumentException($"'{path}' has no {missing}. It must hold {Dlls[0]} and {Dlls[1]} of one WinUI build.");
        }
        if (_profiler is null)
        {
            _profiler = await tool.LocateAsync(ProfilerParts.Full, json, token);
            await RemoveUnusedAsync(json, token);
        }
        return path;
    }

    /// <summary>Removes what was made for apps that have closed since the last time.</summary>
    private async Task RemoveUnusedAsync(bool json, CancellationToken token)
    {
        try
        {
            await tool.RunAsync(_profiler!, ["private-runtime", "cleanup", "--json"], json, token);
        }
        catch (ProfilerException)
        {
            // It only takes space, and the next start with own DLLs tries again.
        }
    }

    /// <summary>Makes the folder with which the app then starts. Call it before anything is recorded.</summary>
    public async Task<PrivateWinUILaunch> PrepareAsync(PerfLaunchTarget app, string folder, bool json, CancellationToken token)
    {
        CheckApp(app);
        folder = await CheckAsync(folder, json, token);
        var prepared = await RunAsync(["prepare", app.Executable is null ? "--aumid" : "--exe", app.Executable ?? app.Name, "--dlls", folder],
            PrivateWinUIAnswersContext.Default.PreparedAnswer, json, token);
        return new(this, app, folder, prepared.Prepared, json);
    }

    private static void CheckApp(PerfLaunchTarget app)
    {
        // The third part of a package's full name is its architecture.
        var architecture = app.Executable is { } executable
            ? PeHelper.DetectPeArchitecture(executable)
            : app.Scope.PackageFullName?.Split('_').ElementAtOrDefault(2);
        if (string.Equals(architecture, "x86", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{app.Name} is an x86 app. Only x64 and ARM64 apps can start with your own WinUI DLLs.");
        }
        if (app.Executable is null && !string.IsNullOrEmpty(app.Arguments))
        {
            throw new ArgumentException(
                "A packaged app can't get arguments when it starts with your own WinUI DLLs. Leave out the arguments, or record without your own DLLs.");
        }
    }

    internal async Task<T> RunAsync<T>(IReadOnlyList<string> arguments, JsonTypeInfo<T> type, bool json, CancellationToken token)
    {
        var result = await tool.ExecuteAsync(_profiler!, ["private-runtime", .. arguments, "--json"], json, null, token);
        return result.ExitCode == 0 ? ProfilerSession.Parse(result.StandardOutput, type) : throw Failure(result);
    }

    private ProfilerException Failure(ProcessRunResult result) =>
        result.ExitCode == 3 && result.StandardError.Trim() is { Length: > 0 } problem
            ? new(ProfilerException.Failed, problem)
            : ProfilerTool.Failure(_profiler!, result);

    internal async Task RemoveAsync(string prepared, bool json)
    {
        using var timeout = new CancellationTokenSource(RemovalTimeout);
        try
        {
            await tool.ExecuteAsync(_profiler!, ["private-runtime", "remove", "--prepared", prepared, "--json"], json, null, timeout.Token);
        }
        catch (Exception ex) when (ex is ProfilerException or OperationCanceledException)
        {
            // The next start with own DLLs tries again.
        }
    }
}

/// <summary>An app that is ready to start with the user's own WinUI DLLs.</summary>
/// <param name="prepared">The folder that WinUI Profiler made for this start.</param>
internal sealed class PrivateWinUILaunch(PrivateWinUI owner, PerfLaunchTarget app, string folder, string prepared, bool json)
{
    /// <summary>What the recording keeps about the DLLs.</summary>
    public PerfPrivateWinUI Source { get; private set; } = new(folder);

    /// <summary>The app's process, once it runs.</summary>
    public PerfProcessIdentity? Process { get; private set; }

    /// <summary>
    /// Starts the app with normal rights, also when winapp runs as administrator, and returns when the app has loaded the
    /// DLLs. Disposing the result doesn't close the app.
    /// </summary>
    public async Task<ILaunchedProcess> StartAsync(CancellationToken token)
    {
        List<string> arguments = ["launch", "--prepared", prepared, "--trust-local-binaries"];
        if (!string.IsNullOrEmpty(app.Arguments))
        {
            arguments.AddRange(["--arguments", app.Arguments]);
        }
        var started = await owner.RunAsync(arguments, PrivateWinUIAnswersContext.Default.StartedAnswer, json, token);
        var identity = new PerfProcessIdentity(started.ProcessId, DateTime.FromFileTimeUtc(started.CreationTimeFileTime));
        try
        {
            var process = identity.Open();
            // An open handle keeps the exit code of a process that .NET didn't start itself.
            _ = process.SafeHandle;
            Source = Source with { LauncherPid = started.LauncherProcessId };
            Process = identity;
            return new LaunchedProcess(process);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw app.Exited();
        }
    }

    /// <summary>Removes the folder that was made for this start. While the app runs it stays, and a later start removes it.</summary>
    public Task RemoveAsync() => owner.RemoveAsync(prepared, json);
}

/// <param name="Prepared">The folder that was made.</param>
internal sealed record PreparedAnswer(string Prepared);

/// <param name="ProcessId">The process with the app's window, also when the app's first process started another one.</param>
internal sealed record StartedAnswer(int ProcessId, long CreationTimeFileTime, int? LauncherProcessId);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PreparedAnswer))]
[JsonSerializable(typeof(StartedAnswer))]
internal sealed partial class PrivateWinUIAnswersContext : JsonSerializerContext;
