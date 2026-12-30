// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Spectre.Console;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Commands;

// The views of `perf analyze` about composition objects, textures, and storyboards.
internal sealed partial class PerfCommand
{
    private static void PrintGraphics(IAnsiConsole console, ProfilerResult result, string directory)
    {
        if (result.Storyboard is { } storyboard)
        {
            PrintStoryboard(console, result, storyboard);
            return;
        }
        if (result.Animations is { } animations)
        {
            PrintAnimations(console, result, animations, directory);
            return;
        }
        switch (result.Rows.FirstOrDefault())
        {
            case CompositionCountRow:
                PrintCompositionCounts(console, result);
                break;
            case CompositionObjectRow:
                PrintCompositionObjects(console, result);
                break;
            case TextureRow:
                PrintTextures(console, result);
                break;
            case SurfaceCountRow:
                PrintSurfaceCounts(console, result, directory);
                break;
            case TextureUseRow:
                PrintTextureUses(console, result);
                break;
        }
    }

    private static void PrintCompositionCounts(IAnsiConsole console, ProfilerResult result)
    {
        var types = result.Rows.OfType<CompositionCountRow>().ToLookup(row => row.Released is null);
        if (types[true].Any())
        {
            WriteColumns(console, $"{"Created by WinUI",-46}", $"{"created",10}");
            foreach (var row in types[true])
            {
                console.WriteLine(Inv($"  {Cell(row.Type, 44)}{row.Created,10:N0}"));
            }
        }
        if (types[true].Any() && types[false].Any())
        {
            console.WriteLine();
        }
        if (types[false].Any())
        {
            WriteColumns(console, $"{"DirectComposition's objects",-46}", $"{"created",10}{"released",10}");
            foreach (var row in types[false])
            {
                console.WriteLine(Inv($"  {Cell(NativeType(row.NativeType) + (row.Type is null ? "" : ", likely " + row.Type), 44)}{row.Created,10:N0}{row.Released,10:N0}"));
            }
        }
    }

    private static void PrintCompositionObjects(IAnsiConsole console, ProfilerResult result)
    {
        WriteColumns(console, $"{"Composition objects",-42}", $"{"created ms",12}{"released ms",13}{"thread",9}");
        foreach (var row in result.Rows.OfType<CompositionObjectRow>())
        {
            console.WriteLine($"  {row.Id,-8}{Cell(row.Type ?? NativeType(row.NativeType), 32)}{Ms(row.CreatedMs, 12)}{Ms(row.ReleasedMs, 13)}{row.ThreadId,9}".TrimEnd());
        }
    }

    private static string NativeType(long? type) => type is { } number ? Inv($"type {number}") : "type not recorded";

    private static void PrintTextures(IAnsiConsole console, ProfilerResult result)
    {
        var rows = result.Rows.OfType<TextureRow>().ToList();
        // Most IDs are short, but one can be an address.
        var width = Math.Max(8, rows.Max(row => row.Id!.Length) + 2);
        WriteColumns(console, "Textures".PadRight(width + 2), $"{"size",-14}{"format",-20}{"KB",9}{"elements",10}{"surfaces",10}");
        foreach (var row in rows)
        {
            console.WriteLine(Inv($"  {row.Id!.PadRight(width)}{Size(row.Width, row.Height),-14}{Cell(row.Format, 20)}{Kilobytes(row.Bytes),9}{row.ElementCount,10:N0}{row.SurfaceCount,10:N0}"));
            var elements = row.Elements.Take(3)
                .Select(element => Element(element) + (element.Surfaces > 1 ? Inv($" x{element.Surfaces:N0}") : "")).ToList();
            if (elements.Count > 0)
            {
                console.Profile.Out.Writer.WriteLine("    " + string.Join(", ", elements) +
                    (row.ElementCount > elements.Count ? Inv($" and {row.ElementCount - elements.Count:N0} more") : ""));
            }
        }
    }

    private static void PrintSurfaceCounts(IAnsiConsole console, ProfilerResult result, string directory)
    {
        var rows = result.Rows.OfType<SurfaceCountRow>().ToList();
        WriteColumns(console, $"{"Elements",-46}", $"{"surfaces",10}  {"for its",-8}{"latest size",13}");
        foreach (var row in rows)
        {
            console.WriteLine(Inv($"  {Cell(Element(row.Element), 44)}{row.Surfaces,10:N0}  {row.Role,-8}{Size(row.Width, row.Height),13}"));
        }
        if (rows[0].Element is { } most)
        {
            WriteNext(console, directory, "--view", "textures", "--family", "surfaces", "--element", most.Id);
        }
    }

    private static void PrintTextureUses(IAnsiConsole console, ProfilerResult result)
    {
        var rows = result.Rows.OfType<TextureUseRow>().ToList();
        var width = rows.Max(row => row.Id!.Length);
        WriteColumns(console, "", $"{"from ms",12}{"to ms",12}  {rows[0].Kind!.PadRight(width)}{"size",13}  element");
        foreach (var row in rows)
        {
            console.Profile.Out.Writer.WriteLine($"{Ms(row.FromMs, 12)}{Ms(row.ToMs, 12)}  {row.Id!.PadRight(width)}{Size(row.Width, row.Height),13}  " +
                $"{Element(row.Element)}, {row.Role}{(row.EndReason is null ? "" : $", until {row.EndReason}")}");
        }
    }

    private static void PrintAnimations(IAnsiConsole console, ProfilerResult result, AnimationsSummary animations, string directory)
    {
        console.WriteLine(Inv($"{animations.Running:N0} of {animations.Storyboards:N0} storyboards still ran when the recording ended."));
        if (animations.DeletedWhileRunning > 0)
        {
            console.WriteLine(Inv($"The app deleted {animations.DeletedWhileRunning:N0} more while they ran, for example because it closed."));
        }
        if (result.Rows.Count == 0)
        {
            return;
        }
        console.WriteLine();
        WriteColumns(console, $"{"Running storyboards",-38}", $"{"from ms",12}{"for ms",12}{"animations",12}");
        foreach (var row in result.Rows.OfType<StoryboardRow>())
        {
            string?[] notes =
            [
                row.Independent == true ? "independent" : null,
                row.Unconfirmed == true ? "last seen at " + Ms(row.LastSeenMs, 0) + " ms" : null,
            ];
            console.Profile.Out.Writer.WriteLine($"  {row.Id,-8}{Cell(row.Name ?? "no name", 28)}{Ms(row.FromMs, 12)}{Ms(row.DurationMs, 12)}{row.AnimationCount,12}  {string.Join(", ", notes.OfType<string>())}".TrimEnd());
        }
        WriteNext(console, directory, "--view", "animations", "--id", result.Rows[0].Id!);
    }

    private static void PrintStoryboard(IAnsiConsole console, ProfilerResult result, StoryboardRow storyboard)
    {
        console.WriteLine($"Storyboard {storyboard.Id}{(storyboard.Name is { Length: > 0 } name ? ", " + name : "")}: " +
            (storyboard.Running
                ? $"ran for {Ms(storyboard.DurationMs, 0)} ms, up to the end of the recording"
                : "no longer ran when the recording ended"));
        foreach (var animation in storyboard.Animations ?? [])
        {
            var target = string.Join('.', new[] { animation.Target, animation.Property }.Where(part => part is { Length: > 0 }));
            console.Profile.Out.Writer.WriteLine($"  {animation.Id,-8}{Named("animation", animation.Name)}{(target.Length > 0 ? " of " + target : "")}");
        }
        console.WriteLine();
        WriteColumns(console, "", $"{"time ms",12}  event");
        foreach (var row in result.Rows.OfType<StoryboardEventRow>())
        {
            console.WriteLine($"{Ms(row.TimeMs, 12)}  {row.Event}{(row.State is null ? "" : $" ({row.State})")}");
        }
    }

    private static string Element(ElementReference? element)
    {
        if (element is null)
        {
            return "element not recorded";
        }
        var type = element.Type?[(element.Type.LastIndexOf('.') + 1)..];
        // WinUI's templates often name an element after its type.
        return $"{Named(type, element.Name == type ? null : element.Name)} ({element.Id})";
    }

    private static string Size(int? width, int? height) => width is null || height is null ? "" : Inv($"{width} x {height}");

    private static string Kilobytes(long? bytes) => bytes is { } known ? (known / 1024d).ToString("N0", CultureInfo.InvariantCulture) : "";
}
