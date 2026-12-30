// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance.Profiler;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace WinApp.Cli.Services.Performance;

/// <summary>
/// Makes captures from recordings that winapp didn't make: ETL files of any recorder, and sessions of WinUI Profiler.
/// </summary>
internal sealed partial class PerfImporter(ProfilerTool profiler, IAnsiConsole console, ILogger<PerfImporter> logger)
{
    private const string TraceFileName = "trace.etl";
    private const string RecordAgain = "Record it again with WinUI's events, for example: wpr -start XAMLActivity -filemode";
    private const string NoEvents = "No app in the trace has WinUI events. " + RecordAgain;

    /// <summary>Whether a file is a session of WinUI Profiler, which has a single app. Every other file has to be a trace.</summary>
    public static bool IsSession(string path)
    {
        path = Path.GetFullPath(path);
        if (Directory.Exists(path))
        {
            throw new ArgumentException(File.Exists(Path.Join(path, "capture.json"))
                ? $"This directory is a winapp recording already: {path}. Use it with winapp perf analyze."
                : $"This is a directory: {path}. Give the trace (.etl) or the session (.sqlite) in it.");
        }
        if (!File.Exists(path))
        {
            throw new ArgumentException($"The file doesn't exist: {path}");
        }
        Span<byte> start = stackalloc byte[16];
        using var file = Open(path);
        start = start[..file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        if (start.IsEmpty)
        {
            throw new InvalidDataException($"The file is empty: {path}");
        }
        if (start.StartsWith("PK"u8))
        {
            throw new InvalidDataException($"This is a ZIP file: {path}. Extract the trace (.etl) from it and import that.");
        }
        if (!start.SequenceEqual("SQLite format 3\0"u8))
        {
            return false;
        }
        if (path.EndsWith(".cpu", StringComparison.OrdinalIgnoreCase) && File.Exists(path[..^4]))
        {
            throw new ArgumentException($"This file has only the CPU functions of a session: {path}. Import the session: {path[..^4]}");
        }
        return true;
    }

    /// <summary>The apps in a file. Writes nothing.</summary>
    public async Task<PerfImportList> ListAsync(string path, bool json, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (IsSession(path))
        {
            return await ListSessionAsync(path, json, token);
        }
        using var file = Open(path);
        var trace = await ReadAsync(path, token);
        var warnings = Warnings(trace).ToList();
        if (!trace.Processes.Any(process => process.Events > 0))
        {
            warnings.Insert(0, NoEvents);
        }
        return new()
        {
            File = path,
            DurationMs = Milliseconds(trace.EndQpc - TimeZero(trace), trace.Frequency),
            EventsLost = trace.EventsLost,
            Processes = [.. trace.Processes.Where(process => process.Events > 0).OrderByDescending(process => process.Events)
                .Select(process => Describe(trace, process, PerfTraceRuntime.Find(trace, process)))],
            Warnings = warnings,
        };
    }

    /// <param name="app">The name or ID of the process. A session has only one, so it can be null for those.</param>
    /// <param name="output">A folder that is new or empty. After an error it is as it was before.</param>
    public async Task<PerfImportResult> ImportAsync(string path, string? app, string output, bool json, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (IsSession(path))
        {
            return await ImportSessionAsync(path, app, output, json, token);
        }
        using var folder = new PerfImportFolder(output);
        // Nobody can write to the file while winapp reads and copies it.
        using var file = Open(path);
        var trace = await ReadAsync(path, token);
        var process = Find(trace, app ?? throw new ArgumentException("Choose an app of the trace with --app."));
        List<string> warnings = [.. Warnings(trace), .. RecordingNote(Path.GetDirectoryName(path)!)];
        await CopyAsync(folder, [(path, TraceFileName)], token);
        var capture = CreateCapture(folder, trace, process);
        return Save(folder, capture, new(Path.GetFileName(path), process.Name, ToolOf(trace), false, process.StartQpc is not null, trace.HasDllLoads,
            CpuFromMs(trace)), Describe(trace, process, capture.Runtime), warnings);
    }

    private static PerfCaptureDocument CreateCapture(PerfImportFolder folder, PerfTrace trace, PerfTraceProcess process)
    {
        var start = TimeZero(trace);
        return new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Directory = folder.Path,
            SessionName = trace.SessionName ?? "unknown",
            State = "completed",
            StopReason = "imported",
            StartupCoverage = StartupCoverage(StartRecorded(trace, process)),
            ReadyUtc = trace.ToUtc(start),
            StoppedUtc = trace.ToUtc(trace.EndQpc),
            Target = new(process.Pid, trace.ToUtc(process.StartQpc ?? start)),
            TargetExited = process.EndQpc is not null,
            Stacks = trace.HasCpuStacks ? PerfStackModes.All : null,
            Waits = trace.HasContextSwitches ? true : null,
            Runtime = PerfTraceRuntime.Find(trace, process),
            WindowsVersion = trace.WindowsVersion,
            Frequency = trace.Frequency,
            ReadyQpc = start,
            StopQpc = trace.EndQpc,
            EventsLost = trace.EventsLost,
            BuffersLost = trace.BuffersLost,
            Providers = SourcesOf(trace.Sources),
            TraceFiles = [TraceFileName],
        };
    }

