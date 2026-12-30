// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance.Profiler;

// What WinUI Profiler's compare-runs and snapshot diff print. Only the parts winapp uses are declared.

internal sealed record CompareRunsAnswer(CompareRunsSide Before, CompareRunsSide After);

/// <param name="ElapsedRunMedians">How long the frames or regions took, in milliseconds.</param>
/// <param name="EventCountRunMedians">How many events were recorded in them.</param>
internal sealed record CompareRunsSide(CompareRunsDistribution ElapsedRunMedians, CompareRunsDistribution EventCountRunMedians);

internal sealed record CompareRunsDistribution(int Count, double Minimum, double Median, double P95, double Maximum);

internal sealed record SnapshotDiffAnswer(SnapshotDiffNode[] Nodes, SnapshotResources? Resources);

/// <summary>A node of one snapshot, or of both when it has the same object in them. The nodes are in tree order.</summary>
internal sealed record SnapshotDiffNode(SnapshotDiffSide? Before, SnapshotDiffSide? After);

/// <param name="Id">Names the node in its snapshot only.</param>
/// <param name="Properties">An object with all its values.</param>
internal sealed record SnapshotDiffSide(ulong Id, ulong? ParentId, int? ChildIndex, string? Type, string? Name, JsonElement Properties);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CompareRunsAnswer))]
[JsonSerializable(typeof(SnapshotDiffAnswer))]
internal sealed partial class CompareAnswersContext : JsonSerializerContext;
