// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// The answer of a view that WinUI Profiler reads. It has the same envelope as <see cref="PerfQueryResult"/>. Times are
/// milliseconds from the moment the recording was ready unless a field says otherwise.
/// </summary>
internal sealed class ProfilerResult
{
    public int SchemaVersion { get; init; } = 1;
    public required string CaptureId { get; init; }
    public required string View { get; init; }
    public required PerfRange Range { get; init; }
    public required PerfCoverage Coverage { get; init; }
    /// <summary>True when the recording hasn't ended, so the same question can have more to answer later.</summary>
    public bool? StillRecording { get; init; }
    /// <summary>Why the recording can't answer the question; null when it can, even if it found nothing.</summary>
    public string? Unavailable { get; init; }
    public LaunchSummary? Launch { get; init; }
    public ExplainSummary? Explain { get; init; }
    public CpuSummary? Cpu { get; init; }
    /// <summary>The object whose events the rows are.</summary>
    public ObjectRow? Object { get; init; }
    public required List<ProfilerRow> Rows { get; init; }
    public int Returned => Rows.Count;
    public int Total { get; init; }
    public int Offset { get; init; }
    public int? NextOffset { get; set; }
    public bool ByteBudgetLimited { get; set; }
    public string[] Limitations { get; init; } = [];
}

/// <param name="From"><c>process start</c>, or <c>launch request</c> when the time starts when winapp asked Windows for the app.</param>
/// <param name="FromMs">When that was, on the clock of the other views.</param>
/// <param name="LongestStepId">The step that ends the longest gap.</param>
/// <param name="NotReached">The app's own steps that the recording doesn't have.</param>
/// <param name="FirstFrameId">The first frame the app drew, for <c>--view explain</c>.</param>
internal sealed record LaunchSummary(string From, double? FromMs, string? LongestStepId, string[] NotReached, string? FirstFrameId);

/// <param name="Name">What the interval is: the frame's number, or what started the region.</param>
/// <param name="FirstFrame">True for the first frame the app drew.</param>
/// <param name="Cpu">Null when the recording has no CPU samples.</param>
/// <param name="AppFunctions">The app's own functions by the time in them and in what they call. Times overlap.</param>
/// <param name="HottestFunctions">All functions by the time in the function itself.</param>
internal sealed record ExplainSummary(string Id, string Kind, string Name, int ThreadId, double FromMs, double ToMs, double DurationMs,
    bool? FirstFrame, IntervalCpu? Cpu = null, List<FunctionTime>? AppFunctions = null, List<FunctionTime>? HottestFunctions = null);

/// <param name="NotRunningMs">The rest of the duration: the thread waited or had no free CPU.</param>
/// <param name="IntervalMs">The time one sample stands for.</param>
internal sealed record IntervalCpu(double? RunningMs, double? NotRunningMs, long Samples, double? IntervalMs);

/// <param name="Name">Null for all functions of the module without a name together.</param>
/// <param name="Percent">Of the whole duration.</param>
internal sealed record FunctionTime(string? Name, string Module, double? Ms, double? Percent);

/// <param name="ThreadId">Null for all threads.</param>
/// <param name="Ms">The CPU time of the selected thread and time. Threads that run at the same time add up.</param>
/// <param name="IntervalMs">The time one sample stands for.</param>
/// <param name="Threads">The busiest threads in the selected time.</param>
/// <param name="Function">The function that <c>--filter</c> names, when it is only one.</param>
internal sealed record CpuSummary(int? ThreadId, long Samples, double? Ms, double? IntervalMs, List<ThreadCpu> Threads, FunctionRow? Function);

/// <param name="Percent">Of the CPU time of all threads.</param>
internal sealed record ThreadCpu(int ThreadId, bool? UiThread, double? Ms, double? Percent);

[JsonDerivedType(typeof(LaunchStepRow))]
[JsonDerivedType(typeof(IntervalRow))]
[JsonDerivedType(typeof(StepTimeRow))]
[JsonDerivedType(typeof(ObjectRow))]
[JsonDerivedType(typeof(RawEventRow))]
[JsonDerivedType(typeof(EventCountRow))]
[JsonDerivedType(typeof(DllRow))]
[JsonDerivedType(typeof(FunctionRow))]
[JsonDerivedType(typeof(CallRow))]
internal abstract record ProfilerRow(
    [property: JsonPropertyOrder(-2)] string? Id,
    [property: JsonPropertyOrder(-1)] string Kind);