    /// <summary>Fills in what every imported capture has, and writes it as the last file.</summary>
    private static PerfImportResult Save(PerfImportFolder folder, PerfCaptureDocument capture, PerfImport imported,
        PerfImportProcess process, List<string> warnings)
    {
        capture.Imported = imported;
        capture.Mode = PerfProfileModes.Imported;
        capture.ProviderStates = [.. capture.Providers.Select(source => new PerfProviderState(source.Id, "enabled", null))];
        capture.DurationSec = (int)Math.Clamp(Math.Ceiling(Milliseconds(capture.StopQpc!.Value - capture.ReadyQpc!.Value, capture.Frequency) / 1000),
            1, int.MaxValue);
        capture.MaxSizeMiB = (int)Math.Max(1, folder.Files.Sum(file => new FileInfo(file).Length) + (1 << 20) - 1 >> 20);
        // Leaves the field out, which means that nobody watched the app's windows.
        capture.WindowEvidence = null!;
        if (process.Framework is PerfTraceRuntime.WinUI2 or PerfTraceRuntime.WindowsXaml)
        {
            warnings.Add($"The app uses {(process.Framework == PerfTraceRuntime.WinUI2 ? "WinUI 2" : "the XAML in Windows")}. " +
                "The views are made for WinUI 3, so a part of what they show can be missing or have other names.");
        }
        if (!PerfAnalysisStore.CanOpen(capture))
        {
            warnings.Add((capture.TraceFiles.Length > 0 ? "The trace is larger than 1 GB" : "The recording has no trace") +
                $", so only these views work: {string.Join(", ", ProfilerQuery.ViewsOf(capture))}.");
        }
        capture.Warnings = warnings;
        var files = folder.Files.Select(file => Path.GetRelativePath(folder.Path, file)).ToList();
        folder.Add("capture.json");
        capture.Save();
        folder.Complete();
        List<string> reasons = [.. PerfAnalysisStore.IncompleteReasons(capture, 0)];
        return new()
        {
            CaptureId = capture.Id,
            Directory = folder.Path,
            Process = process,
            StartedUtc = capture.ReadyUtc,
            DurationMs = Milliseconds(capture.StopQpc!.Value - capture.ReadyQpc!.Value, capture.Frequency),
            Coverage = new(reasons.Count == 0, capture.StartupCoverage, capture.EventsLost, capture.BuffersLost, reasons, [.. NotRecorded(capture)]),
            Files = files,
            Views = [.. ViewsOf(capture)],
            Warnings = warnings,
        };
    }

