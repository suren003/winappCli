// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary><c>winapp perf compare</c>, with a profiler that gives prepared answers.</summary>
[TestClass]
[DoNotParallelize]
public class PerfCompareTests : BaseCommandTests
{
    private readonly FakeProfiler _profiler = new();
    private readonly Dictionary<string, (double LayoutMs, double MeasureMs)> _recordings = new(StringComparer.OrdinalIgnoreCase);

    protected override IServiceCollection ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IProcessRunner>(_profiler);

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        _profiler.Answers["launch"] = args => FakeProfiler.Json(FakeProfiler.Launch(Recording(args).LayoutMs));
        _profiler.Answers["attribution"] = args => FakeProfiler.Json(FakeProfiler.Attribution(Recording(args).MeasureMs));
        _profiler.Answers["compare-runs"] = _ => FakeProfiler.Json(FakeProfiler.CompareRuns((1, 20, 20, 20, 20), (1, 16, 16, 16, 16)));
        _profiler.Answers["snapshot diff"] = _ => FakeProfiler.Json(FakeSnapshots.Diff());
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
    }

    [TestCleanup]
    public void RemoveRecordings()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        foreach (var folder in _recordings.Keys)
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The prepared times of the recording whose session the profiler was asked about.</summary>
    private (double LayoutMs, double MeasureMs) Recording(string[] arguments) =>
        _recordings.Single(recording => arguments[1].StartsWith(recording.Key, StringComparison.OrdinalIgnoreCase)).Value;

    /// <param name="layoutMs">When the app reached its last launch step.</param>
    /// <param name="measureMs">How long the biggest part of its first frame took.</param>
    private string Record(double layoutMs = 1430.26, double measureMs = 12, Action<PerfCaptureDocument>? configure = null)
    {
        var folder = FakeProfiler.CreateCapture(configure).FullName;
        _recordings.Add(folder, (layoutMs, measureMs));
        return folder;
    }

    private string Snapshot(string name)
    {
        var path = Path.Join(_tempDirectory.FullName, name);
        File.WriteAllText(path, "a snapshot");
        return path;
    }

    private Task<CompareResult> QueryAsync(CompareRequest request) =>
        GetRequiredService<CompareService>().CompareAsync(request, json: true, TestContext.CancellationToken);

    private async Task<(int Code, string Output)> CompareAsync(params string[] arguments)
    {
        var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["compare", .. arguments]);
        return (code, TestAnsiConsole.Output.Replace("\r\n", "\n"));
    }

    private static CompareRequest Runs(string[] before, string[] after, string[]? beforeIds = null, string[]? afterIds = null) =>
        new(before, after, beforeIds ?? [], afterIds ?? []);

    [TestMethod]
    public async Task TwoLaunchesShowWhichStepsAndWhichPartsOfTheFirstFrameChanged()
    {
        var (code, output) = await CompareAsync(Record(), Record(layoutMs: 1000.26, measureMs: 8));

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Launch: 1,430.3 ms before, 1,000.3 ms after, 430.0 ms faster (-30%)
            First frame: 20.0 ms before, 16.0 ms after, 4.0 ms faster (-20%)
            Warning: With only one recording on a side, the difference may be chance.
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("""
            Launch, from Process created          before ms   after ms  change ms       %
              XAML init                                 4.0        4.0        0.0
              First layout done                     1,426.3      996.3     -430.0    -30%
              Total                                 1,430.3    1,000.3     -430.0    -30%

            Where the first frame's time went     before ms   after ms  change ms       %
              MeasureOverride                          12.0        8.0       -4.0    -33%
              RenderWalk                                5.0        5.0        0.0
              Outside these steps                       3.0        3.0        0.0
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--view explain --id c1\n", output);
    }

    [TestMethod]
    public async Task SeveralRecordingsAreComparedByTheirMedians()
    {
        _profiler.Answers["compare-runs"] = _ => FakeProfiler.Json(FakeProfiler.CompareRuns((3, 18, 20, 48, 48), (2, 16, 17, 18, 18)));
        string[] before = [Record(1400, 40), Record(1000, 12), Record(1100, 10)];
        string[] after = [Record(1500, 8), Record(1300, 10)];

        var (code, output) = await CompareAsync(["--before", .. before, "--after", .. after]);

        Assert.AreEqual(0, code);
        Assert.Contains("Launch: median 1,100.0 ms before, 1,400.0 ms after, 300.0 ms slower (+27%)\n", output);
        Assert.DoesNotContain("chance", output);
        Assert.Contains("""
            All recordings of a side, ms           lowest     median    highest        P95
              Launch before                       1,000.0    1,100.0    1,400.0    1,400.0
              Launch after                        1,300.0    1,400.0    1,500.0    1,500.0
              First frame before                     18.0       20.0       48.0       48.0
              First frame after                      16.0       17.0       18.0       18.0
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("  MeasureOverride                          12.0        9.0       -3.0    -25%\n", output);

        // Each frame follows its session, as the profiler wants it.
        var arguments = _profiler.Runs.Single(run => run[0] == "compare-runs");
        string[] sides = ["before", "before", "before", "after", "after"];
        Assert.HasCount(22, arguments);
        foreach (var (index, folder) in before.Concat(after).Index())
        {
            var selector = arguments[(1 + 4 * index)..(5 + 4 * index)];
            Assert.AreSequenceEqual(["--" + sides[index], selector[1], $"--{sides[index]}-tick", "1"], selector);
            Assert.StartsWith(folder, selector[1]);
        }
    }

    [TestMethod]
    public async Task IdsNameTheRegionOrFrameOfEachRecording()
    {
        // Such a recording has no launch.
        static void Attached(PerfCaptureDocument capture)
        {
            capture.Mode = PerfProfileModes.Attach;
            capture.StartupCoverage = "attached; startup not recorded";
        }
        var (before, after) = (Record(configure: Attached), Record(configure: Attached));

        var regions = await QueryAsync(Runs([before], [after], ["r262"], ["r262"]));

        Assert.IsNull(regions.Launch);
        Assert.AreEqual("region", regions.Interval!.Kind);
        Assert.AreEqual("WXM::InitializeForCurrentThread", regions.Interval.Name);
        Assert.AreEqual("262", FakeProfiler.Option(_profiler.Runs[^1], "--before-region"));

        // The profiler compares only different recordings, but winapp can calculate the same.
        _profiler.Runs.Clear();
        var frames = await QueryAsync(Runs([before], [before], ["c1"], ["f2"]));

        Assert.AreEqual("frame", frames.Interval!.Kind);
        Assert.AreEqual(20, frames.Interval.Before!.MedianMs);
        Assert.AreEqual(800, frames.Interval.BeforeEvents);
        Assert.DoesNotContain("compare-runs", _profiler.Commands);
    }

    [TestMethod]
    public async Task DifferentOptionsOfTheRecordingsAreNamed()
    {
        var before = Record(configure: capture => (capture.ProcessName, capture.Stacks, capture.Runtime) =
            ("App", "all", new("test", "3.2.3.2609 (build 1)", null, null)));
        var after = Record(configure: capture => (capture.ProcessName, capture.Waits, capture.DebuggerAttached, capture.WinUIFolder,
            capture.Runtime) = ("OtherApp", true, true, @"D:\out", new("test", "3.2.4.0 (build 2)", null, null)));

        var warnings = (await QueryAsync(Runs([before], [after]))).Warnings;

        Assert.AreSequenceEqual(
        [
            "These are different apps. Before: App. After: OtherApp.",
            "CPU functions were recorded in some of them only, which slows the app down. Before: yes. After: no.",
            "Thread waits were recorded in some of them only, which slows the app down. Before: no. After: yes.",
            "A debugger was attached in some of them only, which slows the app down. Before: no. After: yes.",
            "The app ran with your own WinUI DLLs in some of them only, which slows its launch down. Before: no. After: yes.",
            "The WinUI versions differ. Before: 3.2.3.2609. After: 3.2.4.0.",
        ], warnings.Skip(1));
    }

    [TestMethod]
    public async Task AnIncompleteRecordingMakesTheExitCode1()
    {
        var after = Record(configure: capture => capture.EventsLost = 5);

        var (code, output) = await CompareAsync(Record(), after);

        Assert.AreEqual(1, code);
        Assert.Contains("Launch: ", output);
        var coverage = (await QueryAsync(Runs([Record()], [after]))).Coverage;
        Assert.IsFalse(coverage.Complete);
        Assert.StartsWith(after + ": ", coverage.Reasons.Single());
    }

    [TestMethod]
    public async Task RecordingsThatCannotBeComparedAreRefusedWithTheReason()
    {
        var recording = Record();
        var attached = Record(configure: capture => capture.Mode = PerfProfileModes.Attach);
        var running = Record(configure: capture => capture.State = "capturing");

        await RefusedAsync(Runs([recording], [attached]), attached + " was recorded after the app had started", "--before-id and --after-id");
        await RefusedAsync(Runs([recording], [running]), running + " is still being recorded", "winapp perf stop");
        await RefusedAsync(Runs([recording], [recording]), "are the same recording");
        await RefusedAsync(Runs([recording], [attached], ["c1"]), "one ID for each recording");
        await RefusedAsync(Runs([recording], [attached], ["c1"], ["r262"]), "A frame can't be compared with a region.");
        await RefusedAsync(Runs([recording], [attached], ["c1"], ["17"]), "'17' is not the ID of a frame");
        await RefusedAsync(Runs([recording], [recording], ["c1"], ["c1"]), $"c1 of {recording} is given more than once.");
        await RefusedAsync(Runs([recording], [attached], ["c1"], ["c9"]), attached + ": ", "c9");
        await RefusedAsync(Runs([recording], [Snapshot("one.json")]), "A recording can't be compared with a snapshot file.");
        await RefusedAsync(Runs([recording], [_tempDirectory.FullName]), "it has no capture.json");
        await RefusedAsync(Runs([recording], [recording + "-2"]), "There is no recording or snapshot file at");
        await RefusedAsync(Runs([recording], [attached]) with { Family = "xaml" }, "are for comparing two snapshot files");
    }

    private async Task RefusedAsync(CompareRequest request, params string[] parts)
    {
        var error = await Assert.ThrowsAsync<Exception>(() => QueryAsync(request));
        foreach (var part in parts)
        {
            Assert.Contains(part, error.Message);
        }
    }

    [TestMethod]
    public async Task SnapshotsShowWhatChangedInTreeOrder()
    {
        var (before, after) = (Snapshot("one.json"), Snapshot("two.json"));

        var (code, output) = await CompareAsync(before, after);

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Elements: 9 before, 10 after
              2 added, 1 removed, 1 with other property values, 1 moved, 1 reordered, 5 unchanged

            before  after   Element
            3       3       TextBlock, in Button RunScroll (2)
                              text: Run -> Run again
            6               TextBlock "Old quote", in ListView Quotes (5), removed
            8       5       ListViewItem, in ListView Quotes (4), place 3 -> 1
                    8       ListViewItem New, in ListView Quotes (4), added with 1 element inside it
            4       10      Border, in ListView Quotes (4), moved from Button RunScroll (2)
            """.Replace("\r\n", "\n"), output);
        Assert.Contains($"Next: winapp perf compare {before} {after} --element 3 --side after\n", output);
        Assert.AreSequenceEqual(
            ["snapshot", "diff", before, after, "--tree", "xaml", "--changes", "all", "--properties", "all", "--json"],
            _profiler.Runs[^1]);
    }

    [TestMethod]
    [DataRow("added,removed", "6> >8 >9")]
    [DataRow("unchanged", "1>1 2>2 5>4 9>6 7>7")]
    [DataRow("all", "1>1 2>2 3>3 5>4 6> 8>5 9>6 7>7 >8 >9 4>10")]
    public async Task ChangesChoosesTheElementsButNotTheirCounts(string changes, string ids)
    {
        var result = await QueryAsync(Runs([Snapshot("one.json")], [Snapshot("two.json")]) with { Changes = changes });

        Assert.AreEqual(ids, string.Join(' ', result.Rows.Cast<NodeDifferenceRow>().Select(row => $"{row.BeforeId}>{row.AfterId}")));
        Assert.AreEqual(5, result.Changes!.Unchanged);
    }

    [TestMethod]
    // WinUI gave the border another object. What is inside it didn't move.
    [DataRow("Grid#1 ( Border#2 ( Button#3 ) )", "Grid#1 ( Border#4 ( Button#3 ) )", "2>2 replaced")]
    // The second text has the object that the first one had.
    [DataRow("Grid#1 ( TextBlock#2 'A' Border#3 ( TextBlock#4 'B' ) )", "Grid#1 ( TextBlock#5 'A' Border#3 ( TextBlock#2 'B' ) )", "2>2 replaced, 4>4 replaced")]
    // The same with other values. Then it is a change that is shown.
    [DataRow("Grid#1 ( TextBlock#2 'A' )", "Grid#1 ( TextBlock#3 'B' )", "2>2 properties replaced")]
    // An element that takes along what is inside it did move, whatever else changed.
    [DataRow("Grid#1 ( Border#2 ( Button#3 'A' ( TextBlock#4 ) ) Border#5 )", "Grid#1 ( Border#2 Border#5 ( Button#3 'B' ( TextBlock#4 ) ) )", "3>4 properties moved")]
    // The rows of a list were scrolled. The new one isn't the one that is gone.
    [DataRow("Grid#1 ( TextBlock#2 'A' TextBlock#3 'B' TextBlock#4 'C' )", "Grid#1 ( TextBlock#3 'B' TextBlock#4 'C' TextBlock#5 'D' )", "2> removed, >4 added")]
    // Neither an added nor a moved row reorders the others.
    [DataRow("Grid#1 ( TextBlock#2 'A' TextBlock#3 'A' TextBlock#4 'A' )", "Grid#1 ( TextBlock#5 'A' TextBlock#4 'A' TextBlock#2 'A' TextBlock#3 'A' )", ">2 added, 4>3 reordered")]
    public async Task ElementsAreRecognizedWhenWinuiGaveThemOtherObjects(string before, string after, string changes)
    {
        _profiler.Answers["snapshot diff"] = _ => FakeProfiler.Json(FakeSnapshots.Diff(before, after));
        var request = Runs([Snapshot("one.json")], [Snapshot("two.json")]);

        var rows = (await QueryAsync(request with { Changes = "added,removed,properties,moved,reordered,replaced" })).Rows.Cast<NodeDifferenceRow>();

        Assert.AreEqual(changes, string.Join(", ", rows.Select(row => $"{row.BeforeId}>{row.AfterId} {string.Join(' ', row.Changes)}")));
        // For most elements another object says nothing, so without other changes they aren't shown by default.
        Assert.AreSequenceEqual(rows.Where(row => row.Changes is not ["replaced"]).Select(row => row.AfterId),
            (await QueryAsync(request)).Rows.Cast<NodeDifferenceRow>().Select(row => row.AfterId));
    }

    [TestMethod]
    public async Task OneElementHasAllItsProperties()
    {
        var (before, after) = (Snapshot("one.json"), Snapshot("two.json"));

        var changed = (await QueryAsync(Runs([before], [after]) with { Element = "3", Side = "before" })).Node!;

        Assert.AreSequenceEqual(["text", "opacity", "height"], changed.Properties.ConvertAll(property => property.Name));
        Assert.AreSequenceEqual([true, false, false], changed.Properties.ConvertAll(property => property.Changed));
        Assert.AreSequenceEqual(["1", "2"], changed.Parents.ConvertAll(parent => parent.AfterId));

        var (code, output) = await CompareAsync(before, after, "--element", "8", "--side", "after");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            ListViewItem New, element 8 after: added
              Inside      Grid (1) > ListView Quotes (4)
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("  height                  Auto\n", output);
        Assert.Contains("""
              1 added

            before  after   Element
                    9       TextBlock "New quote", in ListViewItem New (8), added
            """.Replace("\r\n", "\n"), output);
    }

    [TestMethod]
    public async Task ResourceCountsShowWhatWinuiMadeInBetween()
    {
        _profiler.Answers["snapshot diff"] = _ => FakeProfiler.Json(FakeSnapshots.Diff(FakeSnapshots.ChangedCounts));
        var request = Runs([Snapshot("one.json")], [Snapshot("two.json")]);

        var result = await QueryAsync(request);

        Assert.AreEqual(new("WinUI.D2DBrush", 20, null, null, null), result.Resources!.Objects.Single());
        Assert.AreEqual(new("Memory in use", 1048576, 1000000, -48576, "bytes"), result.Resources.Memory.Single());
        Assert.Contains("within one run", string.Join(' ', result.Limitations));

        _profiler.Answers["snapshot diff"] = _ =>
            FakeProfiler.Json(FakeSnapshots.Diff("""{ "beforeStatus": "available", "afterStatus": "failed", "rows": [] }"""));
        Assert.IsFalse((await QueryAsync(request)).Coverage.Complete);
    }

    [TestMethod]
    public async Task SnapshotsOfOneRecordingShowWhichTexturesCameAndWent()
    {
        var folder = Directory.CreateDirectory(Path.Join(Record(), SnapshotFiles.FolderName)).FullName;
        string[] files = [Path.Join(folder, "one.json"), Path.Join(folder, "two.json")];
        Array.ForEach(files, file => File.WriteAllText(file, "a snapshot"));
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.ChangedGraphics);

        var (code, output) = await CompareAsync(files);

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Textures: 2 before (8,964 KB), 2 after (1,324 KB)
              1 added, 1 removed

             before KB  after KB  Texture
                 8,960            t380, 2048 x 1120, B8G8R8A8_UNORM, removed
                           1,320  t412, 704 x 480, R8G8B8A8_UNORM, added

            Composition objects                         before         after      change
              ColorBrush                                    11            12          +1
            """.Replace("\r\n", "\n"), output);
        Assert.AreSequenceEqual(files, _profiler.Runs[^1][2..4]);
        var part = await QueryAsync(Runs([files[0]], [files[1]]) with { Element = "2", Side = "before" });
        Assert.IsNull(part.Textures);
        Assert.IsNull(part.Composition);

        // An app can have hundreds of small textures.
        var many = string.Concat(Enumerable.Range(1, 22).Select(id =>
            $$"""{ "id": {{id}}, "width": 32, "height": 32, "beforeBytes": null, "afterBytes": {{id * 1024}}, "change": "added" },"""));
        const string First = "{ \"id\": 412";
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.ChangedGraphics.Replace(First, many + First, StringComparison.Ordinal));
        output = (await CompareAsync(files)).Output;
        Assert.Contains("  23 added, 1 removed\n", output);
        Assert.Contains("                   5  t5, 32 x 32, added\n                      and 4 smaller\n", output);
    }

    [TestMethod]
    public async Task SnapshotsThatCannotBeComparedAreRefusedWithTheReason()
    {
        var request = Runs([Snapshot("one.json")], [Snapshot("two.json")]);

        await RefusedAsync(Runs(request.Before, request.Before), "Both files are the same.");
        await RefusedAsync(Runs(request.Before, [request.After[0], Snapshot("three.json")]), "Only two snapshot files");
        await RefusedAsync(request with { BeforeIds = ["c1"], AfterIds = ["c1"] }, "--element and --side");
        await RefusedAsync(request with { Element = "3" }, "--element and --side need each other");
        await RefusedAsync(request with { Element = "s1", Side = "after" }, "--element must be a node's ID");
        await RefusedAsync(request with { Changes = "added,gone" }, "--changes must be all, unchanged, or some of added,removed,properties,moved,reordered,replaced");
        Assert.IsEmpty(_profiler.Runs);

        await RefusedAsync(request with { Element = "99", Side = "after" }, "two.json has no element 99.", request.After[0]);
        _profiler.Answers["snapshot diff"] = _ => new(3, "", "error: Snapshots must belong to the same process ID and creation time.");
        await RefusedAsync(request, "from different runs of the app");
    }

    [TestMethod]
    [DataRow(new double[] { 4, 1, 3, 2 }, 1, 2.5, 4, 4)]
    [DataRow(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 }, 1, 10.5, 19, 20)]
    [DataRow(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21 }, 1, 11, 20, 21)]
    public void StatisticsAreThoseOfTheProfiler(double[] values, double min, double median, double p95, double max) =>
        Assert.AreEqual(new(values.Length, min, median, p95, max), CompareStatistics.Of(values));

    [TestMethod]
    public void LaunchComparesOnlyStepsThatAllRecordingsHave()
    {
        // The second recording has "Window shown" before "XAML init" and a step of its own. Both load a page twice.
        var before = Read(("Start", 0), ("XAML init", 10), ("Window shown", 20), ("Page", 30), ("Page", 60));
        var after = Read(("Start", 0), ("Window shown", 8), ("XAML init", 9), ("Extra", 25), ("Page", 40), ("Page", 90));

        var (difference, totals) = RecordingDifferences.Launch([before], [after]);

        Assert.AreSequenceEqual(["XAML init", "Window shown", "Page", "Page"], difference!.Steps.ConvertAll(step => step.Name));
        Assert.AreSequenceEqual([10d, 10, 10, 30], difference.Steps.ConvertAll(step => step.Before!.MedianMs));
        Assert.AreSequenceEqual([9d, -1, 32, 50], difference.Steps.ConvertAll(step => step.After!.MedianMs));
        Assert.AreSequenceEqual(["Extra"], difference.NotCompared);
        Assert.AreSequenceEqual([60d, 90], totals);
        Assert.IsNull(RecordingDifferences.Launch([before], [Read(("Start", 0), ("Extra", 5))]).Difference);

        static ReadRecording Read(params (string Name, double Ms)[] steps) => new(
            new() { Id = "1", Directory = "", SessionName = "" }, null, new(true, "", 0, null, null, [], []), "", "",
            [.. steps.Select((step, index) => new LaunchStepRow($"l{index + 1}", step.Name, step.Ms, null, step.Ms, 7, 1))], null, null, []);
    }
}
