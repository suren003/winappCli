// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

internal sealed record PerfProcessIdentity(int Pid, DateTime CreationUtc)
{
    public static PerfProcessIdentity Read(Process process) => new(process.Id, process.StartTime.ToUniversalTime());

    public Process Open()
    {
        var process = Process.GetProcessById(Pid);
        if (Read(process) != this)
        {
            process.Dispose();
            throw new InvalidOperationException("The process ID has been reused by another process.");
        }
        return process;
    }
}

/// <summary>Where a recording that winapp didn't make itself comes from.</summary>
/// <param name="File">The name of the imported file, without its folder.</param>
/// <param name="Process">The name of the app's .exe file, or null when the file doesn't have it.</param>
/// <param name="Tool">The program that recorded it, or null when the file doesn't say.</param>
/// <param name="Session">
/// Whether the file was a session of WinUI Profiler. The capture's <c>profiler</c> folder is then the only copy of it, so
/// winapp never deletes it or makes it again.
/// </param>
/// <param name="TargetStartKnown">
/// False when the file doesn't say when the app started. The target's creation time is then only the latest it can be.
/// </param>
/// <param name="DllLoads">Whether the file says which DLLs were loaded during the recording.</param>
/// <param name="CpuFromMs">
/// From when on all CPU samples and thread waits are there, if that is later than the app's events. Null when they are there
/// from the start, or not at all.
/// </param>
internal sealed record PerfImport(string File, string? Process, string? Tool, bool Session, bool TargetStartKnown, bool DllLoads,
    double? CpuFromMs = null);

/// <summary>The user's own WinUI DLLs that an app is started with.</summary>
/// <param name="Folder">Where the user has them.</param>
/// <param name="LauncherPid">The process that started the app with them, or null when it isn't known.</param>
internal sealed record PerfPrivateWinUI(string Folder, int? LauncherPid = null);

internal sealed record PerfMarker(string Name, [property: JsonNumberHandling(JsonNumberHandling.WriteAsString |
    JsonNumberHandling.AllowReadingFromString)] long Qpc);

/// <summary>A snapshot in the capture's <c>snapshots</c> folder, with the time it took from start to end.</summary>
internal sealed record PerfSnapshotNote(string Name, string File,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] long StartQpc,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] long EndQpc);

