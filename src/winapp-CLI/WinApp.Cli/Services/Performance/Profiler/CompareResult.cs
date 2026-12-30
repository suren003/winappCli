// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What <c>winapp perf compare</c> found. Times are milliseconds, and a change is after minus before.</summary>
internal sealed class CompareResult
{
    public int SchemaVersion { get; init; } = 1;
    /// <summary>Set when recordings were compared.</summary>
    public CompareSides<List<ComparedRecording>>? Recordings { get; init; }
    /// <summary>Set when two snapshot files were compared.</summary>
    public CompareSides<ComparedSnapshot>? Snapshots { get; init; }
    /// <summary>For snapshots, the tree the rows are from: <c>xaml</c> or <c>composition</c>.</summary>
    public string? Family { get; init; }
    /// <summary>Why the two sides may differ for other reasons than the app's code.</summary>
    public string[] Warnings { get; init; } = [];
    public required CompareCoverage Coverage { get; init; }
    public LaunchDifference? Launch { get; init; }
    public IntervalDifference? Interval { get; init; }
    public NodeChangeCounts? Changes { get; init; }
    public NodeDifference? Node { get; init; }
    public ResourceDifferences? Resources { get; init; }
    /// <summary>For snapshots; null when the recording doesn't tell, or with <c>--element</c>.</summary>
    public TextureDifferences? Textures { get; init; }
    /// <summary>For snapshots, the types of composition objects whose number changed; null like <see cref="Textures"/>.</summary>
    public List<CompositionDifference>? Composition { get; init; }
    /// <summary>For recordings where the time of <see cref="Interval"/> went, for snapshots the elements or visuals.</summary>
    public required List<CompareRow> Rows { get; init; }
    public int Returned => Rows.Count;
    public int Total { get; private set; }
    public int Offset { get; private set; }
    public int? NextOffset { get; private set; }
    public bool ByteBudgetLimited { get; private set; }
    public string[] Limitations { get; init; } = [];

    /// <summary>Keeps one page of the rows, no longer than the options allow.</summary>
    public void Page(int limit, int offset, int maxBytes)
    {
        Total = Rows.Count;
        Offset = offset;
        Rows.RemoveRange(0, Math.Min(offset, Total));
        if (Rows.Count > limit)
        {
            Rows.RemoveRange(limit, Rows.Count - limit);
        }
        NextOffset = Rows.Count > 0 && offset + Rows.Count < Total ? offset + Rows.Count : null;
        maxBytes -= Encoding.UTF8.GetByteCount(Environment.NewLine);
        while (JsonSerializer.SerializeToUtf8Bytes(this, CompareResultContext.Default.CompareResult).Length > maxBytes)
        {
            if (Rows.Count <= 1)
            {
                throw new ArgumentException("The query envelope cannot fit --max-bytes; increase the budget or narrow the query.");
            }
            Rows.RemoveAt(Rows.Count - 1);
            NextOffset = Offset + Rows.Count;
            ByteBudgetLimited = true;
        }
    }
}

internal sealed record CompareSides<T>(T Before, T After);

/// <param name="Complete">False when a recording or snapshot lacks something that was compared.</param>
internal sealed record CompareCoverage(bool Complete, string[] Reasons);

/// <summary>One time in the recordings of one side.</summary>
/// <param name="Count">How many recordings.</param>
/// <param name="MinMs">Null with only one recording, like <paramref name="P95Ms"/> and <paramref name="MaxMs"/>.</param>
internal sealed record CompareTimes(int Count, double? MinMs, double MedianMs, double? P95Ms, double? MaxMs)
{
    /// <summary>The change of the medians. A side without the step spent no time in it.</summary>
    public static double Change(CompareTimes? before, CompareTimes? after) =>
        (after?.MedianMs ?? 0) - (before?.MedianMs ?? 0);

    public static double? ChangePercent(CompareTimes? before, CompareTimes? after) =>
        before is { MedianMs: > 0 } ? Change(before, after) * 100 / before.MedianMs : null;
}

internal record TimeDifference(CompareTimes? Before, CompareTimes? After)
{
    public double ChangeMs => CompareTimes.Change(Before, After);
    /// <summary>Of the median before; null when that is 0.</summary>
    public double? ChangePercent => CompareTimes.ChangePercent(Before, After);
}

/// <param name="App">The name of its process, or null when the recording doesn't say.</param>
/// <param name="LaunchMs">From the first to the last launch step that all recordings have. Null when launches were not compared.</param>
/// <param name="Id">The compared frame or region.</param>
/// <param name="DurationMs">How long that took.</param>
internal sealed record ComparedRecording(string CaptureId, string Directory, string? App, string Mode, string StartupCoverage,
    string? WinUIVersion, bool Complete, double? LaunchMs, string? Id, double? DurationMs);

/// <param name="From">The first launch step that all recordings have. <paramref name="Total"/> starts there.</param>
/// <param name="To">The last one.</param>
/// <param name="NotCompared">Steps that some recordings don't have.</param>
internal sealed record LaunchDifference(string From, string To, TimeDifference Total, List<LaunchStepDifference> Steps, string[] NotCompared);

/// <summary>The time from the previous step in the list to this one.</summary>
/// <param name="BeforeAtMs">When the app reached the step, from the first one on. The median of the recordings.</param>
internal sealed record LaunchStepDifference(string Name, double BeforeAtMs, double AfterAtMs, CompareTimes? Before, CompareTimes? After)
    : TimeDifference(Before, After);

