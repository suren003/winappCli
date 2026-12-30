// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinApp.Cli.Services;

namespace WinApp.Cli.Tests;

/// <summary>
/// What WinUI Profiler's snapshot commands print for a small window: a Grid with a Button and a ListView. The shape, the
/// field names and the kinds of values are those of real answers.
/// </summary>
internal static class FakeSnapshots
{
    /// <summary>The content of a file that <see cref="List"/> can't read.</summary>
    public const string Damaged = "damaged";

    private const string Header = """
        { "schemaVersion": 4, "captureId": "0a185cf9-1783-47c3-a0fd-9d2d67589e6f", "processId": 4242, "creationTimeFileTime": 134430949235066452,
          "qpcFrequency": 1000, "startQpc": 10, "endQpc": 14, "roots": [ { "id": 1, "threadId": 7, "startQpc": 11, "endQpc": 13 } ], "limitations": [] }
        """;

    /// <summary>The line that <c>snapshot capture</c> prints when a file is complete.</summary>
    public static string Saved(string path, long startQpc = 5000) => $$"""
        {"type":"snapshot","data":{"path":{{JsonSerializer.Serialize(path)}},"captureId":"0a185cf9","roots":1,"xamlNodes":5,"compositionNodes":3,"correlations":1,"sessionPath":null,"startQpc":{{startQpc}},"endQpc":{{startQpc + 40}} } }
        """;

    public static string Summary(string state, int exitCode, string? error = null) => $$"""
        {"type":"summary","data":{"state":"{{state}}","exitCode":{{exitCode}},"error":{{(error is null ? "null" : JsonSerializer.Serialize(error))}},"targetTerminated":false } }
        """;

    /// <summary>Lists the files that are really there. It ends with an error when one of them is damaged, like the profiler.</summary>
    public static ProcessRunResult List(string[] arguments)
    {
        var files = Directory.GetFiles(arguments[2], "*.json");
        var damaged = files.Where(file => File.ReadAllText(file) == Damaged).ToHashSet();
        var items = files.Select(file => damaged.Contains(file)
            ? $$"""{ "path": {{JsonSerializer.Serialize(file)}}, "snapshot": null, "xamlNodes": null, "compositionNodes": null, "error": "Expected JSON." }"""
            : $$"""{ "path": {{JsonSerializer.Serialize(file)}}, "snapshot": {{Header}}, "xamlNodes": 5, "compositionNodes": 3, "error": null }""");
        return new(damaged.Count == 0 ? 0 : 3, $$"""{ "schemaVersion": 1, "command": "snapshot list", "snapshots": [ {{string.Join(',', items)}} ] }""", "");
    }

    /// <param name="linked">Whether WinUI said which visuals belong to which elements. The tops of the window and the popup are always known.</param>
    public static string Tree(string family, bool linked = false, bool popup = false) => family == "xaml"
        ? Tree(family, [
            Node(1, null, 0, "Microsoft.UI.Xaml.Controls.Grid", "", "\"actualWidth\": 800, \"actualHeight\": 600", [2, 4], [1]),
            Node(2, 1, 1, "Microsoft.UI.Xaml.Controls.Button", "RunScroll", """
                "opacity": 1, "visibility": "Visible", "renderTransform": { "type": "Microsoft.UI.Xaml.Media.TranslateTransform", "x": 0, "y": -4.5 },
                "actualWidth": 159.4, "actualHeight": 32, "width": { "error": "non-finite native value" }, "height": 32
                """, [3], linked ? [2] : []),
            Node(3, 2, 2, "Microsoft.UI.Xaml.Controls.TextBlock", "", "\"text\": \"Run scrolling scenario\", \"actualWidth\": 134.9, \"actualHeight\": 18.6", [], []),
            Node(4, 1, 1, "Microsoft.UI.Xaml.Controls.ListView", "Quotes", "\"actualWidth\": 800, \"actualHeight\": 500", [5], linked ? [3] : []),
            Node(5, 4, 2, "Microsoft.UI.Xaml.Controls.ListViewItem", "", "\"visibility\": \"Collapsed\", \"actualWidth\": 0, \"actualHeight\": 0", [], []),
            .. popup ? [Node(6, null, 0, "Microsoft.UI.Xaml.Controls.Border", "", "\"actualWidth\": 200, \"actualHeight\": 40", [], [4])] : Array.Empty<string>()])
        : Tree(family, [
            Node(1, null, 0, "Microsoft.UI.Composition.ContainerVisual", "", "\"size\": [800, 600], \"isVisible\": true", [2, 3], [1]),
            Node(2, 1, 1, "Microsoft.UI.Composition.SpriteVisual", "", "\"size\": [159.4, 32], \"isVisible\": true", [], linked ? [2] : []),
            Node(3, 1, 1, "Microsoft.UI.Composition.ContainerVisual", "", "\"size\": [800, 500], \"isVisible\": false", [], linked ? [4] : []),
            .. popup ? [Node(4, null, 0, "Microsoft.UI.Composition.ContainerVisual", "", "\"size\": [200, 40], \"isVisible\": true", [], [6])] : Array.Empty<string>()]);

