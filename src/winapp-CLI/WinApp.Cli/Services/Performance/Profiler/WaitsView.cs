// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Where a thread waited in one frame, one region or a time range, for how long, and for what.</summary>
internal static class WaitsView
{
    public const string NotRecorded = "This recording has no thread waits. To record them, add --profile-waits to winapp run " +
        "--profile, or --waits to winapp perf start.";

    public const string OtherThread = "another thread of the app";

    private const string Kernel = "ntoskrnl.exe";
    private const int SystemProcess = 4;
    private const int MaximumSteps = 5;
    private const int MaximumStack = 12;
    private const int MaximumPath = 100;

    // What Windows, .NET and the C++ runtime wait in. The code that called them says more about a wait.
    private static readonly HashSet<string> WaitingModules = new(StringComparer.OrdinalIgnoreCase)
    {
        Kernel, "ntdll.dll", "KernelBase.dll", "kernel32.dll", "win32u.dll", "user32.dll", "combase.dll", "rpcrt4.dll", "advapi32.dll",
        "ucrtbase.dll", "coreclr.dll", "System.Private.CoreLib.dll", "WinRT.Runtime.dll",
    };

    private static readonly string[] WaitingPrefixes = ["wow64", "xtajit", "msvcp140", "vcruntime140"];

    /// <param name="Stack">The functions that were running, the innermost first.</param>
    /// <param name="Place">The one in <paramref name="Stack"/> to list the wait under; -1 when the recording has no functions for it.</param>
    private sealed record Wait(LatencySegment Segment, List<StackFunction> Stack, int Place, string For)
    {
        public StackFunction Where => Place < 0 ? new(null, ProfilerSymbols.UnknownModule) : Stack[Place];

        /// <summary>The part of the stack around <see cref="Where"/>: what it called, and what called it.</summary>
        public List<StackFunction> Shown()
        {
            var first = Stack.FindIndex(function => !IsKernel(function));
            return first < 0
                ? [.. Stack.Take(MaximumStack)]
                : [.. Stack.Take(Place + 3).Skip(Math.Min(first, Place)).TakeLast(MaximumStack)];
        }
    }

