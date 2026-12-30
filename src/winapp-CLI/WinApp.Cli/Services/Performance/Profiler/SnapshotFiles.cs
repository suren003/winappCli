// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <param name="Id">s1, s2, ...: the noted snapshots in the order they were taken, then the files without a note.</param>
/// <param name="Note">Null for a file that somebody copied into the folder.</param>
internal sealed record SnapshotFile(string Id, string Name, string Path, PerfSnapshotNote? Note);

/// <summary>The snapshots in a capture's <c>snapshots</c> folder.</summary>
internal static class SnapshotFiles
{
    public const string FolderName = "snapshots";
    public const string Extension = ".json";

    public static string Folder(PerfCaptureDocument capture)
    {
        var folder = Path.Join(capture.Directory, FolderName);
        return Directory.Exists(folder) && PathSafety.IsReparsePoint(folder)
            ? throw new InvalidDataException($"{folder} is a link to another folder. Replace it with a real folder and retry.")
            : folder;
    }

    public static List<SnapshotFile> Read(PerfCaptureDocument capture)
    {
        var folder = Folder(capture);
        var files = new List<SnapshotFile>();
        // capture.json can come from another PC, so its file names are only used when they are nothing but names.
        foreach (var note in capture.Snapshots ?? [])
        {
            if (note?.File is { } file && Path.GetFileName(file) == file && !file.Contains(':') &&
                file.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                Add(file, note);
            }
        }
        var noted = files.Select(file => Path.GetFileName(file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(folder))
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*" + Extension)
                .Where(file => !noted.Contains(file.Name))
                .OrderBy(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
            {
                Add(file.Name, null);
            }
        }
        return files;

        void Add(string file, PerfSnapshotNote? note) => files.Add(new(
            Id(files.Count + 1), note?.Name ?? Path.GetFileNameWithoutExtension(file), Path.Join(folder, file), note));
    }

    /// <summary>The snapshot with this ID or name, or the newest one when none is named.</summary>
    public static SnapshotFile Find(PerfCaptureDocument capture, string? id)
    {
        var all = Read(capture);
        if (all.Count == 0)
        {
            throw new ArgumentException(capture.Finalized
                ? "This recording has no snapshots. They can only be taken while it runs."
                : $"This recording has no snapshots yet. Take one with: winapp perf snapshot {capture.Id}");
        }
        if (id is null)
        {
            return all.LastOrDefault(file => file.Note is not null) ?? all[^1];
        }
        return all.Find(file => file.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ??
            all.Find(file => file.Name.Equals(id, StringComparison.OrdinalIgnoreCase)) ??
            throw new ArgumentException($"This recording has no snapshot '{id}'. List them with --view snapshots.");
    }

    /// <summary>The recording that these files are snapshots of; null when they are of no recording or of several.</summary>
    public static PerfCaptureDocument? RecordingOf(string[] files)
    {
        var folders = files.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return folders is [{ } folder] && FolderName.Equals(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(folder) is { } directory && File.Exists(Path.Join(directory, "capture.json"))
                ? PerfCaptureDocument.Load(directory)
                : null;
    }

    public static string Id(int position) => "s" + position.ToString(CultureInfo.InvariantCulture);

    /// <summary>The names of a series: name, name-2, name-3, ...</summary>
    public static string SeriesName(string name, int position) =>
        position == 1 ? name : string.Create(CultureInfo.InvariantCulture, $"{name}-{position}");

    /// <summary>snapshot-1, snapshot-2, ...: the next one that is free, with the same number as its ID when possible.</summary>
    public static string NextDefaultName(PerfCaptureDocument capture)
    {
        var all = Read(capture);
        for (var number = all.Count(file => file.Note is not null) + 1; ; number++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"snapshot-{number}");
            if (!IsUsed(all, name))
            {
                return name;
            }
        }
    }

    public static bool IsUsed(List<SnapshotFile> all, string name) => all.Exists(file =>
        file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileNameWithoutExtension(file.Path).Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>When the snapshot began and how long reading the tree took, on the clock of winapp's other views.</summary>
    public static (double? TimeMs, double? DurationMs) Time(PerfCaptureDocument capture, PerfSnapshotNote? note) =>
        note is not null && capture.ReadyQpc is { } ready
            ? ((note.StartQpc - ready) * 1000d / capture.Frequency, (note.EndQpc - note.StartQpc) * 1000d / capture.Frequency)
            : (null, null);
}