    /// <summary>The answer of a WinUI version that has no counters.</summary>
    public const string NoCounts = """
        { "schemaVersion": 1, "command": "snapshot resources", "resources": { "beforeStatus": "unavailable", "afterStatus": "unavailable", "afterHResult": -2147467262,
          "rows": [
            { "metric": "AllocCount", "resourceIndex": null, "isBytes": false, "before": null, "after": null, "resourceName": null, "isTracked": true, "delta": null },
            { "metric": "AllocSize", "resourceIndex": null, "isBytes": true, "before": null, "after": null, "resourceName": null, "isTracked": true, "delta": null } ],
          "beforeNote": null, "afterNote": null } }
        """;

    /// <summary>The answer of a WinUI version that counts what it creates.</summary>
    public const string Counts = """
        { "schemaVersion": 1, "command": "snapshot resources", "resources": { "beforeStatus": "unavailable", "afterStatus": "available", "afterHResult": 0,
          "rows": [
            { "metric": "AllocSize", "resourceIndex": null, "isBytes": true, "before": null, "after": 1048576, "resourceName": null, "isTracked": true, "delta": null },
            { "metric": "TotalCreated", "resourceIndex": 3, "isBytes": false, "before": null, "after": 120, "resourceName": "WinUI.D2DBrush", "isTracked": true, "delta": null },
            { "metric": "TotalDestroyed", "resourceIndex": 3, "isBytes": false, "before": null, "after": 0, "resourceName": "WinUI.D2DBrush", "isTracked": false, "delta": null },
            { "metric": "LiveCount", "resourceIndex": 3, "isBytes": false, "before": null, "after": 0, "resourceName": "WinUI.D2DBrush", "isTracked": false, "delta": null },
            { "metric": "TotalCreated", "resourceIndex": 17, "isBytes": false, "before": null, "after": 9, "resourceName": "WinUI.DCompSurfaceWrapper", "isTracked": true, "delta": null },
            { "metric": "TotalDestroyed", "resourceIndex": 17, "isBytes": false, "before": null, "after": 7, "resourceName": "WinUI.DCompSurfaceWrapper", "isTracked": true, "delta": null },
            { "metric": "LiveCount", "resourceIndex": 17, "isBytes": false, "before": null, "after": 2, "resourceName": "WinUI.DCompSurfaceWrapper", "isTracked": true, "delta": null } ],
          "beforeNote": null, "afterNote": null } }
        """;

    /// <summary>What the recording of a snapshot tells: three textures, one of them with an unknown size, and two types of objects.</summary>
    public static readonly string Graphics = AddToCounts("""
        "textures": { "beforeStatus": null, "afterStatus": "available", "note": "The size of 1 of 3 textures isn't known.", "beforeBytes": null, "afterBytes": 9179136, "rows": [
            { "id": 33, "kind": "Texture2D", "handle": "0x1", "format": "B8G8R8A8_UNORM", "width": 256, "height": 80, "beforeBytes": null, "afterBytes": null, "change": null },
            { "id": 91, "kind": "Texture2D", "handle": "0x2", "format": "A8_UNORM", "width": 32, "height": 32, "beforeBytes": null, "afterBytes": 4096, "change": null },
            { "id": 380, "kind": "Texture2D", "handle": "0x3", "format": "B8G8R8A8_UNORM", "width": 2048, "height": 1120, "beforeBytes": null, "afterBytes": 9175040, "change": null } ] },
        "composition": { "beforeStatus": null, "afterStatus": "available", "note": null, "rows": [
            { "resourceName": "Native resource type 125", "nativeTypes": [125], "before": null, "after": 6, "delta": null },
            { "resourceName": "Composition.ContainerVisual", "nativeTypes": [180], "before": null, "after": 207, "delta": null } ] }
        """);

