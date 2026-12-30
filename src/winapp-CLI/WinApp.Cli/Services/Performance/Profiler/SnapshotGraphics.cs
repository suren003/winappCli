// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// The textures and composition objects that an app had when a snapshot was taken. The recording around the snapshot tells them.
/// </summary>
internal static partial class SnapshotGraphics
{
    /// <summary>How many textures a comparison lists.</summary>
    private const int MaximumDifferences = 20;

    private const string Available = "available";
    private const string Unnamed = "Native resource type ";

    /// <param name="files">One snapshot, or two of the same recording.</param>
    /// <returns>Also what WinUI counts in the app, or why the recording can't tell what the app had.</returns>
    public static async Task<(SnapshotResourcesAnswer? Answer, string? Missing)> AskAsync(ProfilerTool tool, ProfilerSessions sessions,
        ProfilerInstallation profiler, string[] files, bool json, CancellationToken token)
    {
        const string What = "Which textures and composition objects the app had ";
        try
        {
            if (SnapshotFiles.RecordingOf(files) is not { } capture)
            {
                return (null, What + "is only known for snapshots of " + (files.Length > 1 ? "the same recording." : "a recording."));
            }
            if (capture is { Finalized: false, State: "recording" })
            {
                return (null, What + "is known when the recording has ended.");
            }
            await using var session = await sessions.OpenAsync(capture, withFrameIds: false, json, token);
            var output = await tool.ExecuteAsync(profiler,
                ["snapshot", "resources", .. files, "--session", session.SessionPath, "--json"], json, null, token);
            return output.ExitCode == 0
                ? (ProfilerSession.Parse(output.StandardOutput, SnapshotAnswersContext.Default.SnapshotResourcesAnswer), null)
                : throw ProfilerTool.Failure(profiler, output);
        }
        catch (Exception ex) when (ex is ProfilerException or InvalidDataException or InvalidOperationException or IOException
            or UnauthorizedAccessException or JsonException)
        {
            // Everything else about the snapshots can still be shown.
            return (null, What + "isn't known. " + ex.Message);
        }
    }

    /// <summary>What the app had at one snapshot: the largest textures first, then the composition objects of each type.</summary>
    public static IEnumerable<ProfilerRow> Rows(SnapshotResourcesAnswer answer) =>
    [
        .. (answer.Textures?.Rows ?? [])
            .OrderByDescending(texture => texture.AfterBytes).ThenByDescending(Area).ThenBy(texture => texture.Id)
            .Select(texture => new SnapshotTextureRow(Id(texture), texture.Width, texture.Height, texture.Format, (long?)texture.AfterBytes)),
        .. (answer.Composition?.Rows ?? []).Where(type => type.After > 0).OrderByDescending(type => type.After)
            .Select(type => new SnapshotCompositionRow(Name(type), NativeType(type), type.After!.Value)),
    ];

    public static SnapshotSummary Summarize(SnapshotSummary summary, SnapshotTextures? textures) =>
        textures is { AfterStatus: Available, Rows: { } rows }
            ? summary with
            {
                Textures = rows.Length,
                TextureBytes = (long?)textures.AfterBytes,
                TexturesWithoutSize = rows.Count(texture => texture.AfterBytes is null),
            }
            : summary;

    /// <summary>Null when the textures of one of the two snapshots aren't known.</summary>
    public static TextureDifferences? Differences(SnapshotTextures? textures)
    {
        if (textures is not { BeforeStatus: Available, AfterStatus: Available, Rows: { } rows })
        {
            return null;
        }
        int Count(string change) => rows.Count(texture => texture.Change == change);
        var (added, removed) = (Count("added"), Count("removed"));
        return new(rows.Length - added, rows.Length - removed, (long?)textures.BeforeBytes, (long?)textures.AfterBytes, added, removed,
            Count("changed"),
            [.. rows.Where(texture => texture.Change != "unchanged")
                .OrderByDescending(texture => Math.Abs((texture.AfterBytes ?? 0) - (texture.BeforeBytes ?? 0)))
                .ThenByDescending(Area).ThenBy(texture => texture.Id).Take(MaximumDifferences)
                .Select(texture => new TextureDifference(Id(texture), texture.Change!, texture.Width, texture.Height, texture.Format,
                    (long?)texture.BeforeBytes, (long?)texture.AfterBytes))]);
    }

    /// <summary>The types whose number changed; null when the numbers at one of the two snapshots aren't known.</summary>
    public static List<CompositionDifference>? Differences(SnapshotComposition? composition) =>
        composition is { BeforeStatus: Available, AfterStatus: Available, Rows: { } rows }
            ? [.. rows.Where(type => type.Before != type.After).OrderByDescending(type => Math.Abs(type.After!.Value - type.Before!.Value))
                .Select(type => new CompositionDifference(Name(type), NativeType(type), type.Before!.Value, type.After!.Value))]
            : null;

    /// <summary>Why something isn't known, and what can be missing. Both parts can say the same, for example that events were lost.</summary>
    public static IEnumerable<string> Notes(SnapshotResourcesAnswer answer) => new[]
    {
        answer.Textures is { } textures
            ? Note(textures.BeforeStatus, textures.AfterStatus, textures.Note, "This recording has no events about textures. Record again with this version of winapp.")
            : null,
        answer.Composition is { } composition
            ? Note(composition.BeforeStatus, composition.AfterStatus, composition.Note, "Only recordings made as administrator have composition objects.")
            : null,
    }.OfType<string>().SelectMany(note => note.StartsWith("Before: ", StringComparison.Ordinal) ? [note] : Sentences().Split(note)).Distinct()
        .Concat(answer.Composition?.Rows is { Length: > 0 } types && Array.TrueForAll(types, type => Name(type) is null)
            ? ["DirectComposition only numbers its types. WinUI versions newer than Windows App SDK 2.7.2 tell their names."]
            : []);

    /// <summary>The profiler's note, in winapp's own words where it says how to record.</summary>
    private static string? Note(string? before, string? after, string? note, string noEvents) =>
        before == "noEvents" || after == "noEvents" ? noEvents
        : after == "differentProcess" ? "The snapshot and the recording are from different runs of the app."
        : note?.Replace("No texture's size is known. Sizes come from the allocation events of Microsoft-Windows-DxgKrnl.",
            TexturesView.NoMemory, StringComparison.Ordinal);

    [GeneratedRegex(@"(?<=\.) ")]
    private static partial Regex Sentences();

    private static string Id(SnapshotTexture texture) => "t" + texture.Id.ToString(CultureInfo.InvariantCulture);

    private static long? Area(SnapshotTexture texture) => (long?)texture.Width * texture.Height;

    private static string? Name(SnapshotCompositionCount type) => type.ResourceName.StartsWith(Unnamed, StringComparison.Ordinal)
        ? null
        : type.ResourceName[(type.ResourceName.LastIndexOf('.') + 1)..];

    private static long? NativeType(SnapshotCompositionCount type) => type.NativeTypes is [var only] ? only : null;
}
