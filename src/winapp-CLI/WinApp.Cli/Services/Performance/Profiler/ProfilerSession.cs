// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What the session in a capture's <c>profiler</c> folder was made from.</summary>
internal sealed class ProfilerManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string CaptureId { get; init; }
    /// <summary><see cref="ProfilerInstallation.Identity"/> of the profiler that read the trace.</summary>
    public required string Profiler { get; init; }
    public required string Trace { get; init; }
    public required long TraceBytes { get; init; }
    public required DateTime TraceWrittenUtc { get; init; }
    public required string LaunchStepsHash { get; init; }
    public ProfilerSessionInfo? Session { get; init; }

    public bool SameSource(ProfilerManifest other) => SchemaVersion == other.SchemaVersion && CaptureId == other.CaptureId &&
        Profiler == other.Profiler && string.Equals(Trace, other.Trace, StringComparison.OrdinalIgnoreCase) &&
        TraceBytes == other.TraceBytes && TraceWrittenUtc == other.TraceWrittenUtc && LaunchStepsHash == other.LaunchStepsHash;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProfilerManifest))]
[JsonSerializable(typeof(FrameIds))]
internal sealed partial class ProfilerFilesContext : JsonSerializerContext;

/// <summary>
/// Reads a capture's trace into a session file with WinUI Profiler and keeps it, with the answers asked of it, in the
/// capture's <c>profiler</c> folder. The existing views and their <c>analysis</c> folder don't depend on it.
/// </summary>
internal sealed class ProfilerSessions(ProfilerTool tool, PerfCaptureService captures)
{
    internal const string FolderName = "profiler";
    internal const string SessionFileName = "session.sqlite";

    // The profiler drops the oldest events beyond its limit. A trace of 1 GiB, the largest winapp records, stays far below it.
    private const int SessionLimitMegabytes = 4000;

    /// <summary>How long to wait for another winapp that reads the same recording.</summary>
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(5);


