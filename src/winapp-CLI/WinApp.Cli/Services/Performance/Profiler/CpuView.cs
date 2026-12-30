// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// The functions that used the CPU. With <c>--depth</c> the tree of their calls, with <c>--filter</c> the callers and
/// callees of one function.
/// </summary>
internal static class CpuView
{
    public const string NotRecorded = "This recording has no CPU samples. To record them, add --profile-stacks all to winapp run " +
        "--profile, or --stacks all to winapp perf start.";

    /// <summary>Windows records at most this many functions for one sample.</summary>
    private const int DeepestSample = 192;
    private const int DefaultCallersDepth = 3;
    private const int MaximumThreads = 10;

    public static void Validate(PerfQueryOptions options)
    {
        if (options.Id is not null)
        {
            ProfilerIntervals.ValidateId(options.Id, "cfr");
            if (options.Thread is not null || options.FromMs is not null || options.ToMs is not null || options.FromMarker is not null ||
                options.ToMarker is not null)
            {
                throw new ArgumentException("--id already names a thread and a time. Leave out --thread and the time range.");
            }
        }
        if (options.Depth is < 1 or > 64)
        {
            throw new ArgumentException("--depth must be 1-64 with --view cpu.");
        }
        if (options.Sort != "self" && (options.Depth is not null || options.Filter is not null))
        {
            throw new ArgumentException("--sort applies to the list of functions. Leave it out with --depth or --filter.");
        }
        if (options.Filter is not null && string.IsNullOrWhiteSpace(options.Filter))
        {
            throw new ArgumentException("--filter must have a part of a function's name.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var (thread, range) = await SelectAsync(session, options, token);
        List<string> arguments = ["--group-unnamed", "--top", "1"];
        if (range is not null)
        {
            arguments.AddRange(["--from-ms", Number(session.ToSession(range.FromMs)), "--to-ms", Number(session.ToSession(range.ToMs))]);
        }
        if (thread is { } threadId)
        {
            arguments.AddRange(["--thread", Number(threadId)]);
        }
        arguments.AddRange(options switch
        {
            { Filter: { } function } => ["--function", function.Trim(), "--depth", Number(options.Depth ?? DefaultCallersDepth)],
            { Depth: not null } => ["--tree", "--depth", Number(DeepestSample)],
            // The outer functions come first. Each of them is in every sample.
            { Sort: "inclusive" } => ["--functions", "--sort", "inclusive", "--count", Number(options.Offset + options.Limit + DeepestSample)],
            _ => ["--functions", "--sort", "self", "--offset", Number(options.Offset), "--count", Number(options.Limit)],
        });
        var answer = await session.CpuAsync(arguments, null, token);
        if (answer is not { Sampling.Samples: > 0 })
        {
            return new() { Rows = [], Range = range, Unavailable = NotRecorded };
        }
        var missing = WhyMissing(session.Capture, (range ?? session.Whole).FromMs);
        if (missing is not null && answer.Samples == 0)
        {
            return new() { Rows = [], Range = range, Unavailable = missing };
        }

        List<ProfilerRow> rows = [];
        var total = answer.Functions?.Total;
        List<string> limitations = [SamplesNote(session.Capture, answer.Sampling.IntervalMs)];
        if (missing is not null)
        {
            limitations.Add(missing);
        }
        if (answer.Function is { } calls)
        {
            if (calls.Selected is not null)
            {
                AddCalls(rows, "caller", calls.Callers, 0, answer.Samples);
                AddCalls(rows, "callee", calls.Callees, 0, answer.Samples);
            }
            else if (calls.Matches.Count > 0)
            {
                rows.AddRange(calls.Matches.Select(function => Row(function, answer.Samples)));
                limitations.Add($"{calls.Matches.Count} functions match. For the callers and callees of one, give --filter its full name.");
            }
            else if (!options.Symbols)
            {
                limitations.Add("--filter finds only functions that have a name. " + ProfilerSymbols.HowToAdd);
            }
        }
        else if (answer.Tree is { } tree)
        {
            AddTree(rows, tree, 0, options.Depth!.Value, answer.Samples, await session.AppCodeAsync(token));
            limitations.Add("Left out: calls that only lead to one other call, and calls under 1% of the time. --filter shows them for one function.");
        }
        else if (answer.Functions is { } functions)
        {
            var page = functions.Rows;
            if (options.Sort == "inclusive")
            {
                var app = await session.AppCodeAsync(token);
                var outer = page.RemoveAll(function => IsOuter(function, answer.Samples, app));
                total -= outer;
                page = [.. page.Skip(options.Offset).Take(options.Limit)];
                if (outer > 0)
                {
                    limitations.Add($"Left out: {outer} functions that all others run in, such as the message loop.");
                }
            }
            rows.AddRange(page.Select(function => Row(function, answer.Samples)));
        }
        if (answer.Sampling.Note is { } note)
        {
            limitations.Add(note);
        }
        limitations.AddRange(ProfilerSymbols.Hints(options, rows.Select(Function)));
        var all = answer.Threads.Sum(busy => busy.Samples);
        return new()
        {
            Rows = rows,
            Total = total,
            Range = range,
            Cpu = new(thread, answer.Samples, answer.Samples * answer.Sampling.IntervalMs, answer.Sampling.IntervalMs,
                [.. answer.Threads.Take(MaximumThreads).Select(busy =>
                    new ThreadCpu(busy.ThreadId, busy.UiThread ? true : null, busy.Ms, Percent(busy.Samples, all)))],
                answer.Function?.Selected is { } selected ? Row(selected, answer.Samples) : null),
            Limitations = [.. limitations],
        };
    }

    /// <summary>How exact the times of functions are.</summary>
    internal static string SamplesNote(PerfCaptureDocument capture, double? intervalMs) => string.Create(CultureInfo.InvariantCulture,
        $"Functions come from samples of the running threads{(intervalMs is { } every ? $", one every {every:0.###} ms" : "")}. Short calls can be missing.") +
        // An imported recording can have samples only.
        (capture.Stacks is null ? " The recording has no call stacks, so a function's time leaves out what it called." : "");

    /// <summary>
    /// What to say about a time that begins before an imported recording has all events of a kind that Windows' kernel records.
    /// Null when it doesn't.
    /// </summary>
    internal static string? WhyMissing(PerfCaptureDocument capture, double fromMs, string what = "CPU samples") =>
        capture.Imported?.CpuFromMs is { } first && fromMs < first
            ? string.Create(CultureInfo.InvariantCulture, $"Before {first:N1} ms, the recording has no {what} or only some of them.")
            : null;

    /// <summary>The thread and the time the options select; null for all threads and the whole recording.</summary>
    private static async Task<(int? Thread, PerfRange? Range)> SelectAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        if (options.Id is not null)
        {
            var interval = (await ProfilerIntervals.FindWholeAsync(session, options.Id, token)).Row;
            return (interval.ThreadId, new(interval.FromMs!.Value, interval.ToMs!.Value));
        }
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        return ((int?)options.Thread, session.IsWhole(range) ? null : range);
    }

    /// <summary>Whether it only starts the app, a thread or the message loop: it's in nearly all samples, but does little itself.</summary>
    private static bool IsOuter(CpuFunction function, long samples, AppCode app) => function.InclusiveSamples >= samples * 0.99 &&
        function.SelfSamples < samples * 0.01 && !app.IsOwnFunction(function.Module, function.Frame);

    /// <summary>
    /// Adds the calls in which the time divides, or is spent, and those of the app itself. Up to 60 others can be between two of
    /// them, because WinUI measures an element by measuring the elements in it.
    /// </summary>
    private static void AddTree(List<ProfilerRow> rows, List<CpuCall> calls, int depth, int maximum, long samples, AppCode app)
    {
        foreach (var first in calls)
        {
            var call = first;
            while (call.Children is [var next] && next.Samples >= first.Samples * 0.99 && !app.IsOwnFunction(call.Module, call.Frame))
            {
                call = next;
            }
            var cut = depth + 1 == maximum && call.Children.Count > 0;
            rows.Add(Row("call", depth, call, samples, cut));
            if (!cut)
            {
                AddTree(rows, call.Children, depth + 1, maximum, samples, app);
            }
        }
    }

    private static void AddCalls(List<ProfilerRow> rows, string kind, List<CpuCall> calls, int depth, long samples)
    {
        foreach (var call in calls)
        {
            rows.Add(Row(kind, depth, call, samples, call.Truncated));
            AddCalls(rows, kind, call.Children, depth + 1, samples);
        }
    }

    private static CallRow Row(string kind, int depth, CpuCall call, long samples, bool cut) =>
        new(kind, depth, call.Frame, call.Module, call.Ms, Percent(call.Samples, samples), call.SelfMs, cut ? true : null);

    private static FunctionRow Row(CpuFunction function, long samples) => new(function.Frame, function.Module, function.SelfMs,
        Percent(function.SelfSamples, samples), function.InclusiveMs, Percent(function.InclusiveSamples, samples));

    private static (string Module, string? Function) Function(ProfilerRow row) => row switch
    {
        FunctionRow function => (function.Module, function.Name),
        CallRow call => (call.Module, call.Name),
        _ => throw new InvalidOperationException($"{row.Kind} isn't a function."),
    };

    private static double? Percent(long part, long all) => all > 0 ? part * 100.0 / all : null;

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}