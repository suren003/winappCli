// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>An element or visual of two snapshots. One side is null when only the other snapshot has it.</summary>
/// <param name="parent">Where it is now, or was when it was removed. Null at the top of a tree.</param>
internal sealed class MatchedNode(SnapshotDiffSide? before, SnapshotDiffSide? after, MatchedNode? parent)
{
    public SnapshotDiffSide? Before => before;

    public SnapshotDiffSide? After => after;

    public SnapshotDiffSide Newest => (after ?? before)!;

    public MatchedNode? Parent => parent;

    /// <summary>Where it was before. Null for an added node.</summary>
    public MatchedNode? ParentBefore { get; set; }

    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

    /// <summary>The topmost node that was added or removed together with this one; the node itself when there is none.</summary>
    public MatchedNode Topmost =>
        parent is { Before: null } && before is null || parent is { After: null } && after is null ? parent.Topmost : this;

    /// <summary>
    /// <c>added</c>, <c>removed</c>, <c>properties</c>, <c>moved</c>, <c>reordered</c>, <c>replaced</c>; empty when nothing changed.
    /// </summary>
    public string[] Changes { get; set; } = [];
}

/// <summary>
/// Finds the nodes that two snapshots have in common. The profiler compares the addresses of their objects. That is exact for
/// controls. But visuals and other elements, such as Grid or TextBlock, often get another object from WinUI, and another node
/// can get the old address. So what the addresses don't settle is matched by its place in the tree.
/// </summary>
internal sealed class SnapshotMatching
{
    // Where a node is, as opposed to what it is.
    private static readonly string[] Position = ["layoutSlot", "boundsInParent", "offset", "transformMatrix"];

    private readonly Snapshot _before;
    private readonly Snapshot _after;
    private readonly bool _elements;

    private SnapshotMatching(SnapshotDiffNode[] nodes, bool elements)
    {
        List<(SnapshotDiffSide Before, SnapshotDiffSide After)> sameObject =
            [.. nodes.Where(node => node is { Before: not null, After: not null }).Select(node => (node.Before!, node.After!))];
        _before = new(nodes.Select(node => node.Before), sameObject.ToDictionary(pair => pair.Before.Id, pair => pair.After));
        _after = new(nodes.Select(node => node.After), sameObject.ToDictionary(pair => pair.After.Id, pair => pair.Before));
        _elements = elements;
        MatchInside(0, 0);
        foreach (var (before, after) in sameObject)
        {
            if (!_before.Matches.ContainsKey(before.Id) && !_after.Matches.ContainsKey(after.Id) && IsSame(before, after))
            {
                Match(before, after);
                MatchInside(before.Id, after.Id);
            }
        }
    }

    /// <summary>The nodes of both snapshots in tree order. A removed node follows the one that was in front of it.</summary>
    /// <param name="nodes">The profiler's answer about all nodes.</param>
    /// <param name="elements">False for visuals.</param>
    public static List<MatchedNode> Match(SnapshotDiffNode[] nodes, bool elements)
    {
        var matching = new SnapshotMatching(nodes, elements);
        List<MatchedNode> all = [];
        matching.AddInside(null, all);
        matching.FindChanges(all);
        return all;
    }

    private void Match(SnapshotDiffSide before, SnapshotDiffSide after)
    {
        _before.Matches.Add(before.Id, after);
        _after.Matches.Add(after.Id, before);
    }

    /// <summary>
    /// Whether the object that is at another place now still belongs to the same node: something inside it came along, or it has
    /// the same values. Too many visuals have the same values for that.
    /// </summary>
    private bool IsSame(SnapshotDiffSide before, SnapshotDiffSide after) =>
        _before.KeptContent(before) || _elements && Values(before) == Values(after);

    /// <summary>Matches what is inside two nodes that belong together.</summary>
    /// <param name="before">The ID of the node before; 0 for the tops of the trees.</param>
    private void MatchInside(ulong before, ulong after)
    {
        foreach (var node in _before.Children[before])
        {
            if (_before.SameObject.TryGetValue(node.Id, out var same) && ParentId(same) == after &&
                (same.ChildIndex == node.ChildIndex || IsSame(node, same)))
            {
                Match(node, same);
            }
        }
        MatchByPlace(before, after, sameValues: true);
        MatchByPlace(before, after, sameValues: false);
        foreach (var node in _before.Children[before])
        {
            if (_before.Matches.TryGetValue(node.Id, out var match) && ParentId(match) == after)
            {
                MatchInside(node.Id, match.Id);
            }
        }
    }

    private void MatchByPlace(ulong before, ulong after, bool sameValues)
    {
        var candidates = Unmatched(_after, after, before, sameValues).GroupBy(node => node.Place, node => node.Node)
            .ToDictionary(group => group.Key, group => new Queue<SnapshotDiffSide>(group));
        foreach (var (place, node) in Unmatched(_before, before, after, sameValues))
        {
            if (candidates.TryGetValue(place, out var nodes) && nodes.TryDequeue(out var match))
            {
                Match(node, match);
            }
        }
    }

    /// <summary>The nodes inside another one that have no match yet, in their order.</summary>
    /// <param name="other">The parent's ID in the other snapshot.</param>
    private IEnumerable<(Place Place, SnapshotDiffSide Node)> Unmatched(Snapshot snapshot, ulong parent, ulong other, bool sameValues)
    {
        var behind = 0ul;
        foreach (var node in snapshot.Children[parent])
        {
            if (snapshot.Matches.TryGetValue(node.Id, out var match))
            {
                if (_elements && ParentId(match) == other)
                {
                    behind = snapshot == _after ? node.Id : match.Id;
                }
            }
            else if (!snapshot.KeptContent(node))
            {
                yield return (new(behind, node.Type, node.Name, sameValues ? Values(node) : null), node);
            }
        }
    }