    /// <param name="withFrameIds">Whether the caller needs winapp's own frame IDs, which its own analysis assigns.</param>
    public async Task<ProfilerSession> OpenAsync(PerfCaptureDocument capture, bool withFrameIds, bool json, CancellationToken token)
    {
        if (!capture.Finalized && capture.State != "recording")
        {
            throw new InvalidOperationException($"The recording is {capture.State}. Retry when it is recording or has ended.");
        }
        var profiler = await tool.LocateAsync(ProfilerParts.Reader, json, token);
        if (!capture.Finalized)
        {
            var flushed = await captures.ControlAsync(capture.Id, "flush", null, token);
            flushed.Directory = capture.Directory;
            capture = flushed;
        }
        EnsureReachedApp(capture);
        // Both read the whole trace, so they run at the same time.
        var analysis = withFrameIds && PerfAnalysisStore.CanOpen(capture) &&
            !File.Exists(Path.Join(capture.Directory, FolderName, FrameIds.FileName))
                ? Task.Run(() => PerfAnalysisStore.Open(capture.Directory, token, LockTimeout), token)
                : null;
        try
        {
            return capture.Finalized
                ? await OpenFinishedAsync(capture, profiler, analysis, json, token)
                : await OpenRunningAsync(capture, profiler, json, token);
        }
        catch
        {
            if (analysis is not null)
            {
                await ((Task)analysis).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            throw;
        }
    }

    /// <summary>A recording that ended before it saw the app has no events and no clock to place them on.</summary>
    internal static void EnsureReachedApp(PerfCaptureDocument capture)
    {
        if (capture.Target is null || capture.ReadyQpc is null)
        {
            throw new InvalidDataException("The recording never reached the app, so there is nothing to analyze. " + capture.Error);
        }
    }

    private async Task<ProfilerSession> OpenFinishedAsync(PerfCaptureDocument capture, ProfilerInstallation profiler,
        Task<PerfAnalysis>? analysis, bool json, CancellationToken token)
    {
        var folder = Path.Join(capture.Directory, FolderName);
        using var exclusive = PerfAnalysisStore.AcquireLock(capture.Directory, ".profiler.lock", LockTimeout, token);
        if (capture.Imported is { Session: true })
        {
            return await OpenImportedAsync(capture, profiler, folder, analysis, json, token);
        }
        var existing = ReadManifest(folder);
        if (OnlyTrace(capture, capture.TraceFiles) is not { } trace)
        {
            // Someone shared the recording without its trace.
            return existing?.Session is { } kept
                ? new(tool, profiler, capture, folder, kept, analysis, json)
                : throw new InvalidDataException("The capture has no trace.etl, and no finished session in its profiler folder to use instead.");
        }
        var launchSteps = LaunchSteps(capture.Directory);
        var file = new FileInfo(trace);
        var source = new ProfilerManifest
        {
            CaptureId = capture.Id,
            Profiler = profiler.Identity,
            Trace = file.FullName,
            TraceBytes = file.Length,
            TraceWrittenUtc = file.LastWriteTimeUtc,
            LaunchStepsHash = Convert.ToHexString(SHA256.HashData(launchSteps)),
        };
        if (existing?.Session is { } current && existing.SameSource(source))
        {
            return new(tool, profiler, capture, folder, current, analysis, json);
        }
        if (Directory.Exists(folder))
        {
            EnsureOwnFilesOnly(folder);
        }
        var staging = $"{folder}.{Guid.NewGuid():N}.tmp";
        Directory.CreateDirectory(staging);
        try
        {
            var session = await ReadTraceAsync(capture, profiler, trace, staging, launchSteps, json, token);
            var manifest = new ProfilerManifest
            {
                CaptureId = source.CaptureId,
                Profiler = source.Profiler,
                Trace = source.Trace,
                TraceBytes = source.TraceBytes,
                TraceWrittenUtc = source.TraceWrittenUtc,
                LaunchStepsHash = source.LaunchStepsHash,
                Session = session,
            };
            await File.WriteAllTextAsync(Path.Join(staging, "manifest.json"),
                JsonSerializer.Serialize(manifest, ProfilerFilesContext.Default.ProfilerManifest), token);
            var old = $"{folder}.{Guid.NewGuid():N}.old";
            if (AtomicFile.ReplaceDirectory(staging, folder, old, token))
            {
                DeleteOwnFolder(old);
            }
            return new(tool, profiler, capture, folder, session, analysis, json);
        }
        finally
        {
            DeleteOwnFolder(staging);
        }
    }

    /// <summary>
    /// Opens a session file that the user imported. The capture has the only copy of it, so no profiler version replaces or
    /// deletes it. Only the answers that an earlier version gave are asked again.
    /// </summary>
    private async Task<ProfilerSession> OpenImportedAsync(PerfCaptureDocument capture, ProfilerInstallation profiler, string folder,
        Task<PerfAnalysis>? analysis, bool json, CancellationToken token)
    {
        var file = new FileInfo(Path.Join(folder, SessionFileName));
        if (!file.Exists)
        {
            throw new InvalidDataException($"The imported session file is missing: {file.FullName}. Import it again into a new folder.");
        }
        var launchSteps = LaunchSteps(capture.Directory);
        ProfilerManifest Manifest(ProfilerSessionInfo? session) => new()
        {
            CaptureId = capture.Id,
            Profiler = profiler.Identity,
            Trace = SessionFileName,
            TraceBytes = file.Length,
            TraceWrittenUtc = file.LastWriteTimeUtc,
            LaunchStepsHash = Convert.ToHexString(SHA256.HashData(launchSteps)),
            Session = session,
        };
        if (ReadManifest(folder) is { Session: { } current } existing && existing.SameSource(Manifest(null)))
        {
            return new(tool, profiler, capture, folder, current, analysis, json);
        }
        EnsureOwnFilesOnly(folder);
        PerfAnalysisStore.CheckRegularFile(file.FullName, long.MaxValue);
        var session = ProfilerSession.Parse(await tool.RunAsync(profiler, ["info", file.FullName, "--json"], json, token),
            ProfilerAnswersContext.Default.ProfilerSessionInfo);
        foreach (var answer in Directory.GetFiles(folder, "*.json"))
        {
            File.Delete(answer);
        }
        await File.WriteAllBytesAsync(Path.Join(folder, PerfLaunchSteps.FileName), launchSteps, token);
        AtomicFile.WriteAllText(Path.Join(folder, "manifest.json"),
            JsonSerializer.Serialize(Manifest(session), ProfilerFilesContext.Default.ProfilerManifest));
        return new(tool, profiler, capture, folder, session, analysis, json);
    }

    /// <summary>Reads a copy of what is recorded so far. Nothing of it is kept, because the next question has more to read.</summary>
    private async Task<ProfilerSession> OpenRunningAsync(PerfCaptureDocument capture, ProfilerInstallation profiler, bool json,
        CancellationToken token)
    {
        var files = Directory.GetFiles(capture.Directory, "trace.etl*").Select(path => Path.GetFileName(path)!);
        var trace = OnlyTrace(capture, files) ?? throw new InvalidDataException("The recording has not written any events yet. Retry in a moment.");
        var folder = Directory.CreateTempSubdirectory("winapp-perf-").FullName;
        try
        {
            var copy = Path.Join(folder, "trace.etl");
            File.Copy(trace, copy);
            var session = await ReadTraceAsync(capture, profiler, copy, folder, LaunchSteps(capture.Directory), json, token);
            return new(tool, profiler, capture, folder, session, null, json);
        }
        catch
        {
            ProfilerSession.DeleteTemporary(folder);
            throw;
        }
    }

    private async Task<ProfilerSessionInfo> ReadTraceAsync(PerfCaptureDocument capture, ProfilerInstallation profiler, string trace,
        string folder, byte[] launchSteps, bool json, CancellationToken token)
    {
        var markers = Path.Join(folder, PerfLaunchSteps.FileName);
        await File.WriteAllBytesAsync(markers, launchSteps, token);
        List<string> arguments =
        [
            "record", trace,
            "--pid", capture.Target!.Pid.ToString(CultureInfo.InvariantCulture),
            "--markers", markers,
            "--limit-mb", SessionLimitMegabytes.ToString(CultureInfo.InvariantCulture),
            "--out", Path.Join(folder, SessionFileName),
            "--json",
        ];
        if (capture.Imported is not { TargetStartKnown: false })
        {
            arguments.AddRange(["--creation-time", capture.Target.CreationUtc.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture)]);
        }
        if ((capture.WinUIFolder is null ? capture.Launcher?.Pid : capture.WinUILauncherPid) is { } launcher)
        {
            arguments.AddRange(["--launcher", launcher.ToString(CultureInfo.InvariantCulture)]);
        }
        if (!json)
        {
            await Console.Error.WriteLineAsync(capture.Finalized
                ? $"Reading {capture.Directory} for the first time..."
                : "Reading what is recorded so far...");
        }
        return ProfilerSession.Parse(await tool.RunAsync(profiler, arguments, json, token), ProfilerAnswersContext.Default.RecordAnswer).Session;
    }

