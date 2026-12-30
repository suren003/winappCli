// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The snapshot that <c>--view tree</c> and <c>--view tree-resources</c> read.</summary>
/// <param name="Id">Null for a file outside a recording.</param>
/// <param name="TimeMs">When it began, on the clock of the recording's other views; null when the recording doesn't say.</param>
/// <param name="DurationMs">How long reading the trees took. The app's UI thread was busy with it.</param>
/// <param name="Family">The tree the rows are from.</param>
/// <param name="Nodes">The size of that whole tree.</param>
internal sealed record SnapshotSummary(string? Id, string Name, string File, double? TimeMs, double? DurationMs, string? Family = null,
    int? Nodes = null);

/// <param name="TimeMs">Null for a file that somebody copied into the recording's folder.</param>
/// <param name="Error">Why nothing is known about its nodes.</param>
internal sealed record SnapshotRow(string Id, string Name, string File, double? TimeMs, double? DurationMs, int? Elements, int? Visuals,
    string? Error) : ProfilerRow(Id, "snapshot");

/// <summary>An element or a visual. The rows are in tree order: a node comes right before the nodes inside it.</summary>
/// <param name="Id">Only valid in this snapshot and this tree.</param>
/// <param name="Depth">0 for the top of the window or of an open popup.</param>
/// <param name="Hidden">True when the node itself is collapsed or not visible.</param>
/// <param name="Children">How many nodes are directly inside it, also when the rows leave them out.</param>
internal sealed record TreeNodeRow(string Id, string Kind, int Depth, string? ParentId, string? Type, string? Name, string? Text,
    bool? Hidden, double? Width, double? Height, int Children) : ProfilerRow(Id, Kind);

internal sealed record SnapshotNodeReference(string Id, string? Type, string? Name);

/// <summary>The one node that <c>--element</c> asks for.</summary>
/// <param name="Address">Its address in the app.</param>
/// <param name="Parents">From the top of the tree down to its parent.</param>
/// <param name="Matches">The same thing in the other tree: an element's visuals, or a visual's element. Null when WinUI doesn't tell.</param>
/// <param name="History">Its events in the recording; null when they aren't known.</param>
internal sealed record SnapshotNodeDetails(string Id, string Kind, string? Type, string? Name, string? Address,
    List<SnapshotNodeReference> Parents, List<SnapshotNodeReference>? Matches, Dictionary<string, JsonElement> Properties,
    SnapshotNodeHistory? History);

/// <param name="Object">Its ID in <c>--view objects</c>, which lists all its events.</param>
/// <param name="First">The first ones.</param>
internal sealed record SnapshotNodeHistory(string Object, int Events, List<RawEventRow> First);

/// <summary>A kind of object that WinUI counts in the whole app.</summary>
/// <param name="Created">How many WinUI has created since it began to count.</param>
/// <param name="Destroyed">Null when WinUI only counts how many it creates.</param>
/// <param name="Live">How many there were at the time; null like <paramref name="Destroyed"/>.</param>
internal sealed record ResourceCountRow(string Name, decimal? Created, decimal? Destroyed, decimal? Live) : ProfilerRow(null, "resource");

/// <summary>A value of WinUI's memory allocator.</summary>
internal sealed record AllocatorRow(string Name, decimal Value, string Unit) : ProfilerRow(null, "allocator");