    public static void Validate(PerfQueryOptions options)
    {
        var hasRange = options.FromMs is not null || options.ToMs is not null || options.FromMarker is not null || options.ToMarker is not null;
        if (options.Id is null)
        {
            if (!hasRange)
            {
                throw new ArgumentException("--view waits needs the --id of a frame or region, or a time range. List frames and regions with --view explain.");
            }
            return;
        }
        ProfilerIntervals.ValidateId(options.Id, "cfr");
        if (hasRange || options.Thread is not null)
        {
            throw new ArgumentException("--id already names a thread and a time. Leave out --thread and the time range.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        if (session.Capture.Waits != true)
        {
            return new() { Rows = [], Unavailable = NotRecorded };
        }
        var interval = options.Id is { } id ? await ProfilerIntervals.FindWholeAsync(session, id, token) : null;
        var row = interval?.Row ?? await RangeAsync(session, options, token);
        if (CpuView.WhyMissing(session.Capture, row.FromMs!.Value, "thread waits") is { } missing)
        {
            return new() { Rows = [], Range = new(row.FromMs.Value, row.ToMs!.Value), Unavailable = missing };
        }
        var app = await session.AppCodeAsync(token);
        var asked = options.Symbols || options.SymbolPath is not null;
        var symbols = asked || app.HasSymbolFile ? ProfilerSymbols.SearchPath(app.Executable, options.SymbolPath, options.Symbols) : null;
        // The profiler reads the whole trace for each answer, so the capture keeps them.
        var fileName = row.Id is null
            ? string.Create(CultureInfo.InvariantCulture, $"waits-{row.ThreadId}-{row.FromMs:F3}-{row.ToMs:F3}.json")
            : $"waits-{row.Id}.json";
        if (session.ReadKept(fileName, ProfilerResultContext.Default.KeptWaits) is { } kept &&
            (!asked || !session.HasTrace || (kept.SymbolPath == symbols && ProfilerSymbols.IsRecent(kept.FinishedUtc))))
        {
            return Findings(kept, options);
        }
        if (!session.HasTrace)
        {
            throw new InvalidDataException($"The waits of {row.Id ?? "this time"} can't be read, because this folder has no trace.etl. " +
                "Get the whole capture folder, or ask for them where it was recorded.");
        }
        session.Report(symbols is null ? "Reading the thread waits..." : ProfilerSymbols.Progress(options.Symbols));
        string[] selection = interval is null
            ? ["--thread", Number(row.ThreadId), "--from-ms", Number(session.ToSession(row.FromMs!.Value)), "--to-ms", Number(session.ToSession(row.ToMs!.Value))]
            : ["--interval", (interval.IsFrame ? "frame:" : "scenario:") + interval.NumberText];
        var latency = session.AskAsync("latency", [.. selection, .. symbols is { Length: > 0 } ? new[] { "--symbol-path", symbols } : []],
            ProfilerAnswersContext.Default.LatencyAnswer, null, token);
        AttributionAnswer? steps = null;
        if (interval is not null)
        {
            var attribution = session.AskAsync("attribution",
                [interval.IsFrame ? "--tick" : "--region", interval.NumberText, "--scheduling", "--top", "1000", "--group-unnamed"],
                ProfilerAnswersContext.Default.AttributionAnswer, null, token);
            // Without data for this time, the first one can fail, and then only the second one says why.
            await Task.WhenAll(latency, attribution).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            steps = await attribution;
            if (steps.Scheduling is not { Availability: not "Unavailable" })
            {
                return new()
                {
                    Rows = [],
                    Range = new(row.FromMs!.Value, row.ToMs!.Value),
                    Unavailable = steps.Scheduling?.Note ?? "The recording has no thread waits for this time.",
                };
            }
        }
        var threadStates = await latency;
        if (threadStates.CpuPrecise.Availability == "Unavailable")
        {
            return new() { Rows = [], Range = new(row.FromMs!.Value, row.ToMs!.Value), Unavailable = threadStates.CpuPrecise.Note };
        }
        var answer = Describe(session, app, row, steps, threadStates, symbols);
        session.Keep(fileName, JsonSerializer.Serialize(answer, ProfilerResultContext.Default.KeptWaits));
        return Findings(answer, options);
    }

    /// <summary>The time range the options select, on the thread they name or on the UI thread.</summary>
    private static async Task<IntervalRow> RangeAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var range = ProfilerQuery.SelectedRange(session.Capture, options, session.Whole);
        if (range.ToMs <= range.FromMs)
        {
            throw new ArgumentException("The time range is empty.");
        }
        var thread = (int?)options.Thread
            ?? (await ProfilerFrames.ReadAsync(session, token)).GroupBy(frame => frame.Answer.ThreadId).MaxBy(frames => frames.Count())?.Key
            ?? (int?)session.Capture.WindowEvidence?.Events.FindLast(window => window.ThreadId is not null)?.ThreadId
            ?? throw new ArgumentException("This recording has no frames, so its UI thread isn't known. Name the thread with --thread.");
        return new(null, "range", "Time range", thread, range.FromMs, range.ToMs, range.ToMs - range.FromMs);
    }

    private static ProfilerFindings Findings(KeptWaits waits, PerfQueryOptions options) => new()
    {
        Rows = waits.Rows,
        Range = new(waits.Summary.FromMs, waits.Summary.ToMs),
        Waits = waits.Summary,
        Limitations = [.. waits.Limitations, .. ProfilerSymbols.Hints(
            options with { Symbols = options.Symbols || ProfilerSymbols.HasServer(waits.SymbolPath) }, waits.Rows.Select(row => (row.Module, row.Name)))],
    };

    /// <param name="steps">What WinUI did in a frame or region; null for a time range.</param>
    private static KeptWaits Describe(ProfilerSession session, AppCode app, IntervalRow interval, AttributionAnswer? steps,
        LatencyAnswer latency, string? symbols)
    {
        var (from, duration, cpu) = (interval.FromMs!.Value, interval.DurationMs!.Value, latency.CpuPrecise);
        // What ran around the whole time started the message loop. It isn't where the app waited.
        var enclosing = (steps?.Cpu.Inclusive ?? []).Where(function => function.Enclosing == true)
            .Select(function => new StackFunction(function.Function, function.Module)).ToHashSet();
        var waits = cpu.Segments.Where(segment => segment.State == "Waiting").Select(segment =>
        {
            var stack = Stack(segment.SwitchInStack);
            return new Wait(segment, stack, Place(stack), WaitedFor(segment, stack, session.Info.ProcessId));
        }).ToList();
        var rows = waits.GroupBy(wait => (wait.Where, wait.For)).Select(group =>
        {
            var longest = group.MaxBy(wait => wait.Segment.DurationMilliseconds)!;
            var ms = group.Sum(wait => wait.Segment.DurationMilliseconds);
            return new WaitRow(group.Key.Where.Name, group.Key.Where.Module, group.Key.For, ms, Percent(ms), group.Count(),
                new(from + longest.Segment.StartMilliseconds, longest.Segment.DurationMilliseconds, longest.Segment.WaitReason,
                    WokenBy(longest.Segment), longest.Shown()));
        }).OrderByDescending(row => row.Ms).ToList();

        List<string> limitations = ["A wait is listed under the app's function that led to it or, without one, under the DLL that waited."];
        if (waits.Count > 0 && waits.TrueForAll(wait => wait.Segment.ReadyingProcessId is null))
        {
            limitations.Add("The recording doesn't say what ended the waits.");
        }
        return new(symbols, DateTime.UtcNow, new(interval.Id, interval.Kind, interval.Name, interval.ThreadId, from, interval.ToMs!.Value,
            duration, cpu.RunningMilliseconds, cpu.ReadyMilliseconds, cpu.WaitingMilliseconds,
            cpu.UnknownMilliseconds > 0 ? cpu.UnknownMilliseconds : null, waits.Count, steps is null ? [] : WaitingSteps(steps), CriticalPath()),
            rows, [.. limitations, .. steps?.CaptureWarnings ?? []]);

        double? Percent(double ms) => duration > 0 ? ms * 100 / duration : null;

        bool IsOwn(StackFunction function) => app.IsOwnFunction(function.Module, function.Name) && !enclosing.Contains(function);

        int Place(List<StackFunction> stack)
        {
            foreach (var isPlace in new Predicate<StackFunction>[] { IsOwn, function => !IsWaitingCode(function), function => !IsKernel(function) })
            {
                if (stack.FindIndex(isPlace) is >= 0 and var index)
                {
                    return index;
                }
            }
            return stack.Count > 0 ? 0 : -1;
        }

        WaitWaker? WokenBy(LatencySegment segment)
        {
            if (Waker(segment) is not { } process)
            {
                return null;
            }
            // The functions of other programs say nothing about the app.
            var stack = process == session.Info.ProcessId ? Stack(segment.ReadyingStack) : [];
            var code = stack.Find(IsOwn) ?? stack.Find(function => !IsWaitingCode(function));
            return new(process, segment.ReadyingProcessName, segment.ReadyingThreadId, code?.Name, code?.Module);
        }

        List<WaitingStep> WaitingSteps(AttributionAnswer steps) => [.. steps.Phases
            .Select(phase => new WaitingStep(phase.Name ?? "unknown", phase.Provider, phase.Scheduling?.WaitingMilliseconds ?? 0,
                Percent(phase.Scheduling?.WaitingMilliseconds ?? 0)))
            .Append(new("Outside these steps", null, steps.Unphased?.Scheduling?.WaitingMilliseconds ?? 0,
                Percent(steps.Unphased?.Scheduling?.WaitingMilliseconds ?? 0)))
            .Where(step => step.WaitingMs >= 0.05).OrderByDescending(step => step.WaitingMs).Take(MaximumSteps)];

        List<CriticalPathStep>? CriticalPath()
        {
            List<CriticalPathStep> path = [];
            Add(latency.CriticalPath?.Nodes ?? [], 0);
            return path.Count > 0 ? path : null;

            void Add(List<LatencyPathNode> nodes, int depth)
            {
                foreach (var node in nodes.TakeWhile(_ => path.Count < MaximumPath))
                {
                    path.Add(new(depth, node.Kind, node.Description, node.ProcessId, node.ThreadId, from + node.StartMilliseconds,
                        node.EndMilliseconds - node.StartMilliseconds));
                    Add(node.Children, depth + 1);
                }
            }
        }
    }

    /// <summary>Splits <c>module!function</c>. A function without a name has its address there.</summary>
    private static List<StackFunction> Stack(List<string>? frames)
    {
        List<StackFunction> stack = [];
        foreach (var frame in frames ?? [])
        {
            var end = frame.IndexOf('!', StringComparison.Ordinal);
            var (module, name) = end < 0 ? (frame, "0x") : (frame[..end], frame[(end + 1)..]);
            var function = new StackFunction(name.StartsWith("0x", StringComparison.Ordinal) ? null : name,
                module == "unknown" ? ProfilerSymbols.UnknownModule : module);
            if (stack.Count == 0 || stack[^1] != function)
            {
                stack.Add(function);
            }
        }
        return stack;
    }

    /// <summary>
    /// The process whose thread ended the wait. Null when a device or a timer did: Windows then names the process whose
    /// thread happened to run on that CPU.
    /// </summary>
    private static int? Waker(LatencySegment segment) =>
        segment is { ReadyingByInterrupt: not true, ReadyingProcessId: > 0 and var process } ? process : null;

    /// <summary>What a wait was for, in words that follow "for".</summary>
    private static string WaitedFor(LatencySegment segment, List<StackFunction> stack, int app)
    {
        var waker = Waker(segment);
        var program = segment.ReadyingProcessName ?? string.Create(CultureInfo.InvariantCulture, $"process {waker}");
        return segment.WaitReason switch
        {
            "DelayExecution" or "WrDelayExecution" => "a sleep to end",
            "UserRequest" or "WrAlertByThreadId" or "WrKeyedEvent" or "WrEventPair" or "WrLpcReply" or "WrLpcReceive" =>
                segment.ReadyingProcessId is null ? "another thread, a timer, or a device"
                : waker is null ? "a timer or device"
                : waker == app ? OtherThread
                : waker == SystemProcess ? "Windows"
                : "another program, " + program,
            "WrUserRequest" => "a window message or input",
            "WrQueue" => "new work",
            // Further out, the window manager is in every stack that began with a window message.
            "WrResource" or "WrPushLock" or "WrFastMutex" or "WrGuardedMutex" or "WrMutex" or "WrRundown" =>
                stack.TakeWhile(function => IsKernel(function) || IsDriver(function))
                    .Any(function => function.Module.StartsWith("win32k", StringComparison.OrdinalIgnoreCase))
                    ? "a lock of Windows' window manager"
                    : "a lock inside Windows",
            "Executive" or "WrExecutive" or "WrIoRing" => waker is null or SystemProcess || waker == app
                ? "a file or device"
                : "a file or device, handled by " + program,
            "PageIn" or "WrPageIn" or "WrPhysicalFault" or "WrVirtualMemory" or "FreePage" or "WrFreePage" or "WrPageOut" =>
                "memory that Windows reads from the disk",
            "Suspended" or "WrSuspended" => "a thread that paused it, such as .NET's garbage collector",
            null => "a reason that wasn't recorded",
            var reason => reason,
        };
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static bool IsKernel(StackFunction function) => function.Module.Equals(Kernel, StringComparison.OrdinalIgnoreCase);

    private static bool IsDriver(StackFunction function) => function.Module.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);

    /// <remarks>Outside of all DLLs, functions with a name are .NET's own helpers. Those without one are usually the app's C# code.</remarks>
    private static bool IsWaitingCode(StackFunction function) => function.Module == ProfilerSymbols.UnknownModule
        ? function.Name is not null
        : WaitingModules.Contains(function.Module) || IsDriver(function) ||
            WaitingPrefixes.Any(prefix => function.Module.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
