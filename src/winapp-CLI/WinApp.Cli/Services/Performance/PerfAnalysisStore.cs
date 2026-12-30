// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

internal sealed class PerfAnalysisManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string ToolVersion { get; set; } = VersionHelper.GetVersionString();
    public int DecoderVersion { get; set; } = 5;
    public int AnalyzerVersion { get; set; } = 4;
    public required string Fingerprint { get; set; }
    public long TargetRecords { get; set; }
    public int Events { get; set; }
    public int Calls { get; set; }
    public int Elements { get; set; }
    public int DecodeErrors { get; set; }
    public int GcIntervals { get; set; }
    public int IncompleteGcIntervals { get; set; }
    public int OmittedPayloadFields { get; set; }
    public uint ReaderEventsLost { get; set; }
    public double? FirstEventMs { get; set; }
    public double? LastEventMs { get; set; }
    public List<string> IncompleteReasons { get; set; } = [];
    public List<string> CaptureReasons { get; set; } = [];
    public Dictionary<string, int> Families { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> CacheHashes { get; set; } = new(StringComparer.Ordinal);
}

internal sealed record PerfAnalysis(PerfCaptureDocument Capture, PerfAnalysisManifest Manifest, string Directory);

internal static class PerfAnalysisStore
{
    private static readonly string[] CacheFiles = ["events.ndjson", "calls.ndjson", "elements.ndjson", "gc.ndjson"];
    private const long MaximumCacheBytes = 256L * 1024 * 1024;
    private const long MaximumTraceBytes = 1024L * 1024 * 1024;
    private const long MaximumTotalTraceBytes = MaximumTraceBytes + 2 * 1024 * 1024;

