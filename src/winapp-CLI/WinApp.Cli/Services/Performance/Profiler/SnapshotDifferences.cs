// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What changed in the elements or in the visuals between two snapshots.</summary>
/// <param name="nodes">The profiler's answer about all nodes, whether or not something changed.</param>
/// <param name="family"><c>xaml</c> for the elements, <c>composition</c> for the visuals.</param>
internal sealed class SnapshotDifferences(SnapshotDiffNode[] nodes, string family)
{
    private readonly List<MatchedNode> _nodes = SnapshotMatching.Match(nodes, elements: family == "xaml");
    private readonly string _kind = family == "xaml" ? "element" : "visual";

    public int Before => _nodes.Count(node => node.Before is not null);

    public int After => _nodes.Count(node => node.After is not null);

    /// <param name="before">Which snapshot the ID belongs to.</param>
    public MatchedNode? Find(string id, bool before) => _nodes.Find(node => Id(before ? node.Before : node.After) == id);

    /// <param name="top">Counts only what is inside this node; null for everything.</param>
    public NodeChangeCounts Count(MatchedNode? top)
    {
        var inside = Inside(top).ToList();
        return new(Of("added"), Of("removed"), Of("properties"), Of("moved"), Of("reordered"), Of("replaced"),
            inside.Count(node => node.Changes.Length == 0));

        int Of(string change) => inside.Count(node => node.Changes.Contains(change));
    }

    /// <summary>The nodes with one of the changes, in tree order.</summary>
    /// <param name="top">Looks only inside this node; null for everywhere.</param>
    /// <param name="changes">
    /// <c>all</c> for every node, <c>unchanged</c>, or the kinds of change. Null for a summary of what changed: without the
    /// nodes that only have another object, and with one row for everything that was added or removed together.
    /// </param>
    /// <param name="allProperties">Whether to list the values that didn't change, too.</param>
    public List<CompareRow> Select(MatchedNode? top, string? changes, bool allProperties)
    {
        var kinds = changes?.Split(',');
        var together = changes is null && top is not ({ Before: null } or { After: null })
            ? _nodes.CountBy(node => node.Topmost).ToDictionary()
            : null;
        return [.. Inside(top).Where(node => changes switch
        {
            null => node.Changes is not ([] or ["replaced"]) && (together is null || node.Topmost == node),
            "all" => true,
            "unchanged" => node.Changes.Length == 0,
            _ => node.Changes.Intersect(kinds!).Any(),
        }).Select(node => Row(node, allProperties, together?[node] - 1))];
    }

    /// <summary>One node with all its values.</summary>
    public NodeDifference Describe(MatchedNode node)
    {
        List<NodeLink> parents = [];
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            parents.Add(Link(parent)!);
        }
        parents.Reverse();
        var (before, after) = Places(node);
        return new(_kind, Id(node.Before), Id(node.After), node.Newest.Type, NullIfEmpty(node.Newest.Name), node.Changes, parents,
            MovedFrom(node), before, after, Properties(node, all: true));
    }

    private IEnumerable<MatchedNode> Inside(MatchedNode? top) => top is null
        ? _nodes
        : _nodes.SkipWhile(node => node != top).Skip(1).TakeWhile(node => node.Depth > top.Depth);

    /// <param name="inside">How many nodes inside it this row stands for.</param>
    private NodeDifferenceRow Row(MatchedNode node, bool allProperties, int? inside)
    {
        var (before, after) = Places(node);
        // Everything about a node that is only in one snapshot is different. That says nothing, except for its text.
        var single = node.Before is null || node.After is null;
        var properties = single && !allProperties ? [] : Properties(node, allProperties);
        return new(_kind, node.Depth, Id(node.Before), Id(node.After), node.Newest.Type, NullIfEmpty(node.Newest.Name),
            single ? Text(node.Newest) : null, node.Changes, inside > 0 ? inside : null, Link(node.Parent), MovedFrom(node), before, after,
            properties.Count == 0
                ? null
                : properties.ConvertAll(property => property with { Before = Shorten(property.Before), After = Shorten(property.After) }));
    }

    private static NodeLink? MovedFrom(MatchedNode node) => node.Changes.Contains("moved") ? Link(node.ParentBefore) : null;

    private static NodeLink? Link(MatchedNode? node) => node is null
        ? null
        : new(Id(node.Before), Id(node.After), node.Newest.Type, NullIfEmpty(node.Newest.Name));

    private static (int? Before, int? After) Places(MatchedNode node) =>
        node.Changes.Contains("reordered") ? (node.Before!.ChildIndex, node.After!.ChildIndex) : (null, null);

    /// <summary>The changed values first.</summary>
    private static List<PropertyDifference> Properties(MatchedNode node, bool all)
    {
        var (before, after) = (Values(node.Before), Values(node.After));
        return [.. before.Keys.Union(after.Keys).Select(name =>
        {
            var (old, current) = (Value(before, name), Value(after, name));
            return new PropertyDifference(name, old, current,
                old is null || current is null || !JsonElement.DeepEquals(old.Value, current.Value));
        }).Where(property => all || property.Changed).OrderByDescending(property => property.Changed)];

        static Dictionary<string, JsonElement> Values(SnapshotDiffSide? side) =>
            side?.Properties.EnumerateObject().ToDictionary(property => property.Name, property => property.Value) ?? [];

        static JsonElement? Value(Dictionary<string, JsonElement> values, string name) =>
            values.TryGetValue(name, out var value) ? SnapshotTree.Readable(name, value) : null;
    }

    private static string? Text(SnapshotDiffSide node) =>
        node.Properties.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? NullIfEmpty(SnapshotTree.Shorten(text.GetString()!))
            : null;

    /// <summary>A row has the start of a long text. The node on its own has all of it.</summary>
    private static JsonElement? Shorten(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text && text.GetString() is { } full && SnapshotTree.Shorten(full) is var start && start != full
            ? SnapshotTree.Text(start)
            : value;

    private static string? Id(SnapshotDiffSide? side) => side is null ? null : SnapshotTree.Id(side.Id);

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
