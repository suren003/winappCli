// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>What <c>winapp perf analyze --view waits</c> says about the times a thread waited.</summary>
[TestClass]
[DoNotParallelize]
public class PerfWaitsViewTests : PerfProfilerTestBase
{
    [TestInitialize]
    public void RecordWaits()
    {
        Record(_ => { });
        _profiler.AddWaits();
    }

    [TestMethod]
    public async Task WaitsAreListedByTheCodeThatWaitedAndWhatItWaitedFor()
    {
        var (code, output) = await AnalyzeAsync("--view", "waits", "--id", "c1");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Frame c1: 20.0 ms on UI thread 7
              Running on the CPU                                 7.0    35%
              Waiting                                           12.0    60%
              Ready, but no CPU was free                         1.0     5%

            Where the thread waited                               ms          times
              App.Chart.Load                                     7.0    35%       2
                for another thread of the app, the longest one until it ran App.Prices.Refresh
              App.Retry.Wait                                     3.0    15%       1
                for a sleep to end
              Microsoft.UI.Xaml.dll (no symbols)                 1.6     8%       1
                for a file or device, handled by MsMpEng.exe
              Microsoft.UI.Input.dll (no symbols)                0.4     2%       1
                for a lock of Windows' window manager

            WinUI steps with the most waiting                     ms
              MeasureOverride                                   10.6    53%
              Outside these steps                                1.4     7%
            """.Replace("\r\n", "\n"), output);
    }

    [TestMethod]
    public async Task ARowHasTheTimeStackAndWakerOfItsLongestWait()
    {
        var result = await QueryAsync(new("waits", Id: "c1"));

        Assert.AreEqual("frame:1", FakeProfiler.Option(_profiler.Runs.Single(run => run[0] == "latency"), "--interval"));
        var longest = ((WaitRow)result.Rows[0]).Longest;
        // The wait began 4 ms into the frame, which began 12 ms into the recording.
        Assert.AreEqual((16, 5, "UserRequest"), (longest.FromMs, longest.Ms, longest.WaitReason));
        Assert.AreEqual(new WaitWaker(FakeProfiler.Pid, "App.exe", 9, "App.Prices.Refresh", "App.dll"), longest.WokenBy);
        // From the first code outside the kernel to two callers of the app's function.
        Assert.AreSequenceEqual(
            [
                new("NtWaitForSingleObject", "ntdll.dll"), new(null, "coreclr.dll"), new("System.Threading.WaitHandle.WaitOne", "System.Private.CoreLib.dll"),
                new("App.Chart.Load", "App.dll"), new("App.MainPage.OnNavigatedTo", "App.dll"), new(null, "Microsoft.UI.Xaml.dll"),
            ], longest.Stack.ToArray());
    }

    [TestMethod]
    [DataRow("App.dll!App.Page.InitializeComponent|App.dll!App.Page..ctor", "App.Page..ctor", DisplayName = "Not what the XAML compiler wrote")]
    [DataRow("Microsoft.UI.Xaml.dll!0x1|App.dll!App.Shell.Run|App.exe!wWinMain", "Microsoft.UI.Xaml.dll", DisplayName = "Not what ran around the whole frame")]
    [DataRow("user32.dll!GetMessageW|unknown!0x7FF812340000|Microsoft.UI.Xaml.dll!0x1", "?", DisplayName = "C# code without a name")]
    [DataRow("unknown!IL_STUB_PInvoke|dwmcorei.dll!0x1", "dwmcorei.dll", DisplayName = "Not .NET's own helpers")]
    [DataRow("ntdll.dll!NtWaitForSingleObject|coreclr.dll!0x1", "NtWaitForSingleObject")]
    [DataRow("KeWaitForSingleObject", "KeWaitForSingleObject")]
    [DataRow("", "?", DisplayName = "No stack")]
    public async Task AWaitIsListedWhereItSaysMost(string callers, string place)
    {
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution("""
            { "availability": "Available", "sampleIntervalMilliseconds": 1, "samples": 9, "exclusive": [],
              "inclusive": [ { "module": "App.dll", "frame": "App.dll!App.Shell.Run", "samples": 9, "ms": 9, "enclosing": true } ] }
            """, """{ "availability": "Partial" }"""));
        Prepare(Wait("UserRequest", callers.Length == 0 ? [] : ["ntoskrnl.exe!KeWaitForSingleObject", .. callers.Split('|').Where(caller => caller.Contains('!'))]));

        var row = (WaitRow)(await QueryAsync(new("waits", Id: "c1"))).Rows.Single();

        Assert.AreEqual(place, row.Name ?? row.Module);
    }

    [TestMethod]
    [DataRow("UserRequest", FakeProfiler.Pid, null, "another thread of the app")]
    [DataRow("UserRequest", FakeProfiler.Pid, true, "a timer or device", DisplayName = "A device interrupted a thread of the app")]
    [DataRow("UserRequest", 0, null, "a timer or device")]
    [DataRow("UserRequest", 4, null, "Windows")]
    [DataRow("UserRequest", null, null, "another thread, a timer, or a device")]
    [DataRow("WrLpcReply", 900, null, "another program, lsass.exe")]
    [DataRow("WrUserRequest", 900, null, "a window message or input")]
    [DataRow("Executive", 4, null, "a file or device")]
    [DataRow("WrPushLock", 900, null, "a lock inside Windows")]
    [DataRow("WrPageIn", 0, null, "memory that Windows reads from the disk")]
    [DataRow("WrSomethingNew", 0, null, "WrSomethingNew")]
    [DataRow(null, 0, null, "a reason that wasn't recorded")]
    public async Task AWaitSaysInWordsWhatItWasFor(string? reason, int? waker, bool? byInterrupt, string words)
    {
        // The window manager called the app. Only a wait inside it is for its lock.
        Prepare(Wait(reason, ["ntoskrnl.exe!KeWait", "App.dll!App.Page.Load", "win32kfull.sys!xxxDispatchMessage"], waker, byInterrupt));

        var row = (WaitRow)(await QueryAsync(new("waits", Id: "c1"))).Rows.Single();

        Assert.AreEqual(words, row.WaitedFor);
        Assert.AreEqual(waker is > 0 && byInterrupt != true, row.Longest.WokenBy is not null);
    }

    [TestMethod]
    public async Task ARecordingWithoutWaitsSaysHowToRecordThem()
    {
        _capture.Delete(recursive: true);
        _capture = FakeProfiler.CreateCapture();

        var (code, output) = await AnalyzeAsync("--view", "waits", "--id", "c1");

        Assert.AreEqual(0, code);
        Assert.Contains("--profile-waits", output);
        Assert.DoesNotContain("latency", _profiler.Commands);
    }

    [TestMethod]
    public async Task ATimeWithoutSchedulingDataSaysWhy()
    {
        _profiler.Answers["latency"] = _ => new(3, "", "");
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution(FakeProfiler.NoCpu,
            """{ "availability": "Unavailable", "note": "No scheduling coverage was found." }"""));

        var result = await QueryAsync(new("waits", Id: "c1"));

        Assert.AreEqual("No scheduling coverage was found.", result.Unavailable);
        Assert.IsEmpty(result.Rows);
    }

    [TestMethod]
    public async Task ATimeRangeWithoutSchedulingDataSaysWhy()
    {
        // The profiler prints an answer and ends with an error too.
        _profiler.Answers["latency"] = _ => new(3, """
            { "CpuPrecise": { "Availability": "Unavailable", "Note": "The wait lasts until the recording ends.", "RunningMilliseconds": 0,
              "ReadyMilliseconds": 0, "WaitingMilliseconds": 0, "UnknownMilliseconds": 20.5, "Segments": [] }, "CriticalPath": null }
            """, "The wait lasts until the recording ends.");

        for (var asked = 1; asked <= 2; asked++)
        {
            var result = await QueryAsync(new("waits", FromMs: 8, ToMs: 28.5));

            Assert.AreEqual("The wait lasts until the recording ends.", result.Unavailable);
            Assert.IsEmpty(result.Rows);
            Assert.AreEqual(asked, _profiler.Commands.Count(command => command == "latency"));
        }
    }

    [TestMethod]
    public async Task AFrameWithoutWaitsSaysSo()
    {
        Prepare();

        var (code, output) = await AnalyzeAsync("--view", "waits", "--id", "c1");

        Assert.AreEqual(0, code);
        Assert.Contains("The thread didn't wait in this time.", output);
        Assert.DoesNotContain("Nothing in this recording matches", output);
    }

    [TestMethod]
    public async Task WaitsAreAskedForOneFrameOrRegion()
    {
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
        {
            ProfilerQuery.Validate(new("waits"), sortGiven: false);
            return QueryAsync(new("waits"));
        });

        Assert.Contains("--view explain", error.Message);
    }

    [TestMethod]
    public async Task ATimeRangeIsReadOnTheUIThreadOrAnother()
    {
        var (code, output) = await AnalyzeAsync("--view", "waits", "--from-ms", "8", "--to-ms", "28.5");

        Assert.AreEqual(0, code);
        Assert.Contains("From 8.0 to 28.5 ms: 20.5 ms on thread 7\n", output);
        Assert.Contains("App.Chart.Load                                     7.0    34%       2\n", output);
        Assert.DoesNotContain("WinUI steps", output);
        // The session starts 2 ms into the recording.
        Assert.AreSequenceEqual(["--thread", "7", "--from-ms", "6", "--to-ms", "26.5", "--json"], _profiler.Runs.Single(run => run[0] == "latency")[2..]);
        Assert.DoesNotContain("attribution", _profiler.Commands);

        // Both threads' answers are kept.
        foreach (var thread in new uint?[] { null, 9, 9 })
        {
            var waits = (await QueryAsync(new("waits", FromMs: 8, ToMs: 28.5, Thread: thread))).Waits!;
            Assert.AreEqual((null, "range", (int?)thread ?? 7, 8, 28.5), (waits.Id, waits.Kind, waits.ThreadId, waits.FromMs, waits.ToMs));
        }
        Assert.AreEqual(2, _profiler.Commands.Count(command => command == "latency"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => QueryAsync(new("waits", FromMs: 8, ToMs: 8)));
    }

    [TestMethod]
    public async Task WithoutFramesTheThreadOfTheWindowIsTheUIThread()
    {
        _profiler.Answers["frames"] = _ => FakeProfiler.Json("[]");
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => QueryAsync(new("waits", FromMs: 8)));
        Assert.Contains("--thread", error.Message);

        Record(capture => capture.WindowEvidence.Events.Add(new(PerfWindowEventTypes.Observed, 3, 100, 11)));
        Assert.AreEqual(11, (await QueryAsync(new("waits", FromMs: 8))).Waits!.ThreadId);
    }

    [TestMethod]
    [DataRow(PerfStackModes.All, true, "--view cpu or --view waits with --thread 7 --from-ms 650 --to-ms 1500.")]
    [DataRow(PerfStackModes.All, null, "--view cpu with --thread 7 --from-ms 650 --to-ms 1500.")]
    [DataRow(null, null, "--profile-stacks all")]
    public async Task ExplainPointsToTimeThatNoFrameOrRegionCovers(string? stacks, bool? waits, string hint)
    {
        Record(capture =>
        {
            (capture.StopQpc, capture.Stacks, capture.Waits) = (5000, stacks, waits);
            capture.WindowEvidence.Events.AddRange(
            [
                new(PerfWindowEventTypes.ResponseDelayed, 27, 100, 7), new(PerfWindowEventTypes.ResponseRecovered, 38, 100, 7),
                new(PerfWindowEventTypes.ResponseDelayed, 1000, 100, 7), new(PerfWindowEventTypes.ResponseRecovered, 1400, 100, 7),
            ]);
        });
        async Task<string> ListAsync(PerfQueryOptions options) => string.Join(' ', (await QueryAsync(options)).Limitations);

        var all = await ListAsync(new("explain"));
        Assert.Contains("didn't respond from 1000 to 1400 ms", all);
        Assert.Contains(hint, all);
        // A region and a later frame together cover the other time, also when the list leaves them out.
        Assert.DoesNotContain("didn't respond", await ListAsync(new("explain", ToMs: 500, MinFrameMs: 100)));
        Assert.DoesNotContain("didn't respond", await ListAsync(new("explain", Thread: 8)));
    }

    [TestMethod]
    public async Task TheAnswerIsKeptBecauseItTakesTheWholeTraceToFind()
    {
        int Asked() => _profiler.Commands.Count(command => command == "latency");

        await QueryAsync(new("waits", Id: "c1"));
        await QueryAsync(new("waits", Id: "c1"));
        Assert.AreEqual(1, Asked());
        Assert.IsNull(FakeProfiler.Option(_profiler.Runs.Single(run => run[0] == "latency"), "--symbol-path"));

        // More places to look for names can give a better answer.
        await QueryAsync(new("waits", Id: "c1", Symbols: true));
        await QueryAsync(new("waits", Id: "c1", Symbols: true));
        Assert.AreEqual(2, Asked());
        Assert.AreEqual($@"C:\app;srv*{CrashDumpService.SymbolCacheDirectory}*https://msdl.microsoft.com/download/symbols",
            FakeProfiler.Option(_profiler.Runs.Last(run => run[0] == "latency"), "--symbol-path"));
        Assert.DoesNotContain("symbolize", _profiler.Commands);

        // Someone who got the folder without the large trace still has the answer, but can't ask for another one.
        File.Delete(Path.Join(_capture.FullName, "trace.etl"));
        Assert.HasCount(4, (await QueryAsync(new("waits", Id: "c1", SymbolPath: @"D:\pdbs"))).Rows);
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => QueryAsync(new("waits", Id: "r262")));
        Assert.Contains("no trace.etl", error.Message);
        Assert.AreEqual(2, Asked());
    }

    [TestMethod]
    public async Task ACriticalPathShowsWhatIsPartOfWhatAndGivesWayToASmallBudget()
    {
        var steps = Enumerable.Range(1, 40).Select(index => new LatencyPathNode("Wait", $"Step {index}", 900, 910, index, index + 0.5, []));
        Prepare(new LatencyPath([new("Process", "App.exe waits for PriceServer.exe", FakeProfiler.Pid, 7, 0, 12, [.. steps])]),
            Wait("UserRequest", ["App.dll!App.Page.Load"]));

        var (_, output) = await AnalyzeAsync("--view", "waits", "--id", "c1");
        var small = await QueryAsync(new("waits", Id: "c1", MaxBytes: 4096));

        Assert.Contains("""
                      ms     from ms  Critical path
                    12.0        12.0  App.exe waits for PriceServer.exe
                     0.5        13.0    Step 1
            """.Replace("\r\n", "\n"), output);
        Assert.IsTrue(small.ByteBudgetLimited);
        Assert.HasCount(1, small.Rows);
        Assert.IsGreaterThan(1, small.Waits!.CriticalPath!.Count);
    }

    [TestMethod]
    [DataRow(true, "--view waits --id c1")]
    [DataRow(false, "--profile-waits")]
    public async Task ExplainSaysHowToSeeWhatALongWaitWasFor(bool recorded, string hint)
    {
        if (!recorded)
        {
            _capture.Delete(recursive: true);
            _capture = FakeProfiler.CreateCapture();
        }
        async Task<string> ExplainAsync(double notRunning)
        {
            _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution($$"""
                { "availability": "Available", "sampleIntervalMilliseconds": 1, "samples": 9, "onCpuMilliseconds": 9,
                  "notObservedRunningMilliseconds": {{notRunning}}, "exclusive": [], "inclusive": [] }
                """));
            return string.Join(' ', (await QueryAsync(new("explain", Id: "c1"))).Limitations);
        }

        Assert.Contains(hint, await ExplainAsync(notRunning: 11));
        Assert.DoesNotContain(hint, await ExplainAsync(notRunning: 3));
    }

    private void Record(Action<PerfCaptureDocument> configure)
    {
        _capture.Delete(recursive: true);
        _capture = FakeProfiler.CreateCapture(capture =>
        {
            capture.Waits = true;
            configure(capture);
        });
    }

    private static LatencySegment Wait(string? reason, List<string> stack, int? waker = 0, bool? byInterrupt = null) =>
        new("Waiting", 1, 2, reason, waker, waker, waker == 900 ? "lsass.exe" : null, byInterrupt, stack, null);

    private void Prepare(params LatencySegment[] segments) => Prepare(null, segments);

    private void Prepare(LatencyPath? path, params LatencySegment[] segments) =>
        _profiler.Answers["latency"] = _ => FakeProfiler.Json(JsonSerializer.Serialize(
            new LatencyAnswer(new(18, 0, 2, 0, [.. segments]), path), ProfilerAnswersContext.Default.LatencyAnswer));
}