    /// <param name="wait">How long to wait for another winapp that analyzes the same capture.</param>
    public static PerfAnalysis Open(string directory, CancellationToken token, TimeSpan wait = default)
    {
        var capture = PerfCaptureDocument.Load(directory);
        if (capture.Imported is not null && !CanOpen(capture))
        {
            throw new InvalidDataException((capture.TraceFiles.Length == 0
                ? "This recording was imported from a WinUI Profiler session, without the trace that this view reads."
                : "This view reads the trace, which is missing or larger than 1 GB.") +
                $" These views work: {string.Join(", ", Profiler.ProfilerQuery.ViewsOf(capture))}.");
        }
        if (!capture.Finalized || capture.Target is null || capture.ReadyQpc is null || capture.TraceFiles.Length == 0)
        {
            throw new InvalidDataException("Stop the capture before analysis. It must contain a target, QPC calibration, and ETL files.");
        }
        if (capture.TraceFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != capture.TraceFiles.Length)
        {
            throw new InvalidDataException("The capture repeats an ETL file.");
        }
        using var exclusive = AcquireLock(capture.Directory, ".analysis.lock", wait, token);
        var fingerprint = Fingerprint(capture, token);
        var cache = Path.Join(capture.Directory, "analysis");
        var manifestPath = Path.Join(cache, "manifest.json");
        if (File.Exists(manifestPath))
        {
            CheckRegularFile(manifestPath, 262144);
            var existing = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), PerfJsonContext.Default.PerfAnalysisManifest)
                ?? throw new InvalidDataException("The analysis cache manifest is empty.");
            if (existing.SchemaVersion == 1 && existing.DecoderVersion == 5 && existing.AnalyzerVersion == 4 &&
                existing.Fingerprint == fingerprint)
            {
                foreach (var file in CacheFiles)
                {
                    var path = Path.Join(cache, file);
                    CheckRegularFile(path, MaximumCacheBytes);
                    if (!existing.CacheHashes.TryGetValue(file, out var hash) || Hash(path) != hash)
                    {
                        throw new InvalidDataException("Analysis cache content has changed. Remove only the analysis cache directory and retry.");
                    }
                }
                return new(capture, existing, cache);
            }
        }
        var staging = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(staging);
        try
        {
            var manifest = Decode(capture, staging, fingerprint, token);
            foreach (var file in CacheFiles)
            {
                manifest.CacheHashes.Add(file, Hash(Path.Join(staging, file)));
            }
            File.WriteAllText(Path.Join(staging, "manifest.json"),
                JsonSerializer.Serialize(manifest, PerfJsonContext.Default.PerfAnalysisManifest));
            if (Directory.Exists(cache))
            {
                // Never delete files that were not created by this cache format.
                EnsureCacheOnly(cache);
            }
            var old = cache + "." + Guid.NewGuid().ToString("N") + ".old";
            if (AtomicFile.ReplaceDirectory(staging, cache, old, token))
            {
                DeleteCache(old);
            }
            return new(capture, manifest, cache);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                DeleteCache(staging);
            }
        }
    }

    /// <summary>Whether <see cref="Open"/> can read the capture: it has ended, and its trace is there and not too large.</summary>
    internal static bool CanOpen(PerfCaptureDocument capture)
    {
        var files = capture.TraceFiles.Select(file => new FileInfo(Path.Join(capture.Directory, file))).ToArray();
        return capture.Finalized && files.Length > 0 && files.All(file => file.Exists && file.Length <= MaximumTraceBytes) &&
            files.Sum(file => file.Length) <= MaximumTotalTraceBytes;
    }

    internal static FileStream AcquireLock(string directory, string name, TimeSpan wait, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(Path.Join(directory, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            // Only sharing and lock violations mean another analysis holds the file.
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                if (Stopwatch.GetElapsedTime(started) >= wait)
                {
                    throw new IOException("Another winapp perf analyze is using this capture. Retry when it finishes.", ex);
                }
            }
            token.WaitHandle.WaitOne(100);
            token.ThrowIfCancellationRequested();
        }
    }

    private static PerfAnalysisManifest Decode(PerfCaptureDocument capture, string staging, string fingerprint,
        CancellationToken token)
    {
        var manifest = new PerfAnalysisManifest { Fingerprint = fingerprint };
        var events = new List<PerfEvent>();
        long retainedBytes = 0;
        try
        {
            foreach (var file in capture.TraceFiles)
            {
                var sourceRecord = 0;
                var clock = PerfEtwReader.Read(Path.Join(capture.Directory, file), capture.Target!.Pid,
                    PerfProviders.AnalyzedEvents(capture.Providers), raw =>
                    {
                        sourceRecord++;
                        if (++manifest.TargetRecords >= 5_000_000)
                        {
                            throw new PerfAnalysisLimitException("Five-million target-record limit reached.");
                        }
                        // What an imported trace still has from before the part that the recorder kept completely.
                        if (capture.Imported is not null && raw.Qpc < capture.ReadyQpc)
                        {
                            return;
                        }
                        var e = raw.Provider == PerfProviders.Clr
                            ? ClrGcEventDecoder.Decode(raw, "v" + manifest.TargetRecords, capture.ReadyQpc!.Value, capture.Frequency)
                            : raw.Provider == PerfProviders.Reactor
                            ? ReactorEventDecoder.Decode(raw, "v" + manifest.TargetRecords, capture.ReadyQpc!.Value, capture.Frequency)
                            : WinUiEventDecoder.Decode(raw, "v" + manifest.TargetRecords, capture.ReadyQpc!.Value, capture.Frequency);
                        if (e is null)
                        {
                            return;
                        }
                        e = e with { SourceFile = file, TargetRecord = sourceRecord };
                        retainedBytes += JsonSerializer.SerializeToUtf8Bytes(e, PerfJsonContext.Default.PerfEvent).Length;
                        if (events.Count >= 1_000_000 || retainedBytes > 128L * 1024 * 1024)
                        {
                            throw new PerfAnalysisLimitException("Selected-event or 128-MiB retained-evidence limit reached.");
                        }
                        events.Add(e);
                    }, token);
                if (clock.Frequency != capture.Frequency)
                {
                    throw new InvalidDataException("ETL clock frequency does not match capture calibration.");
                }
                manifest.ReaderEventsLost = checked(manifest.ReaderEventsLost + clock.EventsLost);
            }
        }
        catch (PerfAnalysisLimitException ex)
        {
            manifest.IncompleteReasons.Add(ex.Message);
        }
        var ambiguous = capture.TraceFiles.Length > 1
            ? events.GroupBy(e => (e.Qpc, Thread: e.Family == "gc" ? 0 : e.Thread))
                .Where(g => g.Select(e => e.SourceFile).Distinct().Skip(1).Any())
                .SelectMany(g => g.Where(e => e.Phase is "begin" or "end" || e.Family == "gc").Select(e => e.Id))
                .ToHashSet(StringComparer.Ordinal)
            : [];
        using var eventWriter = new StreamWriter(Path.Join(staging, "events.ndjson"), false, new UTF8Encoding(false));
        using var callWriter = new StreamWriter(Path.Join(staging, "calls.ndjson"), false, new UTF8Encoding(false));
        using var gcWriter = new StreamWriter(Path.Join(staging, "gc.ndjson"), false, new UTF8Encoding(false));
        var gcAnalyzer = new PerfGcAnalyzer(interval =>
        {
            gcWriter.WriteLine(JsonSerializer.Serialize(interval, PerfJsonContext.Default.PerfGcInterval));
            manifest.GcIntervals++;
        });
        var analyzer = new PerfAnalyzer(call =>
        {
            callWriter.WriteLine(JsonSerializer.Serialize(call, PerfJsonContext.Default.PerfCall));
            manifest.Calls++;
        });
        var coverageDecodeErrors = 0;
        try
        {
            foreach (var original in events.OrderBy(e => e.Qpc))
            {
                var e = ambiguous.Contains(original.Id)
                    ? original with { DecodeError = "Unresolved ordering across ETL files.", Phase = "unknown" }
                    : original;
                token.ThrowIfCancellationRequested();
                string? elementId = null;
                if (e.Family == "gc")
                {
                    gcAnalyzer.Accept(e);
                }
                else
                {
                    elementId = analyzer.Accept(e);
                }
                eventWriter.WriteLine(JsonSerializer.Serialize(e with { ElementId = elementId }, PerfJsonContext.Default.PerfEvent));
                manifest.Events++;
                manifest.FirstEventMs ??= e.TimeMs;
                manifest.LastEventMs = e.TimeMs;
                if (e.DecodeError is not null)
                {
                    manifest.DecodeErrors++;
                    if (e.Family != "diagnostics")
                    {
                        coverageDecodeErrors++;
                    }
                }
                else
                {
                    manifest.Families[e.Family] = manifest.Families.GetValueOrDefault(e.Family) + 1;
                }
                manifest.OmittedPayloadFields += e.OmittedFields;
            }
        }
        catch (PerfAnalysisLimitException ex)
        {
            manifest.IncompleteReasons.Add(ex.Message);
        }
        analyzer.Complete();
        gcAnalyzer.Complete();
        manifest.IncompleteGcIntervals = gcAnalyzer.IncompleteIntervals;
        using (var elementWriter = new StreamWriter(Path.Join(staging, "elements.ndjson"), false, new UTF8Encoding(false)))
        {
            foreach (var element in analyzer.Elements)
            {
                elementWriter.WriteLine(JsonSerializer.Serialize(element, PerfJsonContext.Default.PerfElement));
            }
        }
        manifest.Elements = analyzer.Elements.Count;
        manifest.IncompleteReasons.AddRange(IncompleteReasons(capture, manifest.ReaderEventsLost));
        manifest.CaptureReasons.AddRange(manifest.IncompleteReasons);
        if (coverageDecodeErrors > 0)
        {
            manifest.IncompleteReasons.Add("Selected events have unsupported descriptors or malformed payloads.");
        }
        if (manifest.IncompleteGcIntervals > 0)
        {
            manifest.IncompleteReasons.Add("Some CLR collection/suspension boundaries are incomplete.");
        }
        return manifest;
    }

    /// <summary>Why the recording itself, before anything reads it, can miss events.</summary>
    internal static IEnumerable<string> IncompleteReasons(PerfCaptureDocument capture, long eventsLostWhileReading)
    {
        if (capture.State != "completed")
        {
            yield return capture.Error ?? "The capture did not complete normally.";
        }
        // A session of WinUI Profiler counts lost events, but not lost buffers.
        var buffersLost = capture.Imported is { Session: true } ? capture.BuffersLost ?? 0 : capture.BuffersLost;
        if (capture.EventsLost != 0 || buffersLost != 0 || eventsLostWhileReading != 0)
        {
            yield return "Recording events were lost, or the recorder could not confirm whether any were lost.";
        }
        if (capture.Imported is not null)
        {
            // The remaining reasons are about the way winapp records.
            yield break;
        }
        if (capture.TargetExited)
        {
            yield return "The app closed before recording finished, so its final events may be missing. Stop recording before closing the app.";
        }
        if (capture.Runtime is null && capture.Providers.Any(p => p.Id == PerfProviders.Xaml))
        {
            yield return "The app's WinUI runtime version could not be identified.";
        }
    }

    public static IEnumerable<T> Read<T>(PerfAnalysis analysis, string file, JsonTypeInfo<T> type)
    {
        if (!CacheFiles.Contains(file, StringComparer.Ordinal))
        {
            throw new ArgumentException("Unknown cache artifact.");
        }
        var path = Path.Join(analysis.Directory, file);
        CheckRegularFile(path, MaximumCacheBytes);
        using var reader = new StreamReader(path, new UTF8Encoding(false, true));
        var chars = new char[65536];
        var count = 0;
        while (!reader.EndOfStream)
        {
            var length = 0;
            int ch;
            while ((ch = reader.Read()) >= 0 && ch != '\n')
            {
                if (length == chars.Length)
                {
                    throw new InvalidDataException("Oversized analysis cache record.");
                }
                chars[length++] = (char)ch;
            }
            if (++count > 1_000_000)
            {
                throw new InvalidDataException("Too many analysis cache records.");
            }
            yield return JsonSerializer.Deserialize(chars.AsSpan(0, length), type)
                ?? throw new InvalidDataException("Empty analysis cache record.");
        }
    }

    private static string Fingerprint(PerfCaptureDocument capture, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("decoder:5;analyzer:4;" + VersionHelper.GetVersionString()));
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(capture, PerfJsonContext.Default.PerfCaptureDocument));
        long total = 0;
        foreach (var file in capture.TraceFiles)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Join(capture.Directory, file);
            CheckRegularFile(path, MaximumTraceBytes);
            total += new FileInfo(path).Length;
            if (total > MaximumTotalTraceBytes)
            {
                throw new InvalidDataException("Capture ETL files exceed the one-GiB input limit.");
            }
            hash.AppendData(Encoding.UTF8.GetBytes(file));
            hash.AppendData(Convert.FromHexString(Hash(path)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static void CheckRegularFile(string path, long maxBytes)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > maxBytes ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (file.Directory!.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("Missing, oversized, or redirected performance artifact.");
        }
    }

    internal static void EnsureCacheOnly(string directory)
    {
        if (PathSafety.IsReparsePoint(directory))
        {
            throw new IOException("The analysis cache directory cannot be a junction, symbolic link, or network path.");
        }
        if (Directory.EnumerateDirectories(directory).Any() ||
            Directory.EnumerateFiles(directory).Any(p => Path.GetFileName(p) != "manifest.json" &&
                !CacheFiles.Contains(Path.GetFileName(p), StringComparer.Ordinal)))
        {
            throw new IOException("The analysis directory contains files not owned by the performance cache.");
        }
    }

    private static void DeleteCache(string directory)
    {
        EnsureCacheOnly(directory);
        foreach (var file in CacheFiles.Append("manifest.json"))
        {
            File.Delete(Path.Join(directory, file));
        }
        Directory.Delete(directory);
    }
}
