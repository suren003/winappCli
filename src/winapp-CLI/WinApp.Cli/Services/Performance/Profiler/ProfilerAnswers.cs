// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance.Profiler;

// What WinUI Profiler's commands print with --json, limited to what winapp uses. Times are milliseconds from the start
// of the profiler's session unless a comment says otherwise.

/// <summary>The session a trace was read into.</summary>
/// <param name="StartQpc">When the session starts, on the clock of <c>QueryPerformanceCounter</c>.</param>
/// <param name="CompleteFromQpc">Where the kept events start, when the oldest had to be dropped.</param>
/// <param name="ProcessStartMilliseconds">When Windows created the process, when the trace says.</param>
internal sealed record ProfilerSessionInfo(int ProcessId, string? ProcessName, long StoredEvents, long? StartQpc, long? QpcFrequency,
    long? CompleteFromQpc, long? CompleteFromSeq, long? LostByEtw, long? DroppedByProfiler, double? ProcessStartMilliseconds,
    int? LauncherProcessId, bool? HardFaultsRecorded);

internal sealed record RecordAnswer(ProfilerSessionInfo Session);

/// <param name="Origin"><c>ProcessCreated</c>, <c>LauncherMilestone</c>, or <c>RecordingStart</c>.</param>
/// <param name="OriginLabel">The launcher's step the times start from, for <c>LauncherMilestone</c>.</param>
internal sealed record LaunchAnswer(string Origin, string? OriginLabel, List<LaunchMilestone> Milestones,
    List<LaunchMilestoneDefinition> NotReached, string? Notes);

/// <param name="Milliseconds">From the launch's origin, not from the session's start.</param>
internal sealed record LaunchMilestone(string Label, LaunchMilestoneDefinition? Definition, double Milliseconds,
    double? SincePreviousMilliseconds, long Count, int? ThreadId);

/// <param name="BuiltIn"><c>ProcessCreated</c> or <c>FirstFrameDrawn</c> for the steps that aren't one event.</param>
/// <param name="From"><c>App</c>, or <c>Launcher</c> for a step of the program that started the app.</param>
internal sealed record LaunchMilestoneDefinition(string? Label, string? LabelFrom, string? BuiltIn, string? From);

/// <param name="Drawn">Whether the thread drew a frame; null for its last one, where the recording doesn't tell.</param>
/// <param name="StartMilliseconds">Null for a frame that was running when the recording began.</param>
/// <param name="EndMilliseconds">Null for a frame that was running when the recording ended.</param>
internal sealed record FrameAnswer(long FrameId, int ThreadId, long? FrameNumber, bool? Drawn, double? StartMilliseconds,
    double? EndMilliseconds, long Events, bool Slow, double? TickMilliseconds);

/// <param name="Type"><c>Region</c>, <c>Frame</c>, <c>Operation</c>, <c>UpdateLayout</c> and others.</param>
/// <param name="RegionId">The region's own ID, or the region a row belongs to.</param>
internal sealed record InterestingRow(string Type, string Name, int ThreadId, double StartMilliseconds, double? StopMilliseconds,
    long? FrameNumber, string? Trigger, long? RegionId, long? TickId, double? DurationMilliseconds);

internal sealed record AttributionAnswer(string Scope, long Id, int ThreadId, string? Trigger, double StartMilliseconds,
    double EndMilliseconds, double ElapsedMilliseconds, AttributedCpu Cpu, List<AttributedPhase> Phases, AttributedPhase? Unphased,
    double RuntimeWaitMilliseconds, AttributedScheduling? Scheduling, List<string>? CaptureWarnings);

/// <param name="Availability"><c>Available</c>, <c>Partial</c> or <c>Unavailable</c>.</param>
internal sealed record AttributedCpu(string Availability, string? Note, long? Samples, double? OnCpuMilliseconds,
    double? NotObservedRunningMilliseconds, List<SampledFunction> Exclusive, List<SampledFunction> Inclusive);

internal sealed record SampledFunction(string? Module, string Frame, long Samples, double? Ms);

/// <summary>A WinUI step between a start and a stop event, or, without a name, the time outside every step.</summary>
/// <param name="ExclusiveMilliseconds">The time no nested step ran.</param>
internal sealed record AttributedPhase(string? Provider, string? Name, string? Kind, int Occurrences, int Clipped, int Unpaired,
    double InclusiveMilliseconds, double ExclusiveMilliseconds, double Milliseconds, double? SampledCpuMilliseconds,
    ScheduledTime? Scheduling);

internal sealed record AttributedScheduling(string Availability, ScheduledTime? Time, string? Note, List<ScheduledWait> Waits);

internal sealed record ScheduledTime(double RunningMilliseconds, double ReadyMilliseconds, double WaitingMilliseconds,
    double UnknownMilliseconds);

internal sealed record ScheduledWait(double Milliseconds, int Count, string? Reason, int? ReadyingProcessId, int? ReadyingThreadId);

internal sealed record ObjectAnswer(long ObjectId, string Kind, long Address, string? Type, string? Name, long Events,
    double FirstMilliseconds, double LastMilliseconds);

internal sealed record TimelineAnswer(ObjectAnswer Object, long Total, List<TimelineEntry> Events);

/// <param name="Fields">The event's fields that hold the object.</param>
internal sealed record TimelineEntry(ProfilerEvent Event, List<string>? Fields, long? FrameNumber);

internal sealed record EventsAnswer(long Total, List<EventEntry> Events);

internal sealed record EventEntry(ProfilerEvent Event, string? Bucket, List<EventObject>? Objects);

internal sealed record EventObject(string? Field, long? ObjectId, string? Type, string? Name);

internal sealed record ProfilerEvent(double RelativeMilliseconds, int ThreadId, string? ProviderName, string? Provider, string Name,
    List<ProfilerField>? Fields);

internal sealed record ProfilerField(string Name, JsonElement Value);

internal sealed record SummaryAnswer(long Events, long LauncherEvents, List<EventCount> Counts);

internal sealed record EventCount(string Provider, string Name, string? Fields, bool Launcher, long Count);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(RecordAnswer))]
[JsonSerializable(typeof(LaunchAnswer))]
[JsonSerializable(typeof(List<FrameAnswer>))]
[JsonSerializable(typeof(List<InterestingRow>))]
[JsonSerializable(typeof(AttributionAnswer))]
[JsonSerializable(typeof(List<ObjectAnswer>))]
[JsonSerializable(typeof(List<TimelineAnswer>))]
[JsonSerializable(typeof(EventsAnswer))]
[JsonSerializable(typeof(SummaryAnswer))]
internal sealed partial class ProfilerAnswersContext : JsonSerializerContext;
