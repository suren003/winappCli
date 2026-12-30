// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The views of <c>winapp perf analyze</c> about snapshots of an app's element tree, in a recording or in a file of their own.</summary>
internal sealed class SnapshotViews(ProfilerTool tool, ProfilerSessions sessions)
{
    internal const int MaxDepth = 64;

    private const int HistoryRows = 20;

    /// <summary>For a path that is a file and not a recording's folder: chooses the view, and refuses options that need a recording.</summary>
    /// <param name="viewGiven">Whether the user gave <c>--view</c>, which has a default value.</param>
    public static PerfQueryOptions ForFile(string path, PerfQueryOptions options, bool viewGiven)
    {
        if (!File.Exists(path))
        {
            return options;
        }
        if (!viewGiven)
        {
            options = options with { View = "tree" };
        }
        if (options.View is not ("tree" or "tree-resources"))
        {
            throw new ArgumentException($"{path} is a file, and --view {options.View} needs the folder of a recording. A snapshot file has --view tree and --view tree-resources.");
        }
        return options.Id is null
            ? options
            : throw new ArgumentException("--id chooses one of the snapshots of a recording. Leave it out for a snapshot file.");
    }

    public static void ValidateTree(PerfQueryOptions options)
    {
        if (options.Family is not (null or "xaml" or "composition"))
        {
            throw new ArgumentException("--family for --view tree must be xaml (elements) or composition (visuals).");
        }
        if (options.Depth is < 0 or > MaxDepth)
        {
            throw new ArgumentException($"--depth for --view tree must be 0-{MaxDepth}.");
        }
        if (options.Element is { } element && !SnapshotTree.IsId(element))
        {
            throw new ArgumentException("--element for --view tree must be a node's ID, such as 12, as --view tree lists them.");
        }
        if (options is { Filter: not null, Family: "composition" })
        {
            throw new ArgumentException("--filter finds elements by x:Name, and visuals have none. Use --type instead.");
        }
    }

    public Task<ProfilerResult> ExecuteAsync(string path, PerfQueryOptions options, bool json, CancellationToken token)
    {
        if (File.Exists(path))
        {
            var full = Path.GetFullPath(path);
            return ReadAsync(null, new("", Path.GetFileNameWithoutExtension(full), full, null), options, json, token);
        }
        var capture = PerfCaptureDocument.Load(path);
        return options.View == "snapshots"
            ? ListAsync(capture, options, json, token)
            : ReadAsync(capture, SnapshotFiles.Find(capture, options.Id), options, json, token);
    }

    private async Task<ProfilerResult> ListAsync(PerfCaptureDocument capture, PerfQueryOptions options, bool json, CancellationToken token)
    {
        var files = SnapshotFiles.Read(capture);
        Dictionary<string, SnapshotListItem> known = new(StringComparer.OrdinalIgnoreCase);
        if (files.Exists(file => File.Exists(file.Path)))
        {
            var profiler = await tool.LocateAsync(ProfilerParts.Reader, json, token);
            var answer = await tool.ExecuteAsync(profiler, ["snapshot", "list", SnapshotFiles.Folder(capture), "--json"], json, null, token);
            // When it can't read one of the files, it ends with an error but still lists all of them.
            if (answer.ExitCode != 0 && string.IsNullOrWhiteSpace(answer.StandardOutput))
            {
                throw ProfilerTool.Failure(profiler, answer);
            }
            foreach (var item in ProfilerSession.Parse(answer.StandardOutput, SnapshotAnswersContext.Default.SnapshotListAnswer).Snapshots)
            {
                known[Path.GetFileName(item.Path)] = item;
            }
        }
        var rows = files.ConvertAll(file =>
        {
            var item = known.GetValueOrDefault(Path.GetFileName(file.Path));
            var (timeMs, durationMs) = SnapshotFiles.Time(capture, file.Note);
            return new SnapshotRow(file.Id, file.Name, file.Path, timeMs, durationMs, item?.XamlNodes, item?.CompositionNodes,
                item is null ? "The file is missing." : item.Error is null ? null : "The file is damaged or not a snapshot.");
        });
        return Page(capture, options, new() { Rows = rows },
            [.. rows.Where(row => row.Error is not null).Select(row => $"{Path.GetFileName(row.File)}: {row.Error}")]);
    }

    private async Task<ProfilerResult> ReadAsync(PerfCaptureDocument? capture, SnapshotFile file, PerfQueryOptions options, bool json,
        CancellationToken token)
    {
        if (!File.Exists(file.Path))
        {
            throw new FileNotFoundException($"The file of snapshot {file.Id} is missing: {file.Path}");
        }
        var (timeMs, durationMs) = capture is null ? (null, null) : SnapshotFiles.Time(capture, file.Note);
        var summary = new SnapshotSummary(capture is null ? null : file.Id, file.Name, file.Path, timeMs, durationMs);
        var profiler = await tool.LocateAsync(ProfilerParts.Reader, json, token);
        await using var session = options.Element is null ? null : await ExistingSessionAsync(capture, json, token);
        return options.View == "tree"
            ? await TreeAsync(capture, summary, profiler, session, options, json, token)
            : await ResourcesAsync(capture, summary, profiler, options, json, token);
    }