    /// <summary>The launch steps the recording asked for. A recording made before winapp kept them has the built-in ones.</summary>
    private static byte[] LaunchSteps(string directory)
    {
        var own = Path.Join(directory, PerfLaunchSteps.FileName);
        if (!File.Exists(own))
        {
            return Encoding.UTF8.GetBytes(PerfLaunchSteps.DefaultText);
        }
        PerfAnalysisStore.CheckRegularFile(own, 1024 * 1024);
        return File.ReadAllBytes(own);
    }

    private static string? OnlyTrace(PerfCaptureDocument capture, IEnumerable<string> names)
    {
        var files = names.Select(name => Path.Join(capture.Directory, name)).Where(File.Exists).ToArray();
        if (files.Length > 1)
        {
            throw new InvalidDataException("This recording has several trace files. WinUI Profiler can read only one, so it can't show this recording.");
        }
        if (files.Length == 0)
        {
            return null;
        }
        PerfAnalysisStore.CheckRegularFile(files[0], long.MaxValue);
        return files[0];
    }

    private static ProfilerManifest? ReadManifest(string folder)
    {
        var path = Path.Join(folder, "manifest.json");
        if (!File.Exists(path) || !File.Exists(Path.Join(folder, SessionFileName)))
        {
            return null;
        }
        EnsureOwnFilesOnly(folder);
        PerfAnalysisStore.CheckRegularFile(path, 262144);
        try
        {
            var manifest = JsonSerializer.Deserialize(File.ReadAllText(path), ProfilerFilesContext.Default.ProfilerManifest);
            return manifest is { SchemaVersion: 1 } ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }


    private static void DeleteOwnFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }
        EnsureOwnFilesOnly(folder);
        try
        {
            Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The answer doesn't depend on it, and its name says that it is a leftover.
        }
    }

    /// <summary>winapp never replaces or deletes a folder with files it didn't write.</summary>
    private static void EnsureOwnFilesOnly(string folder)
    {
        if (PathSafety.IsReparsePoint(folder))
        {
            throw new IOException("The profiler folder of a capture cannot be a junction, symbolic link, or network path.");
        }
        if (Directory.EnumerateDirectories(folder).Any() || Directory.EnumerateFiles(folder).Any(path => !IsOwnFile(Path.GetFileName(path))))
        {
            throw new IOException("The profiler folder of the capture contains files that winapp didn't write. Move them away and retry.");
        }
    }

    private static bool IsOwnFile(string name) => name.StartsWith(SessionFileName, StringComparison.Ordinal) ||
        name.EndsWith(".json", StringComparison.Ordinal) ||
        name.EndsWith(".tmp", StringComparison.Ordinal) && name.Contains(".json.", StringComparison.Ordinal);
}