    /// <summary>The same for a recording without administrator rights, which has no sizes and no composition objects.</summary>
    public static readonly string GraphicsWithoutAdministrator = AddToCounts("""
        "textures": { "beforeStatus": null, "afterStatus": "available", "note": "No texture's size is known. Sizes come from the allocation events of Microsoft-Windows-DxgKrnl.", "beforeBytes": null, "afterBytes": null, "rows": [
            { "id": 33, "kind": "Texture2D", "handle": "0x1", "format": "B8G8R8A8_UNORM", "width": 256, "height": 80, "beforeBytes": null, "afterBytes": null, "change": null } ] },
        "composition": { "beforeStatus": null, "afterStatus": "noEvents", "note": "The recording has no DirectComposition events of the process up to the snapshot.", "rows": [] }
        """);

    /// <summary>What the recording tells about two snapshots: in between, a large texture was replaced by a smaller one.</summary>
    public static readonly string ChangedGraphics = AddToCounts("""
        "textures": { "beforeStatus": "available", "afterStatus": "available", "note": null, "beforeBytes": 9179136, "afterBytes": 1355776, "rows": [
            { "id": 412, "kind": "Texture2D", "handle": "0x4", "format": "R8G8B8A8_UNORM", "width": 704, "height": 480, "beforeBytes": null, "afterBytes": 1351680, "change": "added" },
            { "id": 91, "kind": "Texture2D", "handle": "0x2", "format": "A8_UNORM", "width": 32, "height": 32, "beforeBytes": 4096, "afterBytes": 4096, "change": "unchanged" },
            { "id": 380, "kind": "Texture2D", "handle": "0x3", "format": "B8G8R8A8_UNORM", "width": 2048, "height": 1120, "beforeBytes": 9175040, "afterBytes": null, "change": "removed" } ] },
        "composition": { "beforeStatus": "available", "afterStatus": "available", "note": null, "rows": [
            { "resourceName": "Composition.ColorBrush", "nativeTypes": [13], "before": 11, "after": 12, "delta": 1 },
            { "resourceName": "Composition.ContainerVisual", "nativeTypes": [180], "before": 207, "after": 207, "delta": 0 } ] }
        """);

    private static string AddToCounts(string graphics) => NoCounts.Replace("\"resources\": {", graphics + ", \"resources\": {", StringComparison.Ordinal);

    /// <summary>
    /// The elements of two snapshots. In between, a text changed, the list lost its first text and got a new item, its last item
    /// went to the front, and a border moved from the button to the list.
    /// </summary>
    /// <param name="resources">The counts of both snapshots; null for a WinUI version that has none.</param>
    public static string Diff(string? resources = null) => Diff(
        """
        Grid#1 (
          Button#2 RunScroll ( TextBlock#3 'Run' Border#4 )
          ListView#5 Quotes ( TextBlock#6 'Old quote' ListViewItem#7 ListViewItem#8 ( TextBlock#9 'A quote' ) ) )
        """,
        """
        Grid#1 (
          Button#2 RunScroll ( TextBlock#3 'Run again' )
          ListView#5 Quotes ( ListViewItem#8 ( TextBlock#9 'A quote' ) ListViewItem#7 ListViewItem#10 New ( TextBlock#11 'New quote' ) Border#4 ) )
        """, resources);

