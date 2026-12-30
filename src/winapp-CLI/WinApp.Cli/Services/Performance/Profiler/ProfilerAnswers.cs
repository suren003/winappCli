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
/// <param name="SampleIntervalMilliseconds">The time one sample stands for.</param>
internal sealed record AttributedCpu(string Availability, string? Note, double? SampleIntervalMilliseconds, long? Samples,
    double? OnCpuMilliseconds, double? NotObservedRunningMilliseconds, List<SampledFunction> Exclusive, List<SampledFunction> Inclusive);

/// <param name="Frame"><c>Module!Function</c>; null for all functions of the module without a name together.</param>
/// <param name="Enclosing">Whether it ran around the whole interval, as <c>Main</c> and the message loop do.</param>
internal sealed record SampledFunction(string Module, string? Frame, long Samples, double? Ms, bool? Enclosing)
{
    /// <summary>The function without its module.</summary>
    public string? Function => Frame?.StartsWith(Module + "!", StringComparison.Ordinal) == true ? Frame[(Module.Length + 1)..] : Frame;
}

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

/// <param name="Note">Why DLLs are missing, when the recording doesn't have all.</param>
internal sealed record DllsAnswer(bool Recorded, bool HardFaultsRecorded, string? Note, long Total, List<LoadedDll> Dlls);

/// <param name="HardFaults">How often Windows read a part of the DLL from the disk; null when the recording doesn't tell.</param>
internal sealed record LoadedDll(string Path, double? LoadMilliseconds, long? HardFaults);

/// <param name="Samples">The samples of the selected thread and time.</param>
/// <param name="Threads">All threads with samples in the selected time, busiest first.</param>
/// <param name="Modules">The files the sampled code came from.</param>
internal sealed record CpuAnswer(CpuSampling Sampling, long Samples, List<CpuThread> Threads, List<CpuModule> Modules,
    CpuFunctionPage? Functions, List<CpuCall>? Tree, CpuFunctionCalls? Function);

/// <param name="IntervalMs">The time one sample stands for.</param>
/// <param name="Samples">All samples of the recording.</param>
internal sealed record CpuSampling(double? IntervalMs, long Samples, string? Note);

internal sealed record CpuThread(int ThreadId, long Samples, double? Ms, bool UiThread);

internal sealed record CpuModule(string Name, string? FilePath);

internal sealed record CpuFunctionPage(long Total, List<CpuFunction> Rows);

/// <param name="Frame">The function, without its module; null for all functions of the module without a name together.</param>
internal sealed record CpuFunction(string Module, string? Frame, long SelfSamples, double? SelfMs, long InclusiveSamples,
    double? InclusiveMs);

/// <param name="Truncated">Whether the profiler left out functions below this one.</param>
internal sealed record CpuCall(string Module, string? Frame, long Samples, double? Ms, double? SelfMs, bool Truncated,
    List<CpuCall> Children);

/// <param name="Matches">The functions the text matches. The callers and callees are known only when it is one.</param>
internal sealed record CpuFunctionCalls(List<CpuFunction> Matches, CpuFunction? Selected, List<CpuCall> Callers, List<CpuCall> Callees);

/// <param name="Failed">Files whose symbol file was found but couldn't be read.</param>
internal sealed record SymbolizeAnswer(int Modules, int Resolved, int NotFound, int Failed);

/// <param name="CriticalPath">Only profiler builds with a module that isn't public can tell it.</param>
internal sealed record LatencyAnswer(LatencyCpu CpuPrecise, LatencyPath? CriticalPath);

/// <param name="ReadyMilliseconds">The time the thread could have run, but no CPU was free.</param>
/// <param name="Availability"><c>Available</c>, <c>Partial</c> or <c>Unavailable</c>.</param>
/// <param name="Note">What the recording lacks.</param>
internal sealed record LatencyCpu(double RunningMilliseconds, double ReadyMilliseconds, double WaitingMilliseconds,
    double UnknownMilliseconds, List<LatencySegment> Segments, string? Availability = null, string? Note = null);

/// <summary>A time in which the thread was in one state. Functions are <c>Module!Function</c>, the innermost first.</summary>
/// <param name="State"><c>Running</c>, <c>Ready</c>, <c>Waiting</c> or <c>Unknown</c>.</param>
/// <param name="StartMilliseconds">From the start of the frame or region.</param>
/// <param name="WaitReason">Windows' own name for what kind of wait it was.</param>
/// <param name="ReadyingProcessId">The process of the thread that ended the wait.</param>
/// <param name="ReadyingByInterrupt">Whether a device or a timer ended it while that thread happened to run; null when unknown.</param>
/// <param name="SwitchInStack">The functions the thread was in while it waited.</param>
internal sealed record LatencySegment(string State, double StartMilliseconds, double DurationMilliseconds, string? WaitReason,
    int? ReadyingProcessId, int? ReadyingThreadId, string? ReadyingProcessName, bool? ReadyingByInterrupt, List<string>? SwitchInStack,
    List<string>? ReadyingStack);

internal sealed record LatencyPath(List<LatencyPathNode> Nodes);

/// <param name="StartMilliseconds">From the start of the frame or region.</param>
internal sealed record LatencyPathNode(string Kind, string Description, int? ProcessId, int? ThreadId, double StartMilliseconds,
    double EndMilliseconds, List<LatencyPathNode> Children);

/// <summary>One page of a list that the profiler keeps in its database.</summary>
internal sealed record RowsAnswer<T>(long Total, List<T> Rows);