    private static PerfTraceProcess Find(PerfTrace trace, string app)
    {
        var matches = trace.Processes.Where(process => Matches(app, process.Pid, process.Name)).OrderByDescending(process => process.Events).ToList();
        var usable = matches.Where(process => process.Events > 0).ToList();
        if (usable.DistinctBy(process => process.Pid).Count() > 1)
        {
            throw new ArgumentException($"Several processes match '{app}': {List(usable)}. Choose one by its PID.");
        }
        if (usable.Count > 0)
        {
            // The views know an app only by its ID.
            var sameId = trace.Processes.Count(process => process.Pid == usable[0].Pid && process.Events > 0);
            return sameId == 1 ? usable[0] : throw new ArgumentException(
                $"Windows gave the process ID {usable[0].Pid} to {sameId} apps during this recording, so their events can't be told apart.");
        }
        if (matches.Count > 0)
        {
            throw new ArgumentException($"The trace has no WinUI events of {List(matches)}. {RecordAgain}");
        }
        var others = trace.Processes.Where(process => process.Events > 0).OrderByDescending(process => process.Events).ToList();
        throw new ArgumentException(others.Count == 0
            ? NoEvents
            : $"No app in the trace matches '{app}'. It has: {List(others)}." +
                (trace.HasProcessEvents ? "" : " The trace has no process names, so choose one by its PID."));
    }

