// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>The views of <c>winapp perf analyze</c> that WinUI Profiler answers, with a profiler that gives prepared answers.</summary>
[TestClass]
[DoNotParallelize]
public class PerfProfilerViewTests : BaseCommandTests
{
    private readonly FakeProfiler _profiler = new();
    private DirectoryInfo _capture = null!;

    protected override IServiceCollection ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IProcessRunner>(_profiler);

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        _capture = FakeProfiler.CreateCapture();
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
    }

    [TestCleanup]
    public void RemoveCapture()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        _capture.Delete(recursive: true);
    }

    private Task<ProfilerResult> QueryAsync(PerfQueryOptions options) =>
        GetRequiredService<ProfilerQuery>().ExecuteAsync(_capture.FullName, options, json: true, TestContext.CancellationToken);

    private async Task<(int Code, string Output)> AnalyzeAsync(params string[] options)
    {
        var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["analyze", _capture.FullName, .. options]);
        return (code, TestAnsiConsole.Output.Replace("\r\n", "\n"));
    }

    [TestMethod]
    public async Task LaunchListsStepsFromTheProcessStartAndNamesTheFirstFrameLikeOtherViews()
    {
        var (code, output) = await AnalyzeAsync("--view", "launch");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Launch, from process start                ms       +ms
              Process created                        0.0          
              XAML init                              4.0       4.0
              First layout done                  1,430.3   1,426.3   <- longest step
            Not in this recording: UI responsive
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--id c1\n", output);

        var result = await QueryAsync(new("launch", Limit: 100));
        // The process started 1 ms before the session, which starts 2 ms after the recording was ready.
        Assert.AreEqual(1, result.Launch!.FromMs);
        Assert.AreEqual(5, ((LaunchStepRow)result.Rows[1]).TimeMs);
    }

    [TestMethod]
    public async Task LaunchIsRefusedForARecordingThatMissedIt()
    {
        _capture.Delete(recursive: true);
        _capture = FakeProfiler.CreateCapture(capture => capture.Mode = PerfProfileModes.Attach);

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => QueryAsync(new("launch")));

        Assert.Contains("--profile-mode elevated", error.Message);
        Assert.IsEmpty(_profiler.Runs);
    }

    [TestMethod]
    [DataRow("c1", "--tick", "1")]
    [DataRow("f1", "--tick", "1")]
    [DataRow("f2", "--tick", "2")]
    [DataRow("r262", "--region", "262")]
    public async Task ExplainAsksForTheFrameOrRegionTheIdNames(string id, string option, string number)
    {
        var result = await QueryAsync(new("explain", Id: id));

        Assert.AreEqual(number, FakeProfiler.Option(_profiler.Runs[^1], option));
        Assert.AreEqual("attribution", _profiler.Runs[^1][0]);
        Assert.AreEqual(id == "f1" ? "c1" : id, result.Explain!.Id);
    }

    [TestMethod]
    public async Task ExplainRowsAddUpToTheWholeFrame()
    {
        var result = await QueryAsync(new("explain", Id: "c1"));

        var rows = result.Rows.Cast<StepTimeRow>().ToArray();
        Assert.AreSequenceEqual(["MeasureOverride", "RenderWalk", "Outside these steps"], rows.Select(row => row.Name).ToArray());
        Assert.AreEqual(result.Explain!.DurationMs, rows.Sum(row => row.Ms));
        Assert.AreEqual(100, rows.Sum(row => row.Percent!.Value), 0.001);
        Assert.AreEqual(12, result.Range.FromMs);
        Assert.IsTrue(result.Explain.FirstFrame);
        Assert.Contains("only their start or their end", string.Join(' ', result.Limitations));
    }

    [TestMethod]
    public async Task ExplainWithoutAnIdListsTheLongestFirst()
    {
        var all = await QueryAsync(new("explain"));
        Assert.AreSequenceEqual(["r262", "c1", "f2"], all.Rows.Cast<IntervalRow>().Select(row => row.Id).ToArray());

        var late = await QueryAsync(new("explain", FromMs: 33));
        Assert.AreEqual("f2", ((IntervalRow)late.Rows.Single()).Id);

        var slow = await QueryAsync(new("explain", MinFrameMs: 22));
        Assert.AreEqual("r262", ((IntervalRow)slow.Rows.Single()).Id);
    }

    [TestMethod]
    public async Task RegionsListTheirContentOnlyWhenAsked()
    {
        var all = await QueryAsync(new("regions"));
        Assert.AreSequenceEqual(["create-graphics-device", "region"], all.Rows.Select(row => row.Kind).ToArray());

        var one = await QueryAsync(new("regions", Id: "r262"));
        Assert.AreSequenceEqual(["region", "operation", "frame"], one.Rows.Select(row => row.Kind).ToArray());
        Assert.AreEqual("c1", one.Rows[2].Id);
    }

    [TestMethod]
    public async Task ALongIdStaysApartFromTheName()
    {
        _profiler.Answers["interesting"] = _ => FakeProfiler.Json("""
            [ { "Type": "Region", "Name": "Region of Interest", "ThreadId": 7, "StartMilliseconds": 5, "StopMilliseconds": 30, "Trigger": "Frame::Navigating", "RegionId": 1305380, "TickId": null, "DurationMilliseconds": 25 } ]
            """);

        var (_, output) = await AnalyzeAsync("--view", "regions");

        Assert.Contains("  r1305380 Frame::Navigating                    25.0", output);
    }

    [TestMethod]
    public async Task ObjectsFilterByTypeAndNameAndShowTheEventsOfOne()
    {
        var buttons = await QueryAsync(new("objects", Type: "button"));
        Assert.AreEqual("o17", buttons.Rows.Single().Id);
        var visuals = await QueryAsync(new("objects", Family: "visual"));
        Assert.AreEqual("o30", visuals.Rows.Single().Id);

        var one = await QueryAsync(new("objects", Id: "o17", Limit: 1));
        Assert.AreEqual("0x22E8262F400", one.Object!.Address);
        Assert.AreEqual(14, ((RawEventRow)one.Rows.Single()).TimeMs);
        Assert.AreEqual((9, 1), (one.Total, one.NextOffset));

        await QueryAsync(new("objects", Element: "0x22E8262F400"));
        Assert.AreEqual("2398779274240", FakeProfiler.Option(_profiler.Runs[^1], "--address"));
    }

    [TestMethod]
    public async Task RawEventsStartWithCountsAndThenAskForOnePage()
    {
        var counts = await QueryAsync(new("raw-events"));
        Assert.AreSequenceEqual([700, 40, 3], counts.Rows.Cast<EventCountRow>().Select(row => row.Count).ToArray());

        var events = await QueryAsync(new("raw-events", Limit: 1, Offset: 5, Thread: 7, FromMs: 12, Family: "xaml", Filter: "Parse"));
        Assert.AreSequenceEqual(["--thread", "7", "--from-ms", "10", "--bucket", "xaml", "--filter", "Parse", "--offset", "5", "--count", "1", "--json"],
            _profiler.Runs[^1][2..]);
        var row = (RawEventRow)events.Rows.Single();
        // Two fields of one name both stay.
        Assert.AreSequenceEqual(["Id", "Id#2"], row.Fields!.Keys.ToArray());
        Assert.AreEqual("o21", row.Objects!.Single().Id);
        Assert.AreEqual((800, 6), (events.Total, events.NextOffset));
    }

    [TestMethod]
    public async Task LongEventTextsAreCutSoThatTheyLeaveRoom()
    {
        _profiler.Answers["events"] = _ => FakeProfiler.Json($$"""
            { "Total": 1, "Events": [ { "Event": { "RelativeMilliseconds": 1, "ThreadId": 7, "Name": "PropertyChanged",
              "Fields": [ { "Name": "Value", "Value": "{{new string('x', 9000)}}" } ] } } ] }
            """);

        var row = (RawEventRow)(await QueryAsync(new("raw-events", Id: "c1", MaxBytes: 4096))).Rows.Single();

        Assert.AreEqual(501, row.Fields!["Value"].GetString()!.Length);
    }

    [TestMethod]
    public async Task TheRecordingIsReadOnceUntilTheProfilerChanges()
    {
        await QueryAsync(new("launch"));
        await QueryAsync(new("explain"));
        await QueryAsync(new("regions"));
        Assert.AreSequenceEqual(["record", "launch", "frames", "interesting"], _profiler.Commands.ToArray());
        var record = _profiler.Runs[0];
        var target = PerfCaptureDocument.Load(_capture.FullName).Target!;
        Assert.AreEqual(Path.Join(_capture.FullName, "trace.etl"), record[1]);
        Assert.AreEqual(target.CreationUtc.ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture),
            FakeProfiler.Option(record, "--creation-time"));

        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory, "newer-build"));
        await QueryAsync(new("launch"));

        Assert.AreSequenceEqual(["record", "launch", "frames"], _profiler.Commands.Skip(4).ToArray());
        Assert.HasCount(1, _capture.GetDirectories("profiler*"));
    }

    [TestMethod]
    public async Task ASharedRecordingWithoutItsTraceStillAnswers()
    {
        await QueryAsync(new("launch"));
        File.Delete(Path.Join(_capture.FullName, "trace.etl"));

        var result = await QueryAsync(new("explain", Id: "c1"));

        Assert.AreEqual("c1", result.Explain!.Id);
        Assert.AreEqual(1, _profiler.Commands.Count(command => command == "record"));
    }

    [TestMethod]
    public async Task AFailedReadLeavesTheCaptureAsItWas()
    {
        var before = _capture.GetFileSystemInfos().Select(item => item.Name).ToArray();
        _profiler.Answers["record"] = _ => new(3, "", "The trace is damaged.");

        var error = await Assert.ThrowsExactlyAsync<ProfilerException>(() => QueryAsync(new("explain")));

        Assert.Contains("The trace is damaged.", error.Message);
        Assert.AreSequenceEqual(before.Append(".profiler.lock").Append(".analysis.lock").Distinct().ToArray(),
            _capture.GetFileSystemInfos().Select(item => item.Name).ToArray(), SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task AProfilerFolderWithForeignFilesIsNeverReplaced()
    {
        await QueryAsync(new("explain"));
        var foreign = Path.Join(_capture.FullName, "profiler", "notes.txt");
        File.WriteAllText(foreign, "mine");

        await Assert.ThrowsExactlyAsync<IOException>(() => QueryAsync(new("explain")));

        Assert.AreEqual("mine", File.ReadAllText(foreign));
    }

    [TestMethod]
    public async Task DroppedEventsMakeTheAnswerPartial()
    {
        _profiler.Answers["record"] = _ => FakeProfiler.Json(FakeProfiler.Record(dropped: "12", completeFrom: "20"));

        var (stdout, stderr, code) = await RunJsonAsync("--view", "explain");

        Assert.AreEqual(1, code);
        using var error = JsonDocument.Parse(stderr);
        Assert.AreEqual("partial_data", error.RootElement.GetProperty("code").GetString());
        using var result = JsonDocument.Parse(stdout);
        Assert.Contains("Events before 20 ms are missing", result.RootElement.GetProperty("coverage").GetProperty("reasons").ToString());
        Assert.AreEqual(3, result.RootElement.GetProperty("rows").GetArrayLength());
    }

    [TestMethod]
    [DataRow("launch", "--id", "c1")]
    [DataRow("launch", "--filter", "x")]
    [DataRow("explain", "--id", "l2")]
    [DataRow("explain", "--id", "c1", "--thread", "7")]
    [DataRow("explain", "--sort", "self")]
    [DataRow("explain", "--from-marker", "nowhere")]
    [DataRow("regions", "--id", "c1")]
    [DataRow("objects", "--family", "button")]
    [DataRow("objects", "--id", "17")]
    [DataRow("objects", "--id", "o17", "--type", "Button")]
    [DataRow("raw-events", "--family", "xaml")]
    [DataRow("raw-events", "--id", "c1", "--from-ms", "1")]
    [DataRow("explain", "--limit", "101")]
    [DataRow("summary", "--filter", "x")]
    public async Task OptionsThatDoNotFitAreRefusedBeforeAnythingRuns(string view, params string[] options)
    {
        var (stdout, stderr, code) = await RunJsonAsync(["--view", view, .. options]);

        Assert.AreEqual((1, ""), (code, stdout));
        using var error = JsonDocument.Parse(stderr);
        Assert.AreEqual("invalid_arguments", error.RootElement.GetProperty("code").GetString());
        Assert.IsEmpty(_profiler.Runs);
    }

    [TestMethod]
    [DataRow("explain", "c99", "is not a frame of this recording")]
    [DataRow("explain", "r1", "is not a region of this recording")]
    public async Task UnknownIdsSayWhereToFindOthers(string view, string id, string message)
    {
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => QueryAsync(new(view, Id: id)));

        Assert.Contains(message, error.Message);
        Assert.Contains("--view", error.Message);
    }

    [TestMethod]
    [DataRow(null, 4d, "already running when the recording began")]
    [DataRow(4d, null, "still running when the recording ended")]
    public async Task AFrameTheRecordingCutsOffIsListedLastAndNotExplained(double? start, double? end, string message)
    {
        _profiler.Answers["frames"] = _ => FakeProfiler.Json($$"""
            [ { "FrameId": 1, "ThreadId": 7, "FrameNumber": 1, "Drawn": true, "StartMilliseconds": {{start?.ToString() ?? "null"}}, "EndMilliseconds": {{end?.ToString() ?? "null"}}, "Events": 3, "Slow": false, "TickMilliseconds": null },
              { "FrameId": 2, "ThreadId": 7, "FrameNumber": 2, "Drawn": true, "StartMilliseconds": 10, "EndMilliseconds": 30, "Events": 800, "Slow": true, "TickMilliseconds": 20 } ]
            """);

        var list = await QueryAsync(new("explain"));
        var cut = list.Rows.OfType<IntervalRow>().Last();
        Assert.AreEqual(("f1", null), (cut.Id, cut.DurationMs));
        Assert.AreEqual(start + 2, cut.FromMs);
        Assert.AreEqual(end + 2, cut.ToMs);

        // It lasted from the beginning or to the end of the recording.
        var part = await QueryAsync(start is null ? new("explain", FromMs: 0, ToMs: 1) : new("explain", FromMs: 40, ToMs: 45));
        Assert.AreEqual("f1", part.Rows.Cast<IntervalRow>().Single().Id);

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => QueryAsync(new("explain", Id: "f1")));
        Assert.Contains(message, error.Message);
        Assert.DoesNotContain("attribution", _profiler.Commands);
    }

    [TestMethod]
    public void FramesMatchByThreadAndTimeOnly()
    {
        static FrameAnswer Frame(long id, int thread, double? start, double? end = null) => new(id, thread, id, true, start, end ?? start + 5, 1, false, 5);
        static PerfCall Call(string id, uint thread, double? start, double? end = null) =>
            new(id, "Frame", "frames", thread, null, null, null, null, start, end ?? start + 5, 5, 5, "complete");

        var ids = ProfilerFrames.Match(
            [Frame(1, 7, 10), Frame(2, 8, 10), Frame(3, 7, 50), Frame(4, 7, 80), Frame(5, 7, 80.1), Frame(6, 7, null, 3)],
            [Call("c0", 7, null, 103), Call("c1", 7, 110.2), Call("c2", 7, 149.9), Call("c3", 7, 150.1), Call("c4", 7, 180)],
            session => session + 100);

        // Frame 2 is on another thread, 3 has two candidates, and 4 and 5 claim the same call.
        // The recording has only the end of frame 6.
        Assert.AreSequenceEqual([new KeyValuePair<long, string>(1, "c1"), new(6, "c0")], ids.OrderBy(pair => pair.Key).ToArray());
    }

    private async Task<(string Stdout, string Stderr, int Code)> RunJsonAsync(params string[] options)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["analyze", _capture.FullName, .. options, "--json"]);
            return (stdout.ToString(), stderr.ToString(), code);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
