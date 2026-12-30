// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance.Profiler;

// What WinUI Profiler's snapshot commands print. Only the parts winapp uses are declared.

/// <summary>One line that <c>snapshot capture</c> prints while it works.</summary>
internal sealed record SnapshotEvent(string? Type, SnapshotEventData? Data);

internal sealed record SnapshotEventData(string? Path, int? XamlNodes, int? CompositionNodes, long? StartQpc, long? EndQpc, string? Error);

internal sealed record SnapshotListAnswer(SnapshotListItem[] Snapshots);

/// <param name="Error">Why the file could not be read. Then nothing else about it is known.</param>
internal sealed record SnapshotListItem(string Path, int? XamlNodes, int? CompositionNodes, string? Error);

internal sealed record SnapshotTreeAnswer(SnapshotTreeItem[] Nodes);

/// <param name="MatchingIds">The same thing in the other tree: an element's visuals, or a visual's elements.</param>
internal sealed record SnapshotTreeItem(SnapshotNode Node, int Depth, ulong[] ChildIds, ulong[] MatchingIds);

internal sealed record SnapshotNode(ulong Id, ulong? ParentId, string? Type, string? Name, string? ObjectAddress,
    string? VisualAddress, Dictionary<string, JsonElement>? Properties);

/// <param name="ObjectId">The same thing in the session's events; null when it isn't known there.</param>
internal sealed record SnapshotHistoryAnswer(long? ObjectId, SnapshotHistoryEvent[]? Events);

internal sealed record SnapshotHistoryEvent(double RelativeMilliseconds, int ThreadId, string ProviderName, string Name, long? FrameNumber);

/// <summary>The counts of one snapshot, or of two. With one snapshot its values are in <c>after</c>.</summary>
internal sealed record SnapshotResourcesAnswer(SnapshotResources Resources);

internal sealed record SnapshotResources(string? BeforeStatus, string? AfterStatus, SnapshotCounter[]? Rows);

/// <param name="ResourceIndex">The kind of resource; null for a value of WinUI's memory allocator.</param>
/// <param name="IsTracked">False when WinUI has a counter for this but never changes it.</param>
internal sealed record SnapshotCounter(string Metric, int? ResourceIndex, string? ResourceName, bool IsBytes, bool? IsTracked,
    decimal? Before, decimal? After, decimal? Delta);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SnapshotEvent))]
[JsonSerializable(typeof(SnapshotListAnswer))]
[JsonSerializable(typeof(SnapshotTreeAnswer))]
[JsonSerializable(typeof(SnapshotHistoryAnswer))]
[JsonSerializable(typeof(SnapshotResourcesAnswer))]
internal sealed partial class SnapshotAnswersContext : JsonSerializerContext;
