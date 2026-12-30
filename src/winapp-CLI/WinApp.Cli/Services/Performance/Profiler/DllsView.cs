// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The DLLs the app loaded, in the order it loaded them, or with <c>--sort disk-reads</c> the most read ones first.</summary>
internal static class DllsView
{
    public const string DiskReads = "disk-reads";

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        List<string> arguments = ["--offset", options.Offset.ToString(CultureInfo.InvariantCulture), "--count", options.Limit.ToString(CultureInfo.InvariantCulture)];
        if (!session.IsWhole(range))
        {
            arguments.AddRange(["--from-ms", session.ToSession(range.FromMs).ToString("R", CultureInfo.InvariantCulture),
                "--to-ms", session.ToSession(range.ToMs).ToString("R", CultureInfo.InvariantCulture)]);
        }
        if (options.Filter is { } filter)
        {
            arguments.AddRange(["--filter", filter]);
        }
        if (options.Sort == DiskReads)
        {
            arguments.AddRange(["--sort", "faults"]);
        }
        var answer = await session.AskAsync("dlls", arguments, ProfilerAnswersContext.Default.DllsAnswer, null, token);
        if (!answer.Recorded)
        {
            return new()
            {
                Rows = [],
                Range = range,
                Unavailable = "This recording doesn't say which DLLs the app loaded. To record that, add --profile-stacks all to winapp run " +
                    "--profile, or --stacks all to winapp perf start.",
            };
        }
        return new()
        {
            Rows = [.. answer.Dlls.Select(dll => new DllRow(Path.GetFileName(dll.Path), dll.Path,
                session.ToCapture(dll.LoadMilliseconds), dll.HardFaults))],
            Total = answer.Total,
            Range = range,
            Limitations =
            [
                answer.HardFaultsRecorded
                    ? "Disk reads count how often Windows had to read a part of the DLL from the disk while the app used it."
                    : "This recording doesn't say how often Windows read the DLLs from the disk.",
                .. answer.Note is { } note ? [note] : Array.Empty<string>(),
                .. CpuView.WhyMissing(session.Capture, range.FromMs, "DLL loads") is { } missing ? [missing] : Array.Empty<string>(),
            ],
        };
    }
}