    /// <summary>Adds what is inside a node of the result; the tops of the trees when it is null.</summary>
    private void AddInside(MatchedNode? parent, List<MatchedNode> all)
    {
        var (before, after) = parent is null ? (0, 0) : (parent.Before?.Id, parent.After?.Id);
        var removed = new Dictionary<ulong, List<SnapshotDiffSide>>();
        var behind = 0ul;
        foreach (var node in before is { } id ? _before.Children[id] : [])
        {
            if (!_before.Matches.TryGetValue(node.Id, out var match))
            {
                removed.TryAdd(behind, []);
                removed[behind].Add(node);
            }
            else if (ParentId(match) == after)
            {
                behind = match.Id;
            }
        }
        AddRemoved(0);
        foreach (var node in after is { } id ? _after.Children[id] : [])
        {
            Add(new(_after.Matches.GetValueOrDefault(node.Id), node, parent));
            AddRemoved(node.Id);
        }

        void AddRemoved(ulong behind)
        {
            foreach (var node in removed.GetValueOrDefault(behind) ?? [])
            {
                Add(new(node, null, parent));
            }
        }

        void Add(MatchedNode node)
        {
            all.Add(node);
            AddInside(node, all);
        }
    }

    private void FindChanges(List<MatchedNode> all)
    {
        var before = all.Where(node => node.Before is not null).ToDictionary(node => node.Before!.Id);
        foreach (var node in before.Values)
        {
            node.ParentBefore = node.Before!.ParentId is { } id ? before[id] : null;
        }
        var reordered = all.Where(node => node is { Before: not null, After: not null, Parent: not null } && node.ParentBefore == node.Parent)
            .GroupBy(node => node.Parent).SelectMany(siblings => Reordered([.. siblings])).ToHashSet();
        foreach (var node in all)
        {
            node.Changes = [.. Changes(node)];
        }

        IEnumerable<string> Changes(MatchedNode node)
        {
            if (node is not { Before: { } old, After: { } current })
            {
                yield return node.Before is null ? "added" : "removed";
                yield break;
            }
            if (!JsonElement.DeepEquals(old.Properties, current.Properties))
            {
                yield return "properties";
            }
            if (node.ParentBefore != node.Parent)
            {
                yield return "moved";
            }
            if (reordered.Contains(node))
            {
                yield return "reordered";
            }
            if (_before.SameObject.GetValueOrDefault(old.Id)?.Id != current.Id)
            {
                yield return "replaced";
            }
        }
    }

    /// <summary>
    /// The fewest nodes that explain the new order: when the last one of a list is the first one now, only that one, although all
    /// others are one place further back.
    /// </summary>
    /// <param name="siblings">The nodes that stayed inside the same one, in their new order.</param>
    private static IEnumerable<MatchedNode> Reordered(MatchedNode[] siblings)
    {
        var oldPlaces = siblings.OrderBy(node => node.Before!.ChildIndex).ThenBy(node => node.Before!.Id).Index()
            .ToDictionary(place => place.Item, place => place.Index);
        // The longest sequence of nodes that still follow each other in their old order stayed, all others were put elsewhere.
        // For each length, ends has the lowest old place at which such a sequence ends.
        List<int> ends = [];
        var lengths = new int[siblings.Length];
        for (var index = 0; index < siblings.Length; index++)
        {
            var place = oldPlaces[siblings[index]];
            lengths[index] = ~ends.BinarySearch(place);
            if (lengths[index] < ends.Count)
            {
                ends[lengths[index]] = place;
            }
            else
            {
                ends.Add(place);
            }
        }
        var next = ends.Count - 1;
        for (var index = siblings.Length - 1; index >= 0; index--)
        {
            if (lengths[index] == next)
            {
                next--;
            }
            else
            {
                yield return siblings[index];
            }
        }
    }

    private static ulong ParentId(SnapshotDiffSide node) => node.ParentId ?? 0;

    private static string Values(SnapshotDiffSide node) =>
        string.Concat(node.Properties.EnumerateObject().Where(property => !Position.Contains(property.Name)));

    /// <summary>What two nodes with different objects must have in common.</summary>
    /// <param name="Behind">
    /// The nearest element in front that both snapshots have, by its ID after. So the rows that were scrolled into a list aren't
    /// taken for those that were scrolled out of it. 0 for visuals: their neighbors mostly get another object together with them.
    /// </param>
    /// <param name="Values">Null when they may differ.</param>
    private readonly record struct Place(ulong Behind, string? Type, string? Name, string? Values);

    private sealed class Snapshot(IEnumerable<SnapshotDiffSide?> nodes, Dictionary<ulong, SnapshotDiffSide> sameObject)
    {
        /// <summary>By the ID of the parent; 0 for the tops of the trees.</summary>
        public ILookup<ulong, SnapshotDiffSide> Children { get; } = nodes.OfType<SnapshotDiffSide>()
            .OrderBy(node => node.ChildIndex).ThenBy(node => node.Id).ToLookup(ParentId);

        /// <summary>By ID, the node of the other snapshot that has the same object.</summary>
        public Dictionary<ulong, SnapshotDiffSide> SameObject => sameObject;

        /// <summary>By ID, the node of the other snapshot that it was matched with.</summary>
        public Dictionary<ulong, SnapshotDiffSide> Matches { get; } = [];

        /// <summary>Whether the object still has at least one of the objects inside it.</summary>
        public bool KeptContent(SnapshotDiffSide node) => sameObject.TryGetValue(node.Id, out var same) &&
            Children[node.Id].Any(child => sameObject.TryGetValue(child.Id, out var inside) && inside.ParentId == same.Id);
    }
}
