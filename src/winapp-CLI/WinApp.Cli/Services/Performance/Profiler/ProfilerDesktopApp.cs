// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Serialization;
using WinApp.Cli.Helpers;
using WinApp.Cli.Telemetry;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What <c>winapp perf open</c> opened.</summary>
internal sealed record PerfOpenResult
{
    public int SchemaVersion { get; } = 1;
    public required string CaptureId { get; init; }
    public required string Directory { get; init; }
    /// <summary>The session file that the desktop app shows.</summary>
    public required string Session { get; init; }
    /// <summary>The process ID of the desktop app.</summary>
    public required int Pid { get; init; }
    /// <summary>What the recording is missing.</summary>
    public required List<string> Warnings { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PerfOpenResult))]
internal sealed partial class PerfOpenJsonContext : JsonSerializerContext;

/// <summary>Opens a recording in WinUI Profiler's desktop app, which stays open when winapp ends.</summary>
internal sealed class ProfilerDesktopApp(ProfilerTool tool, ProfilerSessions sessions)
{
    /// <summary>Starts the app and returns its process ID. A test replaces it, because the app opens a window.</summary>
    internal Func<ProcessStartInfo, int> Start { get; set; } = StartForUser;

    public async Task<PerfOpenResult> OpenAsync(string directory, bool json, CancellationToken token)
    {
        var capture = PerfCaptureDocument.Load(directory);
        if (!capture.Finalized)
        {
            throw new InvalidOperationException(capture.State == "stopping"
                ? "Windows is still closing the trace. The capture is complete at the latest when the app closes. " +
                  $"Check it with: winapp perf status {capture.Id}"
                : $"The recording is still running. Stop it first with: winapp perf stop {capture.Id}");
        }
        ProfilerSessions.EnsureReachedApp(capture);
        // The app first: without it, reading the recording would be for nothing.
        var app = await tool.LocateAsync(ProfilerParts.App, json, token);
        await using var session = await sessions.OpenAsync(capture, withFrameIds: false, json, token);

        var file = Path.Join(capture.Directory, ProfilerSessions.FolderName, ProfilerSessions.SessionFileName);
        var start = new ProcessStartInfo(app.Executable) { WorkingDirectory = app.Directory };
        start.ArgumentList.Add("--open");
        start.ArgumentList.Add(file);
        if (!TelemetryFactory.Get<ITelemetry>().IsTelemetryOn)
        {
            start.Environment[ProfilerTool.TelemetryOptOutVariable] = "1";
        }
        try
        {
            return new()
            {
                CaptureId = capture.Id,
                Directory = capture.Directory,
                Session = file,
                Pid = Start(start),
                Warnings = [.. session.Coverage.Reasons],
            };
        }
        catch (Win32Exception ex)
        {
            throw new ProfilerException(ProfilerException.Unavailable, $"WinUI Profiler could not be started: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Opens the window where the user sees it, and hands over no handle: a script that reads winapp's output would
    /// otherwise wait until the user closes the app.
    /// </summary>
    private static int StartForUser(ProcessStartInfo start)
    {
        using var process = OutlivingProcess.Start(start, UserDesktop.IsElsewhere ? UserDesktop.LaunchTarget : null);
        return process.Id;
    }
}
