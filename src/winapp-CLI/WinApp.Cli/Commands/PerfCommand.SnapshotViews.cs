// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// The views of `perf analyze` about snapshots.
internal sealed partial class PerfCommand
{
    private static void PrintSnapshotView(ParseResult parse, IAnsiConsole console, string path, ProfilerResult result)
    {
        if (result.Snapshot is { } snapshot)
        {
            WriteLine(console, (snapshot.Id is { } id ? $"Snapshot {id} ({snapshot.Name})" : "Snapshot " + snapshot.File) +
                (snapshot.TimeMs is { } time ? Inv($" at {time:N0} ms") : "") +
                (snapshot.Nodes is { } nodes ? ": " + Count(nodes, snapshot.Family == "xaml" ? "element" : "visual") : "") +
                (snapshot.Textures is { } textures ? ": " + Textures(textures, snapshot.TextureBytes, snapshot.TexturesWithoutSize) : ""));
        }
        if (result.Node is { } node)
        {
            PrintNode(console, path, node);
        }
        console.WriteLine();
        switch (result.View)
        {
            case "snapshots" when result.Rows.Count > 0:
                PrintSnapshots(console, result);
                // The newest one is last, which is also what --view tree shows without --id. Files without a note have no time.
                var readable = result.Rows.OfType<SnapshotRow>().Where(row => row.Error is null).OrderBy(row => row.TimeMs is not null).ToArray();
                if (readable is [.., var newest])
                {
                    WriteNext(console, path, "--view", "tree", "--id", newest.Id!);
                }
                if (readable is [.., { TimeMs: not null } earlier, var later])
                {
                    WriteCommandLine(console, "Compare the last two", ["perf", "compare", earlier.File, later.File]);
                }
                break;
            case "snapshots" when result.Total == 0:
                console.WriteLine("This recording has no snapshots.");
                if (result.StillRecording == true)
                {
                    WriteCommandLine(console, "Take one", ["perf", "snapshot", result.CaptureId!]);
                }
                break;
            case "tree" when result.Rows.Count > 0:
                PrintTree(console, result, filtered: parse.GetResult("--type") is not null || parse.GetResult("--filter") is not null);
                break;
            case "tree" when result.Total == 0:
                console.WriteLine("Nothing in this snapshot matches.");
                break;
            case "tree-resources" when result.Rows.Count > 0:
                PrintResourceCounts(console, result);
                // A WinUI version that names its composition objects also tells which elements use a texture.
                if (result.Rows[0] is SnapshotTextureRow && result.Rows.OfType<SnapshotCompositionRow>().Any(row => row.Type is not null))
                {
                    // Only the snapshots of a recording have textures, so a snapshot's file is in the recording's snapshots folder.
                    var directory = File.Exists(path) ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path)))! : path;
                    WriteCommandLine(console, "What the textures are for", ["perf", "analyze", directory, "--view", "textures"]);
                }
                break;
        }
        if (result.Rows.Count > 0)
        {
            console.WriteLine();
        }
        foreach (var limitation in result.Limitations)
        {
            console.MarkupLineInterpolated($"[dim]{limitation}[/]");
        }
        console.MarkupLineInterpolated($"[dim]Returned {result.Returned}/{result.Total}[/]");
        WriteNextPage(parse, console, path, result.NextOffset);
    }

    private static void PrintSnapshots(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"Snapshots",-37}", $"{"at ms",12}{"elements",10}{"visuals",9}");
        foreach (var row in result.Rows.OfType<SnapshotRow>())
        {
            console.WriteLine($"  {row.Id,-6}{Cell(row.Name, 29)}" + (row.Error is null
                ? Inv($"{(row.TimeMs is { } time ? time.ToString("N0", CultureInfo.InvariantCulture) : "not noted"),12}{row.Elements,10:N0}{row.Visuals,9:N0}")
                : "  " + row.Error));
        }
    }

    private static void PrintTree(IAnsiConsole console, ProfilerResult result, bool filtered)
    {
        WriteColumns(console, $"{"ID",-8}", result.Snapshot!.Family == "xaml" ? "Element" : "Visual");
        var rows = result.Rows.OfType<TreeNodeRow>().ToList();
        // One node's parents are named above, so its part of the tree begins at the left.
        var first = result.Node?.Parents.Count ?? 0;
        foreach (var row in rows)
        {
            // Trees can be more than 40 levels deep, so the deeper ones get less room.
            var level = filtered ? 0 : Math.Max(0, row.Depth - first);
            var indent = new string(' ', level + Math.Min(level, 12));
            WriteLine(console, $"{row.Id,-8}{indent}{Named(ShortType(row.Type), row.Name)}" +
                (row.Text is { } text ? $" \"{text}\"" : "") +
                (row is { Width: { } width, Height: { } height } ? Inv($"  {width:0.#} x {height:0.#}") : "") +
                (row.Hidden == true ? "  hidden" : ""));
        }
        if (rows.Exists(row => row.Type == "Microsoft.UI.Xaml.IUIElementOverrides"))
        {
            console.MarkupLineInterpolated($"[dim]IUIElementOverrides stands for a type that the app defines itself.[/]");
        }
    }

    private static void PrintNode(IAnsiConsole console, string path, SnapshotNodeDetails node)
    {
        console.WriteLine();
        WriteLine(console, $"{Named(ShortType(node.Type), node.Name)}, {node.Kind} {node.Id}");
        WriteLine(console, "  Inside      " + (node.Parents.Count == 0 ? "nothing: it is the top" : string.Join(" > ", node.Parents.Select(Reference))));
        WriteLine(console, (node.Kind == "element" ? "  Visuals     " : "  Element     ") + node.Matches switch
        {
            null => "not available in this WinUI version",
            [] => "none of its own",
            var matches => string.Join(", ", matches.Select(Reference)),
        });
        WriteSection(console, "Properties");
        foreach (var (name, value) in node.Properties)
        {
            WriteLine(console, $"  {name,-24}{PropertyValue(value)}");
        }
        if (node.History is { } history)
        {
            WriteSection(console, "Events in the recording");
            foreach (var item in history.First)
            {
                console.WriteLine($"  {item.TimeMs.ToString("N3", CultureInfo.InvariantCulture),12}{item.ThreadId,8}  {item.Event}");
            }
            console.WriteLine(Inv($"{history.First.Count:N0} of {history.Events:N0} events"));
            WriteCommandLine(console, "All", ["perf", "analyze", path, "--view", "objects", "--id", history.Object]);
        }
        WriteSection(console, node.Kind == "element" ? "Elements inside it" : "Visuals inside it");

        static string Reference(SnapshotNodeReference reference) => $"{Named(ShortType(reference.Type), reference.Name)} ({reference.Id})";
    }

    private static string Textures(int count, long? bytes, int? withoutSize) => Count(count, "texture") +
        (bytes is null ? "" : $", {(withoutSize > 0 ? "at least " : "")}{Kilobytes(bytes)} KB");

    private static void PrintResourceCounts(IAnsiConsole console, ProfilerResult result)
    {
        if (result.Rows.OfType<SnapshotTextureRow>().ToList() is { Count: > 0 } textures)
        {
            WriteColumns(console, $"{"Textures",-10}", $"{"size",-14}{"format",-20}{"KB",10}");
            foreach (var row in textures)
            {
                console.WriteLine($"  {row.Id,-8}{Size(row.Width, row.Height),-14}{Cell(row.Format, 20)}{Kilobytes(row.Bytes),10}".TrimEnd());
            }
        }
        if (result.Rows.OfType<SnapshotCompositionRow>().ToList() is { Count: > 0 } composition)
        {
            WriteColumns(console, $"{"Composition objects",-44}", $"{"in use",10}");
            foreach (var row in composition)
            {
                console.WriteLine(Inv($"  {Cell(row.Type ?? NativeType(row.NativeType), 42)}{row.Count,10:N0}"));
            }
        }
        if (result.Rows.OfType<ResourceCountRow>().ToList() is { Count: > 0 } resources)
        {
            WriteColumns(console, $"{"Objects WinUI has made",-44}", $"{"created",10}{"deleted",10}{"in use",10}");
            foreach (var row in resources)
            {
                console.WriteLine(Inv($"  {Cell(row.Name, 42)}{row.Created,10:N0}{row.Destroyed,10:N0}{row.Live,10:N0}"));
            }
        }
        if (result.Rows.OfType<AllocatorRow>().ToList() is { Count: > 0 } allocator)
        {
            WriteColumns(console, $"{"WinUI's own memory",-44}", $"{"",10}");
            foreach (var row in allocator)
            {
                console.WriteLine(Inv($"  {Cell(row.Name, 42)}{row.Value,16:N0} {(row.Unit == "bytes" ? "bytes" : "")}").TrimEnd());
            }
        }
    }

    private static string ShortType(string? type) => type is null ? "type not recorded" : type[(type.LastIndexOf('.') + 1)..];

    private static string PropertyValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "none",
        JsonValueKind.String => value.GetString() is { Length: > 0 } text ? text : "\"\"",
        JsonValueKind.Number => value.GetDouble().ToString("0.##", CultureInfo.InvariantCulture),
        JsonValueKind.True => "yes",
        JsonValueKind.False => "no",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(PropertyValue)),
        _ when value.TryGetProperty("error", out _) => "not available",
        _ => string.Join(", ", value.EnumerateObject().Select(part =>
            part.Name == "type" ? ShortType(part.Value.GetString()) : $"{part.Name} {PropertyValue(part.Value)}")),
    };
}