/// <param name="Ms">From the launch's start; see <see cref="LaunchSummary.From"/>.</param>
internal sealed record LaunchStepRow(string Id, string Name, double Ms, double? SincePreviousMs, double? TimeMs, int? ThreadId, long Count)
    : ProfilerRow(Id, "step");

/// <summary>A frame, a region of interest, or an operation the profiler marks as interesting.</summary>
/// <param name="FromMs">Null for a frame that was running when the recording began.</param>
/// <param name="ToMs">Null for a frame that was running when the recording ended.</param>
/// <param name="Drew">For a frame, whether it drew something; null when the recording doesn't tell.</param>
/// <param name="FrameId">For other rows, the frame that ran at the time.</param>
internal sealed record IntervalRow(string? Id, string Kind, string Name, int ThreadId, double? FromMs, double? ToMs, double? DurationMs,
    long? FrameNumber = null, bool? Drew = null, string? FrameId = null, string? RegionId = null, long? Events = null)
    : ProfilerRow(Id, Kind);

/// <summary>The time a WinUI step took inside one frame or region.</summary>
/// <param name="Ms">The time in the step itself, without the steps inside it. These times add up to the whole interval.</param>
/// <param name="InclusiveMs">The time from the step's start to its end.</param>
/// <param name="CpuMs">How much of <paramref name="Ms"/> the thread ran; null when the recording has no CPU samples.</param>
/// <param name="Unpaired">How often the recording has only the step's start or its end, so that its time isn't known.</param>
internal sealed record StepTimeRow(string Kind, string Name, string? Provider, double Ms, double? Percent, double InclusiveMs,
    double? CpuMs, int Occurrences, int? Unpaired) : ProfilerRow(null, Kind);

/// <param name="Address">Its address in the app. Windows can give the same address to a later object.</param>
internal sealed record ObjectRow(string Id, string Kind, string? Type, string? Name, string Address, long Events, double FirstMs,
    double LastMs) : ProfilerRow(Id, Kind);

/// <param name="ObjectFields">For the events of one object, the fields that hold it.</param>
internal sealed record RawEventRow(double TimeMs, int ThreadId, string Provider, string Event, long? FrameNumber,
    Dictionary<string, JsonElement>? Fields, List<EventObjectReference>? Objects, List<string>? ObjectFields = null)
    : ProfilerRow(null, "event");

internal sealed record EventObjectReference(string? Id, string? Field, string? Type, string? Name);

/// <param name="Fields">The names of the event's fields, separated by commas.</param>
/// <param name="Launcher">True for an event of the process that started the app.</param>
internal sealed record EventCountRow(string Provider, string Event, long Count, string? Fields, bool? Launcher) : ProfilerRow(null, "count");

/// <param name="HardFaults">How often Windows read a part of the DLL from the disk; null when the recording doesn't tell.</param>
internal sealed record DllRow(string Name, string Path, double? LoadMs, long? HardFaults) : ProfilerRow(null, "dll");

/// <param name="Name">Null for all functions of the module without a name together.</param>
/// <param name="SelfMs">The CPU time in the function itself.</param>
/// <param name="InclusiveMs">The CPU time in the function and in what it calls.</param>
internal sealed record FunctionRow(string? Name, string Module, double? SelfMs, double? SelfPercent, double? InclusiveMs,
    double? InclusivePercent) : ProfilerRow(null, "function");

/// <summary>A function in a call tree, a caller, or a callee. The rows below it with a higher depth belong to it.</summary>
/// <param name="Ms">The CPU time while this call was on the stack.</param>
/// <param name="More">True when there are more calls below it than <c>--depth</c> shows.</param>
internal sealed record CallRow(string Kind, int Depth, string? Name, string Module, double? Ms, double? Percent, double? SelfMs, bool? More)
    : ProfilerRow(null, Kind);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProfilerResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class ProfilerResultContext : JsonSerializerContext;