internal sealed record PerfProvider(Guid Id, string Name, string Keywords, byte Level, ushort[]? EventIds = null,
    bool Optional = false)
{
    [JsonIgnore]
    public PerfProviderScope Scope { get; init; }
    [JsonIgnore]
    public ulong KeywordMask => ulong.Parse(Keywords, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
internal sealed record PerfProviderState(Guid Id, string State, bool? EventIdFilterApplied, string? Error = null);
internal sealed record PerfRuntime(string Path, string? FileVersion, string? ProductVersion, string? Architecture);

internal sealed class PerfCaptureDocument
{
    /// <summary>The most snapshots a recording can note; more would make capture.json too large to read again.</summary>
    internal const int MaxSnapshots = 100;

    public int SchemaVersion { get; set; } = 1;
    public required string Id { get; set; }
    public required string Directory { get; set; }
    public Guid SessionId { get; set; }
    public required string SessionName { get; set; }
    public string State { get; set; } = "starting";
    public string? Error { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? LastControlError { get; set; }
    public string? StopReason { get; set; }
    public string StartupCoverage { get; set; } = "attached; startup not recorded";
    public string Mode { get; set; } = PerfProfileModes.Attach;
    /// <summary>Set when <c>winapp perf import</c> made the capture from another tool's recording.</summary>
    public PerfImport? Imported { get; set; }
    public bool DebuggerAttached { get; set; }
    public int DurationSec { get; set; } = 30;
    public int MaxSizeMiB { get; set; } = 512;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ReadyUtc { get; set; }
    public DateTime? StoppedUtc { get; set; }
    public PerfProcessIdentity? Target { get; set; }
    /// <summary>The name of the app's process, without .exe. Null in recordings of older winapp versions.</summary>
    public string? ProcessName { get; set; }
    public PerfProcessIdentity? Worker { get; set; }
    /// <summary>The winapp process that started the app. Null when the app was already running.</summary>
    public PerfProcessIdentity? Launcher { get; set; }
    /// <summary>Where the user's own WinUI DLLs are that the app was started with. Null when it uses those it came with.</summary>
    public string? WinUIFolder { get; set; }
    /// <summary>The process that started the app with those DLLs. Null when it isn't known.</summary>
    public int? WinUILauncherPid { get; set; }
    /// <summary>"all" when CPU functions, DLL loads and hard page faults were recorded. Null when they were not.</summary>
    public string? Stacks { get; set; }
    /// <summary>True when thread waits were recorded. Null when they were not.</summary>
    public bool? Waits { get; set; }
    /// <summary>The snapshots of the app's element tree taken during the recording.</summary>
    public List<PerfSnapshotNote>? Snapshots { get; set; }
    public PerfRuntime? Runtime { get; set; }
    public List<PerfRuntime> ManagedRuntimes { get; set; } = [];
    public string? RuntimeProbeError { get; set; }
    public PerfProcessResources? ProcessResources { get; set; }
    public string WindowsVersion { get; set; } = Environment.OSVersion.VersionString;
    public string CollectorVersion { get; set; } = VersionHelper.GetVersionString();
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public long Frequency { get; set; } = Stopwatch.Frequency;
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public long? ReadyQpc { get; set; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public long? StopQpc { get; set; }
    public uint? EventsLost { get; set; }
    public uint? BuffersLost { get; set; }
    public bool TargetExited { get; set; }
    public List<PerfProviderState> ProviderStates { get; set; } = [];
    public PerfProvider[] Providers { get; set; } = PerfProviders.All;
    public List<PerfMarker> Markers { get; set; } = [];
    public PerfWindowEvidence WindowEvidence { get; set; } = new();
    [JsonIgnore]
    public bool WindowEvidenceRecorded { get; private set; } = true;
    public string[] TraceFiles { get; set; } = [];
    [JsonIgnore]
    public bool Finalized => State is "completed" or "failed";

    /// <summary>Notes a snapshot once, so that winapp can send the same note again when it got no answer.</summary>
    public void AddSnapshot(PerfSnapshotNote note)
    {
        Snapshots ??= [];
        if (Snapshots.Any(known => string.Equals(known?.File, note.File, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        if (Snapshots.Count >= MaxSnapshots)
        {
            throw new ArgumentException($"A recording can have at most {MaxSnapshots} snapshots.");
        }
        Snapshots.Add(note);
    }

    public void Save() => AtomicFile.WriteAllText(Path.Join(Directory, "capture.json"),
        JsonSerializer.Serialize(this, PerfJsonContext.Default.PerfCaptureDocument));

    public static PerfCaptureDocument Load(string directory)
    {
        var file = new FileInfo(Path.Join(Path.GetFullPath(directory), "capture.json"));
        if (!file.Exists || file.Length > 262144)
        {
            throw new InvalidDataException("A capture.json file of at most 256 KiB is required.");
        }
        var json = AtomicFile.ReadAllText(file.FullName);
        var capture = JsonSerializer.Deserialize(json, PerfJsonContext.Default.PerfCaptureDocument)
            ?? throw new InvalidDataException("Empty capture manifest.");
        using (var document = JsonDocument.Parse(json))
        {
            capture.WindowEvidenceRecorded = document.RootElement.TryGetProperty("windowEvidence", out _);
        }
        if (capture.SchemaVersion != 1 || !Guid.TryParseExact(capture.Id, "N", out _) ||
            capture.DurationSec < 1 || capture.MaxSizeMiB < 1 ||
            // Another tool's recording can be longer and larger than the ones winapp makes.
            capture.Imported is null && (capture.DurationSec > 300 || capture.MaxSizeMiB > 1024) ||
            capture.Frequency <= 0 || capture.Markers.Count > 256 || capture.TraceFiles.Length > 32 ||
            !capture.WindowEvidence.IsValid())
        {
            throw new InvalidDataException("Unsupported or invalid capture manifest.");
        }
        foreach (var path in capture.TraceFiles)
        {
            if (string.IsNullOrEmpty(path) || Path.GetFileName(path) != path ||
                path.Contains(':') || !path.StartsWith("trace.etl", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Invalid ETL artifact path.");
            }
        }
        capture.Directory = file.DirectoryName!;
        capture.ProcessResources?.Validate();
        return capture;
    }
}

internal static partial class PerfProviders
{
    public static readonly Guid Xaml = new("531A35AB-63CE-4BCF-AA98-F88C7A89E455");
    public static readonly Guid Diagnostics = new("59E7A714-73A4-4147-B47E-0957048C75C4");
    public static readonly Guid Operational = new("2DC72F6E-E4D1-5F58-3245-09A4243799DD");
    public static readonly Guid Controls = new("F55F7011-988D-4674-A724-E01B39DC7AF6");
    public static readonly Guid Clr = new("e13c0d23-ccbc-4e12-931b-d9cc2eee27e4");
    public static readonly Guid ClrRundown = new("a669021c-c450-4609-a035-5af59af4df18");
    public static readonly Guid DirectComposition = new("c44219d0-f344-11df-a5e2-b307dfd72085");
    public static readonly Guid XamlProfiler = new("b3f4d2db-9f31-4f20-a04a-b9b16d5961a1");
    // The ID that earlier WinUI versions use for the same source.
    public static readonly Guid XamlProfilerEarlier = new("a1b2c3d4-e5f6-4a5b-9c8d-7e6f5a4b3c2d");
    public static readonly Guid ControlsTelemetry = new("21e0ae07-56a7-55b5-12f9-011e6bc08cca");
    public static readonly Guid Direct3D11 = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
    public static readonly Guid DxgKrnl = new("802ec45a-1e99-4b83-9920-87c98277ba9d");
    public static readonly Guid Win32k = new("8c416c79-d49b-4f01-a467-e56d3aa8234c");
    // Microsoft-UI-Reactor-Perf: TraceLogging render spans from Microsoft.UI.Reactor apps. Apps that do not
    // register it write nothing, so enabling it is harmless for other apps.
    public static readonly Guid Reactor = new("0902a96c-4e92-5b91-4d2b-5a8058055c78");

    /// <summary>The event sources, and of them the event IDs, that the analysis reads.</summary>
    public static readonly PerfProvider[] Analyzed =
    [
        new(Xaml, "Microsoft-Windows-XAML", "fffffffffff295d5", 5),
        new(Operational, "Microsoft.UI.Xaml", "ffffffffffffffff", 5),
        new(Controls, "Microsoft.UI.Xaml.Controls.Perf", "ffffffffffffffff", 4),
        new(Diagnostics, "Microsoft-Windows-XAML-Diagnostics", "ffffffffffffffff", 5,
            [1, 2, 26, 27, 59, 60, 61, 62, 64, 65, 66, 67, 83]),
        new(Clr, "Microsoft-Windows-DotNETRuntime", "1", 4, [1, 2, 3, 7, 8, 9], Optional: true),
        new(DirectComposition, "Microsoft-Windows-DirectComposition", "3", 5,
            [2, 3, 4, 5, 10, 11, 25], Optional: true),
        // Pass (0x1) and Component (0x2) spans at informational level; the verbose child-list and state keywords stay off.
        new(Reactor, "Microsoft-UI-Reactor-Perf", "3", 4, Optional: true),
    ];

    /// <summary>The event sources of a recording without administrator rights.</summary>
    public static readonly PerfProvider[] All =
    [
        .. Analyzed,
        new(XamlProfiler, "Microsoft-Windows-XAML-Profiler", "ffffffffffffffff", 5, Optional: true),
        new(XamlProfilerEarlier, "Microsoft-Windows-XAML-Profiler", "ffffffffffffffff", 5, Optional: true),
        new(ControlsTelemetry, "Microsoft.UI.Xaml.Controls", "ffffffffffffffff", 5, Optional: true),
        // Devices (0x2) and resources (0x4), such as textures.
        new(Direct3D11, "Microsoft-Windows-Direct3D11", "6", 5, Optional: true),
    ];
}

internal static class PerfProfileModes
{
    /// <summary>Attaches a private session to the launched process; no elevation, startup may be missed.</summary>
    public const string Attach = "attach";
    /// <summary>Starts an elevated session before launch so startup is recorded.</summary>
    public const string Elevated = "elevated";
    /// <summary>Another tool made the recording.</summary>
    public const string Imported = "imported";
}

internal sealed record PerfControlRequest(string Credential, string Operation,
    PerfProcessIdentity? Target = null, string? Name = null, string? StartupCoverage = null, bool DebuggerAttached = false,
    PerfEtwScope? Scope = null, PerfProcessIdentity? Launcher = null, PerfSnapshotNote? Snapshot = null,
    PerfPrivateWinUI? PrivateWinUI = null);
internal sealed record PerfControlResponse(PerfCaptureDocument? Capture, string? Error = null);
internal sealed record PerfControlRegistration(string Id, string Directory, string Credential,
    Guid SessionId, int DurationSec, int MaxSizeMiB, PerfProcessIdentity? Worker = null, PerfProcessIdentity? Target = null,
    string Mode = PerfProfileModes.Attach, PerfRecordingOptions? Options = null, string? LaunchStepsHash = null);
internal sealed record PerfCommandError(string Code, string Message, bool PartialOutput);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PerfCaptureDocument))]
[JsonSerializable(typeof(PerfControlRequest))]
[JsonSerializable(typeof(PerfControlResponse))]
[JsonSerializable(typeof(PerfControlRegistration))]
[JsonSerializable(typeof(PerfEvent))]
[JsonSerializable(typeof(PerfCall))]
[JsonSerializable(typeof(PerfGcInterval))]
[JsonSerializable(typeof(PerfElement))]
[JsonSerializable(typeof(PerfWindowEvent))]
[JsonSerializable(typeof(PerfWindowExperience))]
[JsonSerializable(typeof(PerfAnalysisManifest))]
[JsonSerializable(typeof(PerfQueryResult))]
[JsonSerializable(typeof(PerfResourceSample))]
[JsonSerializable(typeof(PerfLiveStatus))]
[JsonSerializable(typeof(PerfCommandError))]
internal sealed partial class PerfJsonContext : JsonSerializerContext;
