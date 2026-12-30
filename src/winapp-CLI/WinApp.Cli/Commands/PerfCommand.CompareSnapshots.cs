// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// What `perf compare` prints for two snapshots.
internal sealed partial class PerfCommand
{
    private static void PrintSnapshotComparison(IAnsiConsole console, CompareResult result, CompareSides<ComparedSnapshot> snapshots)
    {
        var elements = result.Family == "xaml";
        if (result.Node is { } node)
        {
            PrintNodeDifference(console, node);
            WriteSection(console, "Inside it");
        }
        else
        {
            WriteLine(console, Inv($"{(elements ? "Elements" : "Visuals")}: {snapshots.Before.Nodes:N0} before, {snapshots.After.Nodes:N0} after"));
        }
        WriteLine(console, "  " + (Counts(result.Changes!) is { Length: > 0 } counts ? counts : "nothing"));
        console.WriteLine();
        if (result.Rows.OfType<NodeDifferenceRow>().ToList() is { Count: > 0 } rows)
        {
            PrintNodeDifferences(console, rows, elements ? "Element" : "Visual");
            if (result.Node is null)
            {
                var example = rows[0];
                WriteCommandLine(console, "Next", ["perf", "compare", snapshots.Before.File, snapshots.After.File,
                    .. elements ? Array.Empty<string>() : ["--family", "composition"],
                    "--element", (example.AfterId ?? example.BeforeId)!, "--side", example.AfterId is null ? "before" : "after"]);
            }
            console.WriteLine();
        }
        if (result.Textures is { } textures)
        {
            PrintTextureDifferences(console, textures);
        }
        if (result.Composition is { } composition)
        {
            PrintCompositionDifferences(console, composition);
        }
        if (result.Resources is { } resources)
        {
            PrintResourceDifferences(console, resources);
        }
        WriteLimitations(console, result);
    }

    private static string Counts(NodeChangeCounts counts)
    {
        (int Count, string What)[] kinds =
        [
            (counts.Added, "added"), (counts.Removed, "removed"), (counts.Properties, "with other property values"),
            (counts.Moved, "moved"), (counts.Reordered, "reordered"), (counts.Replaced, "replaced"), (counts.Unchanged, "unchanged"),
        ];
        return string.Join(", ", kinds.Where(kind => kind.Count > 0).Select(kind => Inv($"{kind.Count:N0} {kind.What}")));
    }

    private static void PrintNodeDifferences(IAnsiConsole console, List<NodeDifferenceRow> rows, string title)
    {
        WriteColumns(console, $"{"before",-8}{"after",-8}", title);
        var levels = new Dictionary<(string? Before, string? After), int>();
        foreach (var row in rows)
        {
            // Rows leave out what didn't change, so a node's parent is often not on the page.
            var parent = row.Parent;
            var level = parent is not null && levels.TryGetValue((parent.BeforeId, parent.AfterId), out var above) ? above + 1 : 0;
            levels[(row.BeforeId, row.AfterId)] = level;
            var indent = new string(' ', 2 * Math.Min(level, 12));
            var notes = new[]
            {
                level == 0 && parent is not null ? "in " + Reference(parent, row.AfterId is null) : null,
                Changes(row.Changes, row.MovedFrom, row.BeforeIndex, row.AfterIndex) +
                    (row.Inside is { } inside ? Inv($" with {inside:N0} {row.Kind}{(inside == 1 ? "" : "s")} inside it") : ""),
            };
            WriteLine(console, $"{row.BeforeId,-8}{row.AfterId,-8}{indent}{Named(ShortType(row.Type), row.Name)}" +
                (row.Text is { } text ? $" \"{text}\"" : "") + string.Concat(notes.Where(note => !string.IsNullOrEmpty(note)).Select(note => ", " + note)));
            foreach (var property in row.Properties ?? [])
            {
                WriteLine(console, $"{"",18}{indent}{property.Name}: {Values(property)}");
            }
        }
    }

    private static void PrintNodeDifference(IAnsiConsole console, NodeDifference node)
    {
        string[] ids = [.. new[] { node.BeforeId is { } before ? before + " before" : null, node.AfterId is { } after ? after + " after" : null }.OfType<string>()];
        WriteLine(console, $"{Named(ShortType(node.Type), node.Name)}, {node.Kind} {string.Join(" and ", ids)}: " +
            (Changes(node.Changes, node.MovedFrom, node.BeforeIndex, node.AfterIndex) ?? "other property values"));
        WriteLine(console, "  Inside      " + (node.Parents.Count == 0
            ? "nothing: it is the top"
            : string.Join(" > ", node.Parents.Select(parent => Reference(parent, node.AfterId is null)))));
        if (node.Properties.Count == 0)
        {
            return;
        }
        WriteSection(console, "Properties");
        foreach (var property in node.Properties)
        {
            WriteLine(console, $"  {property.Name,-24}{Values(property)}");
        }
    }