/// <summary>An object of DirectComposition.</summary>
/// <param name="ResourceType">DirectComposition's own number for the type of the object.</param>
/// <param name="CreationMilliseconds">Null for an object that existed before the recording.</param>
/// <param name="ReleaseMilliseconds">Null when the recording has no release of it.</param>
internal sealed record NativeCompositionObject(long NativeResourceId, long? ResourceType, double? CreationMilliseconds,
    double? ReleaseMilliseconds);

/// <summary>A composition object as WinUI reported it when it created it.</summary>
/// <param name="ResourceName">For example <c>Composition.SpriteVisual</c>.</param>
/// <param name="NativeResourceId">The DirectComposition object it probably is; null when none or more than one fits.</param>
internal sealed record WinUICompositionObject(string ResourceName, int ThreadId, double WinUIMilliseconds, long? NativeResourceId,
    long? ResourceType, double? ReleaseMilliseconds);

/// <param name="TextureHandle">The address of the texture.</param>
/// <param name="TextureGraphicsObjectId">Null when several textures had this address and the recording can't tell which one it was.</param>
/// <param name="AllocationBytes">Its memory; null when the recording doesn't tell.</param>
internal sealed record TextureAnswer(string TextureHandle, long? TextureGraphicsObjectId, int? Width, int? Height, int? Format,
    int ElementCount, int SurfaceCount, double? FirstObservationMs, double? LastObservationMs, long? AllocationBytes,
    List<TextureElement>? Elements);

/// <param name="ElementId">The address of the element.</param>
/// <param name="Bindings">How often the element got a surface in the texture.</param>
internal sealed record TextureElement(long? ElementObjectId, string? ElementId, string? ElementType, string? ElementName, int Bindings);

/// <summary>A time in which an element had a surface.</summary>
/// <param name="Role"><c>Brush</c> for content such as an image, <c>Mask</c> for the shape of, for example, text.</param>
/// <param name="EndMs">Null when the element still had it at the end of the recording.</param>
internal sealed record ElementSurface(long? ElementObjectId, string? ElementId, string? ElementType, string? ElementName, string Role,
    string SurfaceId, double? StartMs, double? EndMs, string? EndReason, int? SurfaceWidth, int? SurfaceHeight, int? SurfaceFormat);

/// <summary>The same as <see cref="ElementSurface"/>, with the texture that held the surface when something was drawn to it.</summary>
/// <param name="BindingSeq">The same in all rows about one time in which the element had the surface.</param>
internal sealed record ElementTexture(long BindingSeq, long? ElementObjectId, string? ElementId, string? ElementType, string? ElementName,
    string Role, string SurfaceId, double? BindingStartMs, double? BindingEndMs, string? BindingEndReason, string TextureHandle,
    long? TextureGraphicsObjectId, int? Width, int? Height, int? Format, long? AllocationBytes);

/// <param name="Storyboards">All storyboards that the recording has something about.</param>
/// <param name="DestroyedWhileActive">Those that the app deleted while they ran, for example when it closed.</param>
/// <param name="Active">Those that still ran at the end.</param>
internal sealed record AnimationsAnswer(long Storyboards, long DestroyedWhileActive, List<RunningStoryboard> Active);

/// <param name="HasIndependentAnimation">Whether a part of it runs without the UI thread.</param>
/// <param name="LastObservedMs">When WinUI last reported it. It reports a running storyboard about once a second.</param>
/// <param name="Unconfirmed">Whether that was too long ago to be sure that it still ran at the end.</param>
internal sealed record RunningStoryboard(ulong StoryboardId, string? Name, bool? HasIndependentAnimation, int? ChildCount,
    double? ActiveSinceMs, double? ActiveForMs, double? LastObservedMs, bool Unconfirmed);

/// <param name="Storyboard">Null when it didn't run at the end.</param>
internal sealed record StoryboardAnswer(RunningStoryboard? Storyboard, List<AnimationTimeline> Timelines, List<AnimationRecord> Records);

/// <param name="InCurrentRun">Whether the storyboard's latest run had it.</param>
internal sealed record AnimationTimeline(ulong TimelineId, string? Name, string? TargetName, string? PropertyPath, bool InCurrentRun);

/// <param name="Source">The event that WinUI wrote: <c>StoryboardActivity</c> or <c>AnimationActivity</c>.</param>
internal sealed record AnimationRecord(double Milliseconds, string Source, string Operation, string? State, string? Name);

// A call tree nests two JSON levels for each call.
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, MaxDepth = 1024,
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
[JsonSerializable(typeof(DllsAnswer))]
[JsonSerializable(typeof(CpuAnswer))]
[JsonSerializable(typeof(SymbolizeAnswer))]
[JsonSerializable(typeof(LatencyAnswer))]
[JsonSerializable(typeof(RowsAnswer<NativeCompositionObject>))]
[JsonSerializable(typeof(RowsAnswer<WinUICompositionObject>))]
[JsonSerializable(typeof(RowsAnswer<TextureAnswer>))]
[JsonSerializable(typeof(RowsAnswer<ElementSurface>))]
[JsonSerializable(typeof(RowsAnswer<ElementTexture>))]
[JsonSerializable(typeof(AnimationsAnswer))]
[JsonSerializable(typeof(StoryboardAnswer))]
[JsonSerializable(typeof(SymbolSearch))]
internal sealed partial class ProfilerAnswersContext : JsonSerializerContext;