/// <summary>
/// A recording as WinUI Profiler read it. Times in its answers count from the session's start; <see cref="ToCapture"/>
/// gives the times of winapp's other views, where 0 is the moment the recording was ready.
/// </summary>
internal sealed class ProfilerSession : IAsyncDisposable
{
    private readonly ProfilerTool _tool;
    private readonly ProfilerInstallation _profiler;
    private readonly string _folder;
    private readonly bool _json;
    private readonly double _offsetMs;
    private readonly Task<PerfAnalysis>? _analysis;
    private AppCode? _appCode;

    internal ProfilerSession(ProfilerTool tool, ProfilerInstallation profiler, PerfCaptureDocument capture, string folder,
        ProfilerSessionInfo info, Task<PerfAnalysis>? analysis, bool json)
    {
        if (info.QpcFrequency is not { } frequency)
        {
            throw new ProfilerException(ProfilerException.Unavailable,
                "The WinUI Profiler that read this recording is too old for this winapp version, because it doesn't say when the recording starts.");
        }
        if (info.StartQpc is not { } start)
        {
            throw new InvalidDataException("The recording has no events of the app, so there is nothing to show. Use the app while it is recorded, and retry.");
        }
        if (frequency != capture.Frequency)
        {
            throw new InvalidDataException("ETL clock frequency does not match capture calibration.");
        }
        (_tool, _profiler, _folder, _json, _analysis) = (tool, profiler, folder, json, analysis);
        var ready = capture.ReadyQpc!.Value;
        _offsetMs = (start - ready) * 1000.0 / frequency;
        Capture = capture;
        Info = info;
        Coverage = CreateCoverage();
        var end = capture.StopQpc ?? (StillRecording ? Stopwatch.GetTimestamp() : ready + capture.DurationSec * frequency);
        // The events that an imported recording still has from before 0 aren't complete.
        Whole = new(capture.Imported is null ? Math.Min(0, _offsetMs) : 0, (end - ready) * 1000.0 / frequency);
    }

    public PerfCaptureDocument Capture { get; }

    public ProfilerSessionInfo Info { get; }

    public PerfCoverage Coverage { get; }

    public bool StillRecording => !Capture.Finalized;

    /// <summary>Whether the events themselves are there, and not only the session that was read from them.</summary>
    public bool HasTrace => StillRecording || Capture.TraceFiles.Any(name => File.Exists(Path.Join(Capture.Directory, name)));

    public string SessionPath => Path.Join(_folder, ProfilerSessions.SessionFileName);

    public string LaunchStepsPath => Path.Join(_folder, PerfLaunchSteps.FileName);

    public double ToCapture(double sessionMs) => sessionMs + _offsetMs;

    public double? ToCapture(double? sessionMs) => sessionMs + _offsetMs;

    public double ToSession(double captureMs) => captureMs - _offsetMs;

    /// <summary>The whole recording, on the clock of winapp's other views.</summary>
    public PerfRange Whole { get; }

    /// <summary>
    /// Whether an imported recording still has some of the events from before its time 0. The recorder replaced the others.
    /// </summary>
    public bool HasOlderEvents => Capture.Imported is not null && _offsetMs < -1;

    /// <summary>Whether the profiler needs no range to answer for exactly this part.</summary>
    public bool IsWhole(PerfRange range) => range == Whole && !HasOlderEvents;

    /// <summary>winapp's own analysis of the same recording, or null when it can't read the trace.</summary>
    public async Task<PerfAnalysis?> AnalysisAsync(CancellationToken token) => _analysis is not null
        ? await _analysis
        : PerfAnalysisStore.CanOpen(Capture)
            ? await Task.Run(() => PerfAnalysisStore.Open(Capture.Directory, token, ProfilerSessions.LockTimeout), token)
            : null;

    /// <summary>What tells the app's own functions from others. Only recordings with CPU samples or DLL loads have it.</summary>
    public async Task<AppCode> AppCodeAsync(CancellationToken token) => _appCode ??= await AppCode.ReadAsync(this, token);