    /// <summary>Two trees of elements, each written as its type, the number of its object, its name, its text and what is inside it.</summary>
    public static string Diff(string before, string after, string? resources = null)
    {
        // The profiler takes two elements with the same object and type for the same one.
        var (old, current) = (Elements(before), Elements(after));
        var nodes = old.Keys.Union(current.Keys)
            .Select(key => $$"""{ "before": {{old.GetValueOrDefault(key, "null")}}, "after": {{current.GetValueOrDefault(key, "null")}} }""");
        return $$"""
            { "schemaVersion": 1, "command": "snapshot diff", "tree": "xaml", "before": {{Header}}, "after": {{Header}}, "nodes": [ {{string.Join(',', nodes)}} ],
              "correlatedTree": "composition", "correlatedNodes": [], "resources": {{resources ?? """{ "beforeStatus": "unavailable", "afterStatus": "unavailable", "rows": [] }"""}} }
            """;
    }

    private static Dictionary<string, string> Elements(string tree)
    {
        Dictionary<string, string> elements = [];
        var inside = new Stack<(string Id, int Count)>([("null", 0)]);
        foreach (Match token in Regex.Matches(tree, @"(?<key>(?<type>\w+)#\d+)( (?<name>\w+\b)(?!#))?( '(?<text>.*?)')?|[()]"))
        {
            if (token.Value == "(")
            {
                inside.Push(($"{elements.Count}", 0));
            }
            else if (token.Value == ")")
            {
                inside.Pop();
            }
            else
            {
                var (parent, index) = inside.Pop();
                inside.Push((parent, index + 1));
                elements.Add(token.Groups["key"].Value, $$"""
                    { "id": {{elements.Count + 1}}, "rootId": 1, "parentId": {{parent}}, "childIndex": {{index}}, "type": "Microsoft.UI.Xaml.Controls.{{token.Groups["type"]}}",
                      "name": "{{token.Groups["name"]}}", "properties": { "opacity": 1, "text": "{{token.Groups["text"]}}", "height": { "error": "non-finite native value" } } }
                    """);
            }
        }
        return elements;
    }

    /// <summary>WinUI made 20 brushes and freed some of its memory between the snapshots.</summary>
    public const string ChangedCounts = """
        { "beforeStatus": "available", "afterStatus": "available", "rows": [
            { "metric": "OutstandingAllocSize", "resourceIndex": null, "isBytes": true, "before": 1048576, "after": 1000000, "resourceName": null, "isTracked": true, "delta": -48576 },
            { "metric": "AllocCount", "resourceIndex": null, "isBytes": false, "before": 50, "after": 50, "resourceName": null, "isTracked": true, "delta": 0 },
            { "metric": "TotalCreated", "resourceIndex": 3, "isBytes": false, "before": 100, "after": 120, "resourceName": "WinUI.D2DBrush", "isTracked": true, "delta": 20 },
            { "metric": "TotalDestroyed", "resourceIndex": 3, "isBytes": false, "before": 0, "after": 0, "resourceName": "WinUI.D2DBrush", "isTracked": false, "delta": 0 },
            { "metric": "LiveCount", "resourceIndex": 3, "isBytes": false, "before": 0, "after": 0, "resourceName": "WinUI.D2DBrush", "isTracked": false, "delta": 0 },
            { "metric": "TotalCreated", "resourceIndex": 17, "isBytes": false, "before": 9, "after": 9, "resourceName": "WinUI.DCompSurfaceWrapper", "isTracked": true, "delta": 0 } ] }
        """;

    private static string Tree(string family, params string[] nodes) => $$"""
        { "schemaVersion": 1, "command": "snapshot tree", "snapshot": {{Header}}, "tree": "{{family}}", "nodes": [ {{string.Join(',', nodes)}} ] }
        """;

    private static string Node(int id, int? parent, int depth, string type, string name, string properties, int[] children, int[] matches) => $$"""
        { "node": { "id": {{id}}, "rootId": 1, "parentId": {{parent?.ToString(CultureInfo.InvariantCulture) ?? "null"}}, "childIndex": 0, "type": "{{type}}", "name": "{{name}}",
            "objectAddress": "0x21c89bc{{id:x4}}", "visualAddress": null, "diagnosticsHandle": "0x21c89bc{{id:x4}}", "properties": { {{properties}} } },
          "depth": {{depth}}, "childIds": [ {{string.Join(',', children)}} ], "matchingIds": [ {{string.Join(',', matches)}} ] }
        """;
}
