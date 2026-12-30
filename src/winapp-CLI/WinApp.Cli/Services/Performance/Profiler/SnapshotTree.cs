// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The element tree or the visual tree of a snapshot.</summary>
internal sealed class SnapshotTree
{
    private const int TextLength = 80;

    private readonly SnapshotTreeItem[] _items;
    private readonly Dictionary<ulong, SnapshotTreeItem> _byId;
    private readonly bool _visuals;

    /// <param name="family"><c>xaml</c> for the elements, <c>composition</c> for the visuals.</param>
    public SnapshotTree(SnapshotTreeAnswer answer, string family)
    {
        _items = answer.Nodes;
        _byId = _items.ToDictionary(item => item.Node.Id);
        _visuals = family == "composition";
        HasLinks = _items.Any(item => item.MatchingIds.Length > 0 && Parents(item).Any(parent => parent.MatchingIds.Length > 0));
    }

    public int Count => _items.Length;

    public string Kind => _visuals ? "visual" : "element";

    /// <summary>
    /// Whether the snapshot says which visuals belong to which elements. Without help from WinUI only the top of each
    /// window and popup is known, and none of these is inside another.
    /// </summary>
    public bool HasLinks { get; }

    public SnapshotTreeItem Find(string id) =>
        _byId.GetValueOrDefault(ulong.Parse(id, CultureInfo.InvariantCulture)) ??
        throw new ArgumentException($"This snapshot has no {Kind} {id}. List them with --view tree" +
            (_visuals ? " --family composition." : "."));

    public static bool IsId(string text) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>The nodes that the options ask for, in tree order.</summary>
    /// <param name="top">Where to begin; null for the whole tree.</param>
    public List<ProfilerRow> Select(SnapshotTreeItem? top, PerfQueryOptions options)
    {
        IEnumerable<SnapshotTreeItem> items = _items;
        if (top is not null)
        {
            // In tree order the nodes inside a node follow it, up to the next one that isn't deeper.
            items = _items.SkipWhile(item => item != top).TakeWhile(item => item == top || item.Depth > top.Depth);
        }
        var all = top is null || options.Type is not null || options.Filter is not null;
        var deepest = (top?.Depth ?? 0) + (options.Depth ?? (all ? int.MaxValue / 2 : 1));
        return [.. items
            .Where(item => item.Depth <= deepest && Contains(item.Node.Type, options.Type) && Contains(item.Node.Name, options.Filter))
            .Select(Row)];
    }

    public SnapshotNodeDetails Describe(SnapshotTreeItem item, List<SnapshotNodeReference>? matches, SnapshotNodeHistory? history)
    {
        List<SnapshotNodeReference> parents = [.. Parents(item).Select(parent => Reference(parent.Node)).Reverse()];
        return new(Id(item.Node.Id), Kind, item.Node.Type, NullIfEmpty(item.Node.Name),
            _visuals ? item.Node.VisualAddress : item.Node.ObjectAddress, parents, matches, Readable(item.Node.Properties), history);
    }

    public List<SnapshotNodeReference> References(IEnumerable<ulong> ids) =>
        [.. ids.Select(id => _byId.GetValueOrDefault(id)?.Node).OfType<SnapshotNode>().Select(Reference)];

    internal static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    internal static SnapshotNodeReference Reference(SnapshotNode node) => new(Id(node.Id), node.Type, NullIfEmpty(node.Name));

    /// <summary>An element without a fixed size has no number for its width and height. In XAML that is called Auto.</summary>
    internal static Dictionary<string, JsonElement> Readable(Dictionary<string, JsonElement>? properties)
    {
        var readable = new Dictionary<string, JsonElement>(properties ?? []);
        foreach (var name in new[] { "width", "height" })
        {
            if (readable.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("error", out _))
            {
                readable[name] = JsonSerializer.SerializeToElement("Auto", ProfilerResultContext.Default.String);
            }
        }
        return readable;
    }

    /// <summary>The nodes around a node, from the inside out.</summary>
    private IEnumerable<SnapshotTreeItem> Parents(SnapshotTreeItem item)
    {
        for (var parent = item.Node.ParentId; parent is { } id && _byId.TryGetValue(id, out var next); parent = next.Node.ParentId)
        {
            yield return next;
        }
    }

    private ProfilerRow Row(SnapshotTreeItem item)
    {
        var node = item.Node;
        var text = Text(node, "text");
        var hidden = Text(node, "visibility") == "Collapsed" || Property(node, "isVisible") is { ValueKind: JsonValueKind.False };
        return new TreeNodeRow(Id(node.Id), Kind, item.Depth, node.ParentId is { } parent ? Id(parent) : null, node.Type,
            NullIfEmpty(node.Name), text is { Length: > TextLength } ? text[..(TextLength - 3)] + "..." : NullIfEmpty(text), hidden ? true : null,
            _visuals ? Size(node, 0) : Number(Property(node, "actualWidth")),
            _visuals ? Size(node, 1) : Number(Property(node, "actualHeight")), item.ChildIds.Length);
    }

    private static bool Contains(string? text, string? part) =>
        part is null || text?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static JsonElement? Property(SnapshotNode node, string name) =>
        node.Properties is { } properties && properties.TryGetValue(name, out var value) ? value : null;

    private static string? Text(SnapshotNode node, string name) =>
        Property(node, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? Size(SnapshotNode node, int index) =>
        Property(node, "size") is { ValueKind: JsonValueKind.Array } size && size.GetArrayLength() > index ? Number(size[index]) : null;

    private static double? Number(JsonElement? value) => value is { ValueKind: JsonValueKind.Number } number ? number.GetDouble() : null;
}