    private static bool Matches(string app, int pid, string? name) =>
        int.TryParse(app, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == pid ||
        name is not null && (name.Equals(app, StringComparison.OrdinalIgnoreCase) || name.Equals(app + ".exe", StringComparison.OrdinalIgnoreCase));

    private static string List(List<PerfTraceProcess> processes) =>
        string.Join(", ", processes.Take(10).Select(process => process.Name is null ? $"PID {process.Pid}" : $"{process.Name} (PID {process.Pid})")) +
            (processes.Count > 10 ? $", and {processes.Count - 10} more" : "");

    private static PerfImportProcess Describe(PerfTrace trace, PerfTraceProcess process, PerfRuntime? runtime) =>
        new(process.Pid, process.Name, process.Events, StartRecorded(trace, process), PerfTraceRuntime.Framework(process, runtime),
            PerfTraceRuntime.ShortVersion(runtime));

    private static bool StartRecorded(PerfTrace trace, PerfTraceProcess process) => process.StartQpc >= TimeZero(trace);

    /// <summary>Time 0 of the capture: the start of the recording, or of the part that the recorder kept completely.</summary>
    private static long TimeZero(PerfTrace trace) => trace.CompleteFromQpc ?? trace.StartQpc;

    /// <summary>
    /// From when on the file has all CPU samples and context switches, if that is more than a second after time 0. A recorder
    /// that keeps only the newest events keeps these apart from the others, and they fill their part much faster.
    /// </summary>
    private static double? CpuFromMs(PerfTrace trace) =>
        (trace.CpuCompleteFromQpc ?? trace.FirstCpuQpc) is { } first && first - TimeZero(trace) > trace.Frequency
            ? Milliseconds(first - TimeZero(trace), trace.Frequency)
            : null;

    private static IEnumerable<string> Warnings(PerfTrace trace)
    {
        if (trace.CompleteFromQpc is { } from)
        {
            yield return "The recorder kept only the newest events, which begin " +
                Text($"{Milliseconds(from - trace.StartQpc, trace.Frequency) / 1000:F1} s after its start. wpr keeps all of them with -filemode.");
        }
        if (trace.CpuCompleteFromQpc is not null && CpuFromMs(trace) is { } cpuFrom)
        {
            yield return "The recorder kept only the newest CPU samples and thread waits. All of them are there from " +
                Text($"{cpuFrom / 1000:F1} s on. wpr keeps all of them with -filemode.");
        }
        if (!trace.Finished)
        {
            yield return "The recorder never finished this file, so the last events can be missing.";
        }
        if (trace.EventsLost > 0)
        {
            yield return Text($"The recorder lost {trace.EventsLost:N0} events, so a part of what the app did can be missing.");
        }
        if (trace.BuffersLost > 0)
        {
            yield return Text($"The recorder lost {trace.BuffersLost:N0} buffers full of events, so a part of what the app did can be missing.");
        }
        if (!trace.HasProcessEvents)
        {
            yield return "The trace has no names and start times of processes, so an app's launch can't be recognized. Record CPU too to have them.";
        }
    }

    private static IEnumerable<string> RecordingNote(string directory)
    {
        if (File.Exists(Path.Join(directory, "capture.json")))
        {
            yield return "The file is part of a winapp recording, which has more about the app than this file alone. " +
                $"winapp perf analyze works on its directory: {directory}";
        }
    }

    /// <summary>The recorder, if the trace says which one it was. Tools that merge their files leave no name.</summary>
    private static string? ToolOf(PerfTrace trace) => trace.SessionName switch
    {
        { } name when name.StartsWith("WinApp-Perf-", StringComparison.OrdinalIgnoreCase) => "winapp",
        { } name when name.StartsWith("WPR_", StringComparison.OrdinalIgnoreCase) => "Windows Performance Recorder",
        _ => null,
    };

    /// <summary>What <see cref="PerfCaptureDocument.StartupCoverage"/> says. The views check how it begins.</summary>
    private static string StartupCoverage(bool startRecorded) => startRecorded
        ? "recorded from launch (imported)"
        : "attached; startup not recorded (imported without it)";

    /// <summary>
    /// The sources with events in the file, as the only sign that they were turned on. Their event IDs stay open, so that
    /// winapp's analysis picks the ones it reads.
    /// </summary>
    private static PerfProvider[] SourcesOf(IReadOnlySet<Guid> sources) =>
        [.. PerfProviders.All.Where(source => sources.Contains(source.Id)).Select(source => new PerfProvider(source.Id, source.Name, "unknown", 0))];

    private static IEnumerable<string> NotRecorded(PerfCaptureDocument capture)
    {
        bool Has(Guid source) => capture.Providers.Any(provider => provider.Id == source);
        if (!Has(PerfProviders.Diagnostics))
        {
            yield return "source lines of elements";
        }
        if (!Has(PerfProviders.DirectComposition))
        {
            yield return "composition";
        }
        if (!Has(PerfProviders.Clr))
        {
            yield return "garbage collections";
        }
        if (capture.Stacks is null)
        {
            yield return "CPU functions";
        }
        if (capture.Waits is null)
        {
            yield return "thread waits";
        }
        if (capture.Imported?.DllLoads != true)
        {
            yield return "loaded DLLs";
        }
        yield return "window response times";
        yield return "process counters";
    }

    private static IEnumerable<string> ViewsOf(PerfCaptureDocument capture)
    {
        IEnumerable<string> own = PerfAnalysisStore.CanOpen(capture)
            ? ["summary", "parsing", "elements", "element", "frames", "hotspots", "events", "calls", "call"] : [];
        if (own.Any() && capture.Providers.Any(provider => provider.Id == PerfProviders.Clr))
        {
            own = own.Append("gc");
        }
        if (own.Any() && capture.Providers.Any(provider => provider.Id == PerfProviders.Reactor))
        {
            own = own.Append("components");
        }
        return own.Concat(ProfilerQuery.ViewsOf(capture));
    }

    /// <summary>Opens a file so that no other program can write to it meanwhile.</summary>
    private static FileStream Open(string path)
    {
        try
        {
            return new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            throw new IOException($"Another program is still writing to the file: {path}. End the recording and wait until it is saved.", ex);
        }
    }

    private Task<PerfTrace> ReadAsync(string path, CancellationToken token) =>
        ShowProgressAsync($"Reading {Path.GetFileName(path)}", progress => PerfTraceFile.Read(path, progress, token));

    private Task<bool> CopyAsync(PerfImportFolder folder, List<(string Source, string Name)> files, CancellationToken token) =>
        ShowProgressAsync($"Copying {Path.GetFileName(files[0].Source)}", progress =>
        {
            folder.Copy(files, progress, token);
            return true;
        });

    private async Task<T> ShowProgressAsync<T>(string text, Func<Action<int>?, T> work)
    {
        if (ProgressDisplay.ShouldUseLiveSpinner(console, logger))
        {
            return await console.Status()
                .AutoRefresh(true)
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("blue"))
                .StartAsync(Markup.Escape(text) + "...", context => Task.Run(() =>
                    work(percent => context.Status(Markup.Escape(text) + Text($"... {percent}%")))));
        }
        if (logger.IsEnabled(LogLevel.Information))
        {
            await Console.Error.WriteLineAsync(text + "...");
        }
        return await Task.Run(() => work(null));
    }

    private static double Milliseconds(long qpc, long frequency) => qpc * 1000.0 / frequency;

    private static string Text(FormattableString text) => FormattableString.Invariant(text);
}