    /// <summary>Tells the user what takes time. With <c>--json</c> nobody reads it.</summary>
    public void Report(string text)
    {
        if (!_json)
        {
            Console.Error.WriteLine(text);
        }
    }

    /// <summary>Runs a profiler command on the session.</summary>
    /// <param name="keepAs">The file name, without extension, under which the capture keeps the answer; null to ask every time.</param>
    /// <param name="progress">Gets each line the profiler writes to standard error while it runs.</param>
    public async Task<T> AskAsync<T>(string command, IEnumerable<string> options, JsonTypeInfo<T> type, string? keepAs,
        CancellationToken token, Action<string>? progress = null) =>
        await AskOptionalAsync(command, options, type, keepAs, token, progress) ?? throw Unreadable("The answer is empty.");

    /// <summary>Like <see cref="AskAsync"/>, for a command that answers <c>null</c> when the session has no such data.</summary>
    public async Task<T?> AskOptionalAsync<T>(string command, IEnumerable<string> options, JsonTypeInfo<T> type, string? keepAs,
        CancellationToken token, Action<string>? progress = null)
    {
        if (keepAs is not null && ReadKept(keepAs + ".json", type) is { } kept)
        {
            return kept;
        }
        var text = await _tool.RunAsync(_profiler, [command, SessionPath, .. options, "--json"], _json, token, progress);
        var answer = ParseOptional(text, type);
        if (keepAs is not null)
        {
            Keep(keepAs + ".json", text);
        }
        return answer;
    }

    /// <summary>Asks for the functions of the CPU samples. Null when the recording has none.</summary>
    public async Task<CpuAnswer?> CpuAsync(IEnumerable<string> options, string? keepAs, CancellationToken token) =>
        // To the profiler it's an error when an imported session came without the file they are in.
        Capture is { Imported.Session: true, Stacks: null } ? null
            : await AskOptionalAsync("cpu", options, ProfilerAnswersContext.Default.CpuAnswer, keepAs, token);

    internal T? ReadKept<T>(string fileName, JsonTypeInfo<T> type)
    {
        var path = Path.Join(_folder, fileName);
        if (!File.Exists(path))
        {
            return default;
        }
        PerfAnalysisStore.CheckRegularFile(path, int.MaxValue);
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize(file, type);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal void Keep(string fileName, string text)
    {
        if (StillRecording)
        {
            return;
        }
        try
        {
            AtomicFile.WriteAllText(Path.Join(_folder, fileName), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Asking again takes longer but gives the same answer.
        }
    }

    internal static T Parse<T>(string text, JsonTypeInfo<T> type) => ParseOptional(text, type) ?? throw Unreadable("The answer is empty.");

    /// <summary>Like <see cref="Parse"/>, for a command that answers <c>null</c> when the session has no such data.</summary>
    internal static T? ParseOptional<T>(string text, JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(text, type);
        }
        catch (JsonException ex)
        {
            throw Unreadable(ex.Message, ex);
        }
    }

    private static ProfilerException Unreadable(string reason, Exception? inner = null) =>
        new(ProfilerException.Failed, "WinUI Profiler gave an answer this winapp version can't read. " +
            (reason.Length > 300 ? reason[..300] + "..." : reason), inner);

    public async ValueTask DisposeAsync()
    {
        if (_analysis is not null)
        {
            await ((Task)_analysis).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        if (StillRecording)
        {
            DeleteTemporary(_folder);
        }
    }

    internal static void DeleteTemporary(string folder)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover in the user's temporary folder.
        }
    }

    private PerfCoverage CreateCoverage()
    {
        var lost = (Info.LostByEtw ?? 0) + (Info.DroppedByProfiler ?? 0);
        List<string> reasons = [];
        if (!StillRecording)
        {
            reasons.AddRange(PerfAnalysisStore.IncompleteReasons(Capture, lost));
        }
        else if (lost > 0)
        {
            reasons.Add("Recording events were lost.");
        }
        if (Info.CompleteFromQpc is { } from)
        {
            var fromMs = (from - Capture.ReadyQpc!.Value) * 1000.0 / Capture.Frequency;
            reasons.Add(string.Create(CultureInfo.InvariantCulture,
                $"The recording has more events than WinUI Profiler keeps. Events before {fromMs:F0} ms are missing."));
        }
        return new(reasons.Count == 0, Capture.StartupCoverage, 0, Capture.EventsLost, Capture.BuffersLost, [], [.. reasons]);
    }
}
