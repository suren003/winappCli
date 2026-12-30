// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>What the user wants to compare: recordings, or two snapshot files.</summary>
/// <param name="Before">The folders of recordings, or one snapshot file.</param>
/// <param name="BeforeIds">The frame or region of each recording in <paramref name="Before"/>. Empty for the launch.</param>
/// <param name="Family">For snapshots, like the parameters after it: the elements (<c>xaml</c>) or the visuals (<c>composition</c>).</param>
/// <param name="Side">The snapshot that <paramref name="Element"/> is an ID of.</param>
/// <param name="Properties">Whether to show all property values or only those that changed.</param>
/// <param name="Changes">The kinds of change to show.</param>
internal sealed record CompareRequest(string[] Before, string[] After, string[] BeforeIds, string[] AfterIds, string? Family = null,
    string? Element = null, string? Side = null, string? Properties = null, string? Changes = null, int Limit = 20, int Offset = 0,
    int MaxBytes = 16384);

/// <summary>Answers <c>winapp perf compare</c>.</summary>
internal sealed class CompareService(RecordingComparison recordings, SnapshotComparison snapshots)
{
    public async Task<CompareResult> CompareAsync(CompareRequest request, bool json, CancellationToken token)
    {
        if (request.Limit is < 1 or > 100 || request.Offset < 0 || request.MaxBytes is < 4096 or > 1048576)
        {
            throw new ArgumentException("--limit must be 1-100, --offset 0 or more, and --max-bytes 4096-1048576.");
        }
        string[] paths = [.. request.Before, .. request.After];
        var files = paths.Count(File.Exists);
        if (Array.Find(paths, path => !File.Exists(path) && !File.Exists(Path.Join(path, "capture.json"))) is { } missing)
        {
            throw new ArgumentException(Directory.Exists(missing)
                ? $"{missing} is not the folder of a recording: it has no capture.json."
                : $"There is no recording or snapshot file at {missing}.");
        }
        if (files > 0 && files < paths.Length)
        {
            throw new ArgumentException("A recording can't be compared with a snapshot file. Give the folders of recordings, or two snapshot files.");
        }
        var result = files > 0
            ? await snapshots.CompareAsync(request, json, token)
            : await recordings.CompareAsync(request, json, token);
        result.Page(request.Limit, request.Offset, request.MaxBytes);
        return result;
    }
}
