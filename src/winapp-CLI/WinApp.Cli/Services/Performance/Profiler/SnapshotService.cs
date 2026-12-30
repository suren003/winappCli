// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <param name="CaptureId">The recording the snapshots belong to, or null to save them to <paramref name="Output"/>.</param>
/// <param name="Pid">The app, when there is no recording.</param>
/// <param name="Name">The first snapshot's name; null for snapshot-1, snapshot-2, ... or the name of the file.</param>
/// <param name="EverySec">The time from the start of one snapshot to the start of the next; null for a single one.</param>
internal sealed record SnapshotRequest(string? CaptureId, int Pid, string? Output, string? Name, double? EverySec, int Count);

/// <param name="Id">Its ID in the recording, or its place in the series when there is no recording.</param>
/// <param name="TimeMs">When it began, on the clock of the recording's views. Null when there is no recording.</param>
internal sealed record SavedSnapshot(string Id, string Name, string File, int Elements, int Visuals,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] long StartQpc,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] long EndQpc, double? TimeMs);

internal sealed record SnapshotProcess(int Pid, string Name, DateTime CreationUtc);

internal sealed class SnapshotResult
{
    public int SchemaVersion { get; init; } = 1;
    public string? CaptureId { get; init; }
    /// <summary>The recording's folder, for <c>winapp perf analyze</c>.</summary>
    public string? Directory { get; init; }
    public required SnapshotProcess Process { get; init; }
    public required int Requested { get; init; }
    public List<SavedSnapshot> Snapshots { get; } = [];
}

/// <param name="ProblemCode">Null when everything that was asked for is there.</param>
internal sealed record SnapshotRun(SnapshotResult Result, string? ProblemCode = null, string? Problem = null);

/// <summary>Has WinUI Profiler save an app's element and visual trees, into a running recording or as separate files.</summary>
internal sealed class SnapshotService(ProfilerTool tool, PerfCaptureService captures)
{
    private static readonly TimeSpan RecordingCheck = TimeSpan.FromMilliseconds(500);

    // Tests replace these two, because they can't start and close a WinUI 3 app.
    internal Func<int, DateTime?, CancellationToken, Task<SnapshotTarget>> OpenTargetAsync { get; set; } = SnapshotTarget.OpenAsync;
    internal Func<PerfProcessIdentity, bool> IsRunning { get; set; } = PerfCaptureService.IsRunning;

    /// <summary>Where finished snapshots go.</summary>
    /// <param name="SaveAsync">Gives a finished file its place in the series, counted from 1. Also returns what is missing about it.</param>
    private sealed record Destination(string Folder, Func<SnapshotEventData, int, Task<(SavedSnapshot Saved, string? Problem)>> SaveAsync);