    private async Task<ProfilerResult> TreeAsync(PerfCaptureDocument? capture, SnapshotSummary summary, ProfilerInstallation profiler,
        ProfilerSession? session, PerfQueryOptions options, bool json, CancellationToken token)
    {
        var family = options.Family ?? "xaml";
        var tree = await ReadTreeAsync(profiler, summary.File, family, json, token);
        List<string> limitations = [];
        SnapshotTreeItem? top = null;
        SnapshotNodeDetails? node = null;
        if (options.Element is { } id)
        {
            top = tree.Find(id);
            List<SnapshotNodeReference>? matches = tree.HasLinks ? [] : null;
            if (top.MatchingIds.Length > 0)
            {
                var other = await ReadTreeAsync(profiler, summary.File, family == "xaml" ? "composition" : "xaml", json, token);
                matches = other.References(top.MatchingIds);
            }
            else if (matches is null)
            {
                limitations.Add("Which visuals belong to which elements is not available in this WinUI version, except for the top of each window and popup.");
            }
            node = tree.Describe(top, matches, session is null
                ? null
                : await HistoryAsync(profiler, session, summary.File, family, top.Node.Id, limitations, json, token));
        }
        else if (family == "xaml")
        {
            limitations.Add("A snapshot has the elements that existed at that time. A list creates its items when they come into view.");
        }
        return Page(capture, options, new()
        {
            Rows = tree.Select(top, options),
            Snapshot = summary with { Family = family, Nodes = tree.Count },
            Node = node,
            Limitations = [.. limitations],
        });
    }

    private async Task<SnapshotNodeHistory?> HistoryAsync(ProfilerInstallation profiler, ProfilerSession session, string file, string family,
        ulong node, List<string> limitations, bool json, CancellationToken token)
    {
        var answer = await tool.ExecuteAsync(profiler,
            ["snapshot", "history", file, "--node", SnapshotTree.Id(node), "--tree", family, "--session", session.SessionPath, "--json"],
            json, null, token);
        var history = answer.ExitCode == 0
            ? ProfilerSession.Parse(answer.StandardOutput, SnapshotAnswersContext.Default.SnapshotHistoryAnswer)
            : null;
        if (history is not { ObjectId: { } id, Events: { } events })
        {
            limitations.Add("Which recorded events belong to this node is not available in this WinUI version, or there are none. Look for its type or name with --view objects.");
            return null;
        }
        return new(ObjectsView.Id(id), events.Length, [.. events.Take(HistoryRows).Select(item => new RawEventRow(
            session.ToCapture(item.RelativeMilliseconds), item.ThreadId, item.ProviderName, item.Name, item.FrameNumber, null, null))]);
    }

    private async Task<ProfilerResult> ResourcesAsync(PerfCaptureDocument? capture, SnapshotSummary summary, ProfilerInstallation profiler,
        PerfQueryOptions options, bool json, CancellationToken token)
    {
        var (found, missing) = await SnapshotGraphics.AskAsync(tool, sessions, profiler, [summary.File], json, token);
        found ??= Read(profiler, await tool.ExecuteAsync(profiler, ["snapshot", "resources", summary.File, "--json"], json, null, token),
            summary.File, SnapshotAnswersContext.Default.SnapshotResourcesAnswer);
        List<string> limitations = missing is null ? [.. SnapshotGraphics.Notes(found)] : [missing];
        List<string> problems = [];
        switch (found.Resources.AfterStatus)
        {
            case "available":
                limitations.Add("The counts are for the whole app, not only for the elements in the snapshot. WinUI doesn't count when Composition and D2D objects are deleted.");
                break;
            case "failed":
                problems.Add("WinUI couldn't tell its resource counts when this snapshot was taken.");
                break;
            default:
                limitations.Add("Resource counts are not available in this WinUI version.");
                break;
        }
        return Page(capture, options, new()
        {
            Rows = [.. SnapshotGraphics.Rows(found), .. SnapshotCounts.Rows(found)],
            Snapshot = SnapshotGraphics.Summarize(summary, found.Textures),
            Limitations = [.. limitations],
        }, [.. problems]);
    }

    private async Task<SnapshotTree> ReadTreeAsync(ProfilerInstallation profiler, string file, string family, bool json, CancellationToken token)
    {
        var answer = await tool.ExecuteAsync(profiler, ["snapshot", "tree", file, "--tree", family, "--json"], json, null, token);
        return new(Read(profiler, answer, file, SnapshotAnswersContext.Default.SnapshotTreeAnswer), family);
    }

    private static T Read<T>(ProfilerInstallation profiler, ProcessRunResult answer, string file,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => answer.ExitCode switch
        {
            0 => ProfilerSession.Parse(answer.StandardOutput, type),
            3 => throw new InvalidDataException($"{file} is damaged, or it isn't a snapshot. winapp perf snapshot saves one."),
            _ => throw ProfilerTool.Failure(profiler, answer),
        };

    /// <summary>
    /// The recording's events when another view has read them before. Reading them only for this could take a minute.
    /// </summary>
    private async Task<ProfilerSession?> ExistingSessionAsync(PerfCaptureDocument? capture, bool json, CancellationToken token)
    {
        if (capture is not { Finalized: true } ||
            !File.Exists(Path.Join(capture.Directory, ProfilerSessions.FolderName, ProfilerSessions.SessionFileName)))
        {
            return null;
        }
        try
        {
            return await sessions.OpenAsync(capture, withFrameIds: false, json, token);
        }
        catch (Exception ex) when (ex is ProfilerException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The snapshot can be shown without them, and the views that need them say what is wrong.
            return null;
        }
    }

    private static ProfilerResult Page(PerfCaptureDocument? capture, PerfQueryOptions options, ProfilerFindings findings, string[]? problems = null) =>
        ProfilerQuery.Page(findings, options, capture?.Id, null,
            new(problems is not { Length: > 0 }, capture?.StartupCoverage ?? "not recorded", 0, null, null, [], problems ?? []),
            capture is { Finalized: false });
}