    /// <summary>What happened to a node besides its property values; null when only those changed.</summary>
    private static string? Changes(string[] changes, NodeLink? movedFrom, int? before, int? after)
    {
        if (changes.Length == 0)
        {
            return "unchanged";
        }
        string[] all = [.. changes.Select(change => change switch
        {
            "properties" => null,
            "moved" => movedFrom is null ? "moved" : "moved from " + Reference(movedFrom, before: true),
            "reordered" when before != after => Inv($"place {before + 1} -> {after + 1}"),
            _ => change,
        }).OfType<string>()];
        return all.Length == 0 ? null : string.Join(", ", all);
    }

    private static string Reference(NodeLink node, bool before) =>
        $"{Named(ShortType(node.Type), node.Name)} ({(before ? node.BeforeId ?? node.AfterId : node.AfterId ?? node.BeforeId)})";

    private static string Values(PropertyDifference property) => property switch
    {
        { Changed: false, After: { } same } => PropertyValue(same),
        { Before: { } before, After: { } after } => $"{PropertyValue(before)} -> {PropertyValue(after)}",
        { Before: { } before } => PropertyValue(before),
        _ => property.After is { } after ? PropertyValue(after) : "",
    };

    private static void PrintTextureDifferences(IAnsiConsole console, TextureDifferences textures)
    {
        console.WriteLine($"Textures: {Side(textures.Before, textures.BeforeBytes, "before")}, {Side(textures.After, textures.AfterBytes, "after")}");
        (int Count, string What)[] kinds = [(textures.Added, "added"), (textures.Removed, "removed"), (textures.Changed, "changed")];
        var counts = string.Join(", ", kinds.Where(kind => kind.Count > 0).Select(kind => Inv($"{kind.Count:N0} {kind.What}")));
        console.WriteLine("  " + (counts.Length > 0 ? counts : "unchanged"));
        if (textures.Largest.Count > 0)
        {
            console.WriteLine();
            WriteColumns(console, $"{"before KB",10}{"after KB",10}", "  Texture");
            foreach (var texture in textures.Largest)
            {
                string[] what = [texture.Id, Size(texture.Width, texture.Height), texture.Format ?? "", texture.Change];
                console.WriteLine($"{Kilobytes(texture.BeforeBytes),10}{Kilobytes(texture.AfterBytes),10}  {string.Join(", ", what.Where(part => part.Length > 0))}");
            }
            if (textures.Added + textures.Removed + textures.Changed - textures.Largest.Count is > 0 and var smaller)
            {
                console.WriteLine(Inv($"{"",22}and {smaller:N0} smaller"));
            }
        }
        console.WriteLine();

        static string Side(int count, long? bytes, string side) => Inv($"{count:N0} {side}") + (bytes is null ? "" : $" ({Kilobytes(bytes)} KB)");
    }

    private static void PrintCompositionDifferences(IAnsiConsole console, List<CompositionDifference> types)
    {
        if (types.Count == 0)
        {
            console.WriteLine("The number of composition objects didn't change.");
        }
        else
        {
            WriteColumns(console, $"{"Composition objects",-36}", $"{"before",14}{"after",14}{"change",12}");
            foreach (var type in types)
            {
                var change = (type.After - type.Before).ToString("+#,0;-#,0;0", CultureInfo.InvariantCulture);
                console.WriteLine(Inv($"  {Cell(type.Type ?? NativeType(type.NativeType), 34)}{type.Before,14:N0}{type.After,14:N0}{change,12}"));
            }
        }
        console.WriteLine();
    }

    private static void PrintResourceDifferences(IAnsiConsole console, ResourceDifferences resources)
    {
        if (resources.Objects.Count > 0)
        {
            WriteColumns(console, $"{"Objects WinUI made in between",-36}", $"{"created",10}{"deleted",10}{"in use",20}");
            foreach (var item in resources.Objects)
            {
                var live = item.LiveAfter is null ? "" : Inv($"{item.LiveBefore:N0} -> {item.LiveAfter:N0}");
                console.WriteLine(Inv($"  {Cell(item.Name, 34)}{item.Created,10:N0}{item.Destroyed,10:N0}{live,20}"));
            }
        }
        if (resources.Memory.Count > 0)
        {
            WriteColumns(console, $"{"WinUI's own memory",-36}", $"{"before",14}{"after",14}{"change",12}");
            foreach (var item in resources.Memory)
            {
                console.WriteLine(Inv($"  {Cell(item.Name, 34)}{item.Before,14:N0}{item.After,14:N0}{item.Change.ToString("+#,0;-#,0;0", CultureInfo.InvariantCulture),12}"));
            }
        }
        if (resources.Objects.Count + resources.Memory.Count == 0)
        {
            console.WriteLine("WinUI's own counts of objects and memory didn't change.");
        }
        console.WriteLine();
    }
}