    /// <param name="onSaved">Called for each snapshot as soon as its file is complete.</param>
    public async Task<SnapshotRun> TakeAsync(SnapshotRequest request, bool json, Action<SavedSnapshot> onSaved, CancellationToken token)
    {
        var capture = request.CaptureId is { } id ? await OpenRecordingAsync(id, token) : null;
        var target = await OpenTargetAsync(capture?.Target!.Pid ?? request.Pid, capture?.Target!.CreationUtc, token);
        var destination = capture is null ? ToFiles(request) : ToRecording(capture, request);
        var profiler = await tool.LocateAsync(ProfilerParts.Full, json, token);
        if (capture is not null)
        {
            // Building the profiler takes minutes, and the recording may have ended meanwhile.
            await OpenRecordingAsync(capture.Id, token);
        }
        var result = new SnapshotResult
        {
            CaptureId = capture?.Id,
            Directory = capture?.Directory,
            Process = new(target.Identity.Pid, target.Name, target.Identity.CreationUtc),
            Requested = request.Count,
        };
        var isNew = !Directory.Exists(destination.Folder);
        // The profiler writes here, so that a file only gets its place when it is complete.
        var staging = Path.Join(destination.Folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(staging);
        try
        {
            return await RunAsync(profiler, request, target, capture?.Worker, destination, staging, result, json, onSaved, token);
        }
        finally
        {
            Discard(staging, isNew ? destination.Folder : null);
        }
    }

    private async Task<SnapshotRun> RunAsync(ProfilerInstallation profiler, SnapshotRequest request, SnapshotTarget target,
        PerfProcessIdentity? recorder, Destination destination, string staging, SnapshotResult result, bool json,
        Action<SavedSnapshot> onSaved, CancellationToken token)
    {
        List<string> arguments =
        [
            "snapshot", "capture", "--pid", target.Identity.Pid.ToString(CultureInfo.InvariantCulture),
            "--creation-time", target.Identity.CreationUtc.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture),
            "--no-recording", "--trust-local-binaries", "--out", Path.Join(staging, "snapshot.json"), "--json",
        ];
        if (request.EverySec is { } every)
        {
            arguments.AddRange(["--count", request.Count.ToString(CultureInfo.InvariantCulture),
                "--interval", every.ToString(CultureInfo.InvariantCulture)]);
        }

        var finished = Channel.CreateUnbounded<SnapshotEventData>();
        var snapshots = result.Snapshots;
        string? missing = null;
        var recordingEnded = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var run = ExecuteAsync();
        try
        {
            while (await WaitForNextAsync())
            {
                while (finished.Reader.TryRead(out var data))
                {
                    var (saved, problem) = await destination.SaveAsync(data, snapshots.Count + 1);
                    missing ??= problem;
                    snapshots.Add(saved);
                    onSaved(saved);
                }
            }
            var ended = await run;
            if (snapshots.Count == request.Count)
            {
                return Complete();
            }
            var closed = !IsRunning(target.Identity);
            if (snapshots.Count == 0)
            {
                throw closed
                    ? new SnapshotTargetException("The app closed before its element tree was saved. Start it again and retry.")
                    : Failure(profiler, ended);
            }
            return new(result, "partial_data", closed
                ? $"The app closed after {snapshots.Count} of {request.Count} snapshots."
                : $"Only {snapshots.Count} of {request.Count} snapshots were saved. {Failure(profiler, ended).Message}");
        }
        catch (OperationCanceledException) when (recordingEnded && !token.IsCancellationRequested)
        {
            return new(result, "partial_data", $"The recording ended after {snapshots.Count} of {request.Count} snapshots.");
        }
        catch (OperationCanceledException) when (snapshots.Count > 0)
        {
            return snapshots.Count == request.Count
                ? Complete()
                : new(result, "cancelled", $"Stopped after {snapshots.Count} of {request.Count} snapshots.");
        }
        catch (Exception ex) when (snapshots.Count > 0 && ex is IOException or UnauthorizedAccessException)
        {
            return new(result, "partial_data", $"Only {snapshots.Count} of {request.Count} snapshots were saved. {ex.Message}");
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        SnapshotRun Complete() => new(result, missing is null ? null : "partial_data", missing);

        async Task<ProcessRunResult> ExecuteAsync()
        {
            try
            {
                return await tool.ExecuteAsync(profiler, arguments, json, line =>
                {
                    if (Parse(line) is { Type: "snapshot", Data: { Path: not null } data })
                    {
                        finished.Writer.TryWrite(data);
                    }
                }, stop.Token);
            }
            finally
            {
                finished.Writer.TryComplete();
            }
        }

        async Task<bool> WaitForNextAsync()
        {
            var next = finished.Reader.WaitToReadAsync(CancellationToken.None).AsTask();
            while (await Task.WhenAny(next, Task.Delay(RecordingCheck, CancellationToken.None)) != next)
            {
                // What a series adds after its recording has ended wouldn't belong to it.
                if (snapshots.Count > 0 && recorder is not null && !IsRunning(recorder))
                {
                    recordingEnded = true;
                    await stop.CancelAsync();
                }
            }
            return await next;
        }
    }

    private async Task<PerfCaptureDocument> OpenRecordingAsync(string id, CancellationToken token)
    {
        var capture = await captures.ControlAsync(id, "status", null, token);
        if (capture.Finalized || capture.State == "stopping")
        {
            throw new InvalidOperationException("This recording has already ended. " +
                (capture.Target is { } target && IsRunning(target)
                    ? $"To save the app's element tree as it is at the moment, run: winapp perf snapshot --app {target.Pid} --output <file>"
                    : "Snapshots can only be added while it runs."));
        }
        return capture is { State: "recording", Target: not null }
            ? capture
            : throw new InvalidOperationException("The recording hasn't found its app yet. Retry in a moment.");
    }

    private static Destination ToFiles(SnapshotRequest request)
    {
        var output = Path.GetFullPath(request.Output!);
        var fileName = Path.GetFileNameWithoutExtension(output);
        if (fileName.Length == 0 || Path.GetDirectoryName(output) is not { } folder)
        {
            throw new ArgumentException("--output must name a file, such as before.json.");
        }
        var paths = Enumerable.Range(1, request.Count)
            .Select(position => Path.Join(folder, SnapshotFiles.SeriesName(fileName, position) + Path.GetExtension(output))).ToArray();
        if (paths.FirstOrDefault(Path.Exists) is { } taken)
        {
            throw new ArgumentException($"{taken} already exists, and winapp never overwrites a snapshot. Choose another --output.");
        }
        return new(folder, (data, position) =>
        {
            var path = paths[position - 1];
            AtomicFile.MoveNew(data.Path!, path);
            var name = request.Name is null ? Path.GetFileNameWithoutExtension(path) : SnapshotFiles.SeriesName(request.Name, position);
            return Task.FromResult<(SavedSnapshot, string?)>((new(SnapshotFiles.Id(position), name, path, data.XamlNodes ?? 0,
                data.CompositionNodes ?? 0, data.StartQpc ?? 0, data.EndQpc ?? 0, null), null));
        });
    }

    private Destination ToRecording(PerfCaptureDocument capture, SnapshotRequest request)
    {
        var folder = SnapshotFiles.Folder(capture);
        var taken = capture.Snapshots?.Count ?? 0;
        if (taken + request.Count > PerfCaptureDocument.MaxSnapshots)
        {
            throw new ArgumentException(
                $"A recording can have at most {PerfCaptureDocument.MaxSnapshots} snapshots, and this one has {taken}. Choose a smaller --count.");
        }
        if (request.Name is not null)
        {
            var all = SnapshotFiles.Read(capture);
            if (Enumerable.Range(1, request.Count).Select(position => SnapshotFiles.SeriesName(request.Name, position))
                .FirstOrDefault(name => SnapshotFiles.IsUsed(all, name)) is { } used)
            {
                throw new ArgumentException($"This recording already has a snapshot '{used}'. Choose another --name.");
            }
        }
        return new(folder, SaveAsync);

        async Task<(SavedSnapshot, string?)> SaveAsync(SnapshotEventData data, int position)
        {
            var name = request.Name is null ? SnapshotFiles.NextDefaultName(capture) : SnapshotFiles.SeriesName(request.Name, position);
            var note = new PerfSnapshotNote(name, name + SnapshotFiles.Extension, data.StartQpc ?? 0, data.EndQpc ?? 0);
            var path = Path.Join(folder, note.File);
            AtomicFile.MoveNew(data.Path!, path);
            string? problem = null;
            try
            {
                // Ctrl+C doesn't reach this: the file has its place, so it needs its note too.
                capture = await captures.NoteSnapshotAsync(capture.Id, note);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or OperationCanceledException)
            {
                problem = $"{path} was saved, but not when it was taken: {ex.Message.TrimEnd('.')}. --view snapshots lists it without a time.";
            }
            var saved = SnapshotFiles.Read(capture).Find(file => Path.GetFileName(file.Path).Equals(note.File, StringComparison.OrdinalIgnoreCase));
            return (new(saved?.Id ?? SnapshotFiles.Id(position), name, path, data.XamlNodes ?? 0, data.CompositionNodes ?? 0, note.StartQpc,
                note.EndQpc, SnapshotFiles.Time(capture, saved?.Note).TimeMs), problem);
        }
    }

    private static ProfilerException Failure(ProfilerInstallation profiler, ProcessRunResult ended)
    {
        if (ended.ExitCode is not (0 or 3 or 4))
        {
            return ProfilerTool.Failure(profiler, ended);
        }
        var reason = ended.StandardOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Parse).LastOrDefault(line => line?.Type == "summary")?.Data?.Error;
        return new(ProfilerException.Failed,
            $"WinUI Profiler could not save the element tree. {reason}".TrimEnd() + " Check that the app's window is open and responds, then retry.");
    }

    private static SnapshotEvent? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, SnapshotAnswersContext.Default.SnapshotEvent);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Discard(string staging, string? newFolder)
    {
        try
        {
            Directory.Delete(staging, recursive: true);
            if (newFolder is not null && !Directory.EnumerateFileSystemEntries(newFolder).Any())
            {
                Directory.Delete(newFolder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover folder with such a name is harmless: no view reads it.
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SnapshotResult))]
internal sealed partial class SnapshotResultContext : JsonSerializerContext;