/// <summary>How long the compared frames or regions took.</summary>
/// <param name="Kind"><c>first-frame</c>, <c>frame</c>, or <c>region</c>.</param>
/// <param name="Name">What the regions began with, when it is the same for all.</param>
/// <param name="BeforeEvents">How many events were recorded in it. The median of the recordings.</param>
internal sealed record IntervalDifference(string Kind, string? Name, double? BeforeEvents, double? AfterEvents, CompareTimes? Before,
    CompareTimes? After) : TimeDifference(Before, After);

/// <param name="Nodes">How many elements or visuals it has.</param>
internal sealed record ComparedSnapshot(string File, int Nodes);

/// <summary>
/// How many nodes changed in which way. One node can have several changes. With <c>--element</c> only those inside that node count.
/// </summary>
/// <param name="Replaced">How many have the same type and place, but another object. For most elements that says nothing.</param>
internal sealed record NodeChangeCounts(int Added, int Removed, int Properties, int Moved, int Reordered, int Replaced, int Unchanged);

/// <summary>An element or visual that another one names. Its ID can differ between the snapshots.</summary>
internal sealed record NodeLink(string? BeforeId, string? AfterId, string? Type, string? Name);

/// <param name="Before">Null, and left out, when the node had no such property then.</param>
internal sealed record PropertyDifference(string Name, JsonElement? Before, JsonElement? After, bool Changed);

[JsonDerivedType(typeof(StepDifferenceRow))]
[JsonDerivedType(typeof(NodeDifferenceRow))]
internal abstract record CompareRow([property: JsonPropertyOrder(-1)] string Kind);

/// <summary>The time a WinUI step took inside the compared frame or region, without the steps inside it.</summary>
/// <param name="Kind"><c>step</c>, <c>wait</c>, or <c>outside</c> for the time outside all steps.</param>
/// <param name="Before">Null when no recording of that side has the step.</param>
internal sealed record StepDifferenceRow(string Kind, string Name, string? Provider, CompareTimes? Before, CompareTimes? After)
    : CompareRow(Kind)
{
    public double ChangeMs => CompareTimes.Change(Before, After);
    public double? ChangePercent => CompareTimes.ChangePercent(Before, After);
}

/// <summary>An element or a visual, in tree order.</summary>
/// <param name="BeforeId">Null when the node was added.</param>
/// <param name="AfterId">Null when the node was removed.</param>
/// <param name="Text">The text of an added or removed node.</param>
/// <param name="Changes">
/// <c>added</c>, <c>removed</c>, <c>properties</c>, <c>moved</c>, <c>reordered</c>, <c>replaced</c>; empty when nothing changed.
/// </param>
/// <param name="Inside">
/// How many nodes inside it were added or removed together with it and have no row of their own. Null when there are none.
/// </param>
/// <param name="Parent">Where it is now, or was when it was removed.</param>
/// <param name="BeforeIndex">For a reordered node, its place among the nodes with the same parent, from 0.</param>
internal sealed record NodeDifferenceRow(string Kind, int Depth, string? BeforeId, string? AfterId, string? Type, string? Name,
    string? Text, string[] Changes, int? Inside, NodeLink? Parent, NodeLink? MovedFrom, int? BeforeIndex, int? AfterIndex,
    List<PropertyDifference>? Properties) : CompareRow(Kind);

/// <summary>The one node that <c>--element</c> asks for.</summary>
/// <param name="Parents">From the top of the tree down to its parent.</param>
internal sealed record NodeDifference(string Kind, string? BeforeId, string? AfterId, string? Type, string? Name, string[] Changes,
    List<NodeLink> Parents, NodeLink? MovedFrom, int? BeforeIndex, int? AfterIndex, List<PropertyDifference> Properties);

/// <summary>What WinUI's own counts for the whole app say. Only what changed.</summary>
internal sealed record ResourceDifferences(List<ObjectCountDifference> Objects, List<MemoryDifference> Memory);

/// <param name="Created">How many WinUI created between the snapshots.</param>
/// <param name="Destroyed">How many it deleted in that time. Null when WinUI doesn't count that.</param>
/// <param name="LiveBefore">How many there were; null like <paramref name="Destroyed"/>.</param>
internal sealed record ObjectCountDifference(string Name, decimal? Created, decimal? Destroyed, decimal? LiveBefore, decimal? LiveAfter);

internal sealed record MemoryDifference(string Name, decimal Before, decimal After, decimal Change, string Unit);

/// <param name="Before">How many textures the app had.</param>
/// <param name="BeforeBytes">The memory of those whose size is known; null when no size is.</param>
/// <param name="Largest">The largest changes.</param>
internal sealed record TextureDifferences(int Before, int After, long? BeforeBytes, long? AfterBytes, int Added, int Removed, int Changed,
    List<TextureDifference> Largest);

/// <param name="Id">Its ID in <c>--view textures</c>, which says what it is for.</param>
/// <param name="Change"><c>added</c>, <c>removed</c>, or <c>changed</c>.</param>
/// <param name="BeforeBytes">Null when it didn't exist, or when its size isn't known.</param>
internal sealed record TextureDifference(string Id, string Change, int? Width, int? Height, string? Format, long? BeforeBytes, long? AfterBytes);

/// <param name="Type">Null when only DirectComposition's number of the type is known.</param>
internal sealed record CompositionDifference(string? Type, long? NativeType, long Before, long After);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CompareResult))]
internal sealed partial class CompareResultContext : JsonSerializerContext;
