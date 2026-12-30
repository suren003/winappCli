// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Services.Performance;

/// <summary>What WinUI Profiler's <c>info</c> says about a session, limited to what an import needs.</summary>
/// <param name="Source"><c>Live</c> or <c>Trace</c>.</param>
/// <param name="EtlPath">Where the trace was that the session was made from.</param>
/// <param name="StartedUtc">When the recording began, or, for a session made from a trace, when it was read.</param>
/// <param name="EndedUtc">Null when the profiler never closed the session.</param>
/// <param name="StartQpc">The time of the first event.</param>
internal sealed record ImportedSession(int ProcessId, string? ProcessName, string Source, string? EtlPath, DateTime StartedUtc,
    DateTime? EndedUtc, long StoredEvents, long? LostByEtw, long? DroppedByProfiler, double? ProcessStartMilliseconds,
    DateTime? ProcessCreatedUtc, long? StartQpc, long? QpcFrequency);

internal sealed record ImportedSessionEvents(double? DurationMilliseconds, List<ImportedEventCount> Counts);

internal sealed record ImportedEventCount(Guid ProviderId, string Name, bool Launcher);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ImportedSession))]
[JsonSerializable(typeof(ImportedSessionEvents))]
internal sealed partial class ImportedSessionContext : JsonSerializerContext;

internal sealed partial class PerfImporter
{
    private static readonly string SessionFileName = Path.Join(ProfilerSessions.FolderName, ProfilerSessions.SessionFileName);
    // The functions of the CPU samples, and for both files what a program that crashed wrote last.
    private static readonly string[] SideFiles = [".cpu", "-wal", ".cpu-wal"];

    private async Task<PerfImportList> ListSessionAsync(string path, bool json, CancellationToken token)
    {
        var installation = await profiler.LocateAsync(ProfilerParts.Reader, json, token);
        using var file = Open(path);
        var (session, events) = await AskAsync(installation, path, json, token);
        return new()
        {
            File = path,
            DurationMs = events.DurationMilliseconds ?? 0,
            EventsLost = session.LostByEtw,
            Processes = [Describe(session, events)],
            Warnings = [.. Warnings(session)],
        };
    }

    private async Task<PerfImportResult> ImportSessionAsync(string path, string? app, string output, bool json, CancellationToken token)
    {
        // May ask the user, so it comes before anything is written.
        var installation = await profiler.LocateAsync(ProfilerParts.Reader, json, token);
        using var folder = new PerfImportFolder(output);
        using var file = Open(path);
        await CopyAsync(folder, [(path, SessionFileName),
            .. SideFiles.Where(suffix => new FileInfo(path + suffix) is { Exists: true, Length: > 0 })
                .Select(suffix => (path + suffix, SessionFileName + suffix))], token);

        var copy = folder.Files[0];
        ImportedSession session;
        ImportedSessionEvents events;
        try
        {
            (session, events) = await AskAsync(installation, copy, json, token);
        }
        catch (ProfilerException ex) when (ex.Code == ProfilerException.Failed)
        {
            // The copy doesn't stay after an error.
            throw new ProfilerException(ex.Code, ex.Message.Replace(copy, path, StringComparison.OrdinalIgnoreCase));
        }
        var process = Describe(session, events);
        if (app is not null && !Matches(app, process.Pid, process.Name))
        {
            throw new ArgumentException($"The session has only {process.Name ?? "an app without a name"} (PID {process.Pid}), not '{app}'.");
        }
        if (session.StartQpc is not { } start || session.QpcFrequency is not > 0)
        {
            throw new InvalidDataException("The session doesn't say when it began, so winapp can't use it." +
                (session.EtlPath is null ? "" : $" Import the trace it was made from: {session.EtlPath}"));
        }
        List<string> warnings = [.. Warnings(session), .. RecordingNote(Path.GetFullPath(Path.Join(path, "..", "..")))];
        var functions = await HasFunctionsAsync(installation, copy, path, warnings, json, token);
        PerfCaptureDocument capture;
        bool dllLoads;
        double? cpuFrom = null;
        using var trace = await FindTraceAsync(session, warnings, token);
        if (trace is not null)
        {
            await CopyAsync(folder, [(trace.Path, TraceFileName)], token);
            capture = CreateCapture(folder, trace.Trace, trace.Process);
            process = Describe(trace.Trace, trace.Process, capture.Runtime);
            warnings.AddRange(Warnings(trace.Trace));
            dllLoads = trace.Trace.HasDllLoads;
            cpuFrom = CpuFromMs(trace.Trace);
        }
        else
        {
            capture = CreateCapture(folder, session, events, start, session.QpcFrequency.Value);
            var dlls = await profiler.RunAsync(installation, ["dlls", copy, "--count", "1", "--json"], json, token);
            dllLoads = ProfilerSession.Parse(dlls, ProfilerAnswersContext.Default.DllsAnswer).Recorded;
        }
        capture.Stacks = functions ? PerfStackModes.All : null;
        return Save(folder, capture, new(Path.GetFileName(path), process.Name, "WinUI Profiler", true,
            trace is not null ? trace.Process.StartQpc is not null : session.ProcessCreatedUtc is not null, dllLoads, cpuFrom), process, warnings);
    }

