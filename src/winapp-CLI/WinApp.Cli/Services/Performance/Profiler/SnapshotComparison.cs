// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Compares two snapshots of an app's element tree. Both must be from the same run of the app.</summary>
internal sealed class SnapshotComparison(ProfilerTool tool, ProfilerSessions sessions)
{
    private static readonly string[] Changes = ["added", "removed", "properties", "moved", "reordered", "replaced"];

    public async Task<CompareResult> CompareAsync(CompareRequest request, bool json, CancellationToken token)
    {
        var (before, after) = Validate(request);
        var family = request.Family ?? "xaml";
        var profiler = await tool.LocateAsync(ProfilerParts.Reader, json, token);
        // winapp matches and counts the nodes itself. For that it needs all of them with all their values.
        var output = await tool.ExecuteAsync(profiler,
            ["snapshot", "diff", before, after, "--tree", family, "--changes", "all", "--properties", "all", "--json"], json, null, token);
        if (output.ExitCode != 0)
        {
            throw Failure(profiler, output);
        }
        var answer = ProfilerSession.Parse(output.StandardOutput, CompareAnswersContext.Default.SnapshotDiffAnswer);
        var differences = new SnapshotDifferences(answer.Nodes, family);
        var node = request.Element is null ? null : Find(differences, request);
        var changes = differences.Count(node);
        List<string> limitations = [];
        if (changes.Replaced > 0)
        {
            limitations.Add("Replaced means the same type at the same place, but another object. " + (family == "xaml"
                ? "A control, such as a ListViewItem, was then created again. Other elements, such as a Grid or TextBlock, often get another object without that."
                : "Visuals often get another object without being created again.") + " --changes replaced lists them.");
        }
        var (resources, problem) = Resources(answer.Resources, limitations);
        SnapshotResourcesAnswer? graphics = null;
        if (node is null)
        {
            (graphics, var missing) = await SnapshotGraphics.AskAsync(tool, sessions, profiler, [before, after], json, token);
            limitations.AddRange(graphics is null ? [missing!] : SnapshotGraphics.Notes(graphics));
        }
        return new()
        {
            Snapshots = new(new(before, differences.Before), new(after, differences.After)),
            Family = family,
            Coverage = new(problem is null, problem is null ? [] : [problem]),
            Changes = changes,
            Node = node is null ? null : differences.Describe(node),
            Resources = resources,
            Textures = SnapshotGraphics.Differences(graphics?.Textures),
            Composition = SnapshotGraphics.Differences(graphics?.Composition),
            Rows = differences.Select(node, request.Changes, request.Properties == "all"),
            Limitations = [.. limitations],
        };
    }

    private static (string Before, string After) Validate(CompareRequest request)
    {
        if (request.BeforeIds.Length > 0 || request.AfterIds.Length > 0)
        {
            throw new ArgumentException("--before-id and --after-id name a frame or region of a recording. For a node of a snapshot use --element and --side.");
        }
        if (request.Before.Length != 1 || request.After.Length != 1)
        {
            throw new ArgumentException("Only two snapshot files can be compared, one before and one after.");
        }
        var (before, after) = (Path.GetFullPath(request.Before[0]), Path.GetFullPath(request.After[0]));
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Both files are the same. Give one snapshot from before the change and one from after it.");
        }
        if (request.Family is not (null or "xaml" or "composition"))
        {
            throw new ArgumentException("--family must be xaml (elements) or composition (visuals).");
        }
        if (request.Element is null != request.Side is null)
        {
            throw new ArgumentException("--element and --side need each other: a node can have a different ID in each snapshot, so --side says whether the ID is from the snapshot before or after.");
        }
        if (request.Side is not (null or "before" or "after"))
        {
            throw new ArgumentException("--side must be before or after.");
        }
        if (request.Element is { } element && !SnapshotTree.IsId(element))
        {
            throw new ArgumentException("--element must be a node's ID, such as 12, as this comparison and --view tree list them.");
        }
        if (request.Properties is not (null or "all" or "changed"))
        {
            throw new ArgumentException("--properties must be all or changed.");
        }
        if (request.Changes is not (null or "all" or "unchanged") && request.Changes.Split(',').Except(Changes).Any())
        {
            throw new ArgumentException($"--changes must be all, unchanged, or some of {string.Join(',', Changes)}, separated by commas.");
        }
        return (before, after);
    }

    private static MatchedNode Find(SnapshotDifferences differences, CompareRequest request)
    {
        var (before, visuals) = (request.Side == "before", request.Family == "composition");
        var file = Path.GetFullPath((before ? request.Before : request.After)[0]);
        return differences.Find(request.Element!, before) ?? throw new ArgumentException(
            $"{Path.GetFileName(file)} has no {(visuals ? "visual" : "element")} {request.Element}. List them with: winapp perf analyze {WindowsCommandLine.EscapeArgument(file)} --view tree" +
            (visuals ? " --family composition" : ""));
    }

    private static Exception Failure(ProfilerInstallation profiler, ProcessRunResult output)
    {
        if (output.ExitCode != 3)
        {
            return ProfilerTool.Failure(profiler, output);
        }
        if (output.StandardError.Contains("same process", StringComparison.Ordinal))
        {
            return new InvalidDataException("These snapshots are from different runs of the app, so their elements can't be matched. Take both while the same app keeps running.");
        }
        return new InvalidDataException("One of the files is damaged, or it isn't a snapshot. winapp perf snapshot saves one.");
    }

    private static (ResourceDifferences? Differences, string? Problem) Resources(SnapshotResources? resources, List<string> limitations)
    {
        if (resources is { BeforeStatus: "failed" } or { AfterStatus: "failed" })
        {
            return (null, "WinUI couldn't tell its resource counts when one of the snapshots was taken.");
        }
        if (resources is not { BeforeStatus: "available", AfterStatus: "available", Rows: { } rows })
        {
            limitations.Add("Resource counts are not available in this WinUI version.");
            return (null, null);
        }
        limitations.Add("Resource counts are for the whole app since it started, so they can only be compared within one run of it. WinUI doesn't count when Composition and D2D objects are deleted.");
        return (SnapshotCounts.Differences(rows), null);
    }
}