    private async Task<(ImportedSession, ImportedSessionEvents)> AskAsync(ProfilerInstallation installation, string path, bool json,
        CancellationToken token)
    {
        var session = await profiler.RunAsync(installation, ["info", path, "--json"], json, token);
        var events = await profiler.RunAsync(installation, ["summary", path, "--json"], json, token);
        return (ProfilerSession.Parse(session, ImportedSessionContext.Default.ImportedSession),
            ProfilerSession.Parse(events, ImportedSessionContext.Default.ImportedSessionEvents));
    }

    /// <summary>Whether the session has CPU functions. They are in a second file, which is easily left behind when a session is shared.</summary>
    private async Task<bool> HasFunctionsAsync(ProfilerInstallation installation, string copy, string path, List<string> warnings, bool json,
        CancellationToken token)
    {
        try
        {
            var answer = await profiler.RunAsync(installation, ["cpu", copy, "--top", "1", "--json"], json, token);
            return ProfilerSession.ParseOptional(answer, ProfilerAnswersContext.Default.CpuAnswer)?.Sampling.Samples > 0;
        }
        catch (ProfilerException ex) when (ex.Code == ProfilerException.Failed && !File.Exists(copy + ".cpu"))
        {
            warnings.Add($"The session's CPU functions are in a second file, which isn't there: {path}.cpu");
            return false;
        }
    }

    private static PerfCaptureDocument CreateCapture(PerfImportFolder folder, ImportedSession session, ImportedSessionEvents events,
        long start, long frequency) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Directory = folder.Path,
            SessionName = "unknown",
            State = "completed",
            StopReason = "imported",
            StartupCoverage = StartupCoverage(StartRecorded(session, events)),
            ReadyUtc = session.Source == "Live" ? session.StartedUtc : null,
            Target = new(session.ProcessId, session.ProcessCreatedUtc ?? session.StartedUtc),
            WindowsVersion = "unknown",
            Frequency = frequency,
            ReadyQpc = start,
            StopQpc = start + (long)((events.DurationMilliseconds ?? 0) * frequency / 1000),
            EventsLost = (uint)Math.Clamp((session.LostByEtw ?? 0) + (session.DroppedByProfiler ?? 0), 0, uint.MaxValue),
            Providers = SourcesOf(events.Counts.Select(count => count.ProviderId).ToHashSet()),
        };

    /// <summary>
    /// The trace that a session was made from, if it is still at its place. A trace that another recording has replaced since
    /// isn't taken.
    /// </summary>
    private async Task<OriginalTrace?> FindTraceAsync(ImportedSession session, List<string> warnings, CancellationToken token)
    {
        // A session from someone else can hold any path. One on a server would make Windows sign in there.
        if (session.EtlPath is not [_, ':', '\\', ..] path || !File.Exists(path))
        {
            warnings.Add(session.EtlPath is null
                ? "WinUI Profiler recorded the app directly, so there is no trace."
                : $"The trace that the session was made from isn't there anymore: {session.EtlPath}");
            return null;
        }
        FileStream? file = null;
        try
        {
            file = Open(path);
            var trace = await ReadAsync(path, token);
            var process = trace.Processes.Where(process => process.Pid == session.ProcessId && process.Events > 0).ToList();
            if (process.Count == 1 && trace.Frequency == session.QpcFrequency && session.StartQpc >= trace.StartQpc &&
                session.StartQpc <= trace.EndQpc && File.GetLastWriteTimeUtc(path) <= session.StartedUtc)
            {
                var original = new OriginalTrace(path, file, trace, process[0]);
                file = null;
                return original;
            }
            warnings.Add($"The trace that the session was made from has been replaced by another one: {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            warnings.Add($"The trace that the session was made from can't be used: {ex.Message}");
        }
        finally
        {
            file?.Dispose();
        }
        return null;
    }

    private static PerfImportProcess Describe(ImportedSession session, ImportedSessionEvents events)
    {
        // A session from someone else can have any text as the name.
        var name = session.ProcessName is { } text ? TerminalText.Sanitize(text) : null;
        return new(session.ProcessId, name is null || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe",
            session.StoredEvents, StartRecorded(session, events), null, null);
    }

    /// <summary>A session can know when the app started without having recorded it, so WinUI's first step has to be there too.</summary>
    private static bool StartRecorded(ImportedSession session, ImportedSessionEvents events) =>
        session.ProcessStartMilliseconds is not null && events.Counts.Any(count =>
            count.ProviderId == PerfProviders.Xaml && count.Name == "InitializeCore/Start" && !count.Launcher);

    private static IEnumerable<string> Warnings(ImportedSession session)
    {
        if (session.EndedUtc is null)
        {
            yield return "WinUI Profiler never finished this session, so the last events can be missing.";
        }
        if ((session.LostByEtw ?? 0) + (session.DroppedByProfiler ?? 0) is > 0 and var lost)
        {
            yield return Text($"The session is missing {lost:N0} events, so a part of what the app did can be missing.");
        }
    }

    private sealed record OriginalTrace(string Path, FileStream File, PerfTrace Trace, PerfTraceProcess Process) : IDisposable
    {
        public void Dispose() => File.Dispose();
    }
}
