// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>The views of <c>winapp perf analyze</c> about snapshots, with a profiler that gives prepared answers.</summary>
[TestClass]
[DoNotParallelize]
public class PerfSnapshotViewTests : BaseCommandTests
{
    private readonly FakeProfiler _profiler = new();
    private DirectoryInfo _capture = null!;

    protected override IServiceCollection ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IProcessRunner>(_profiler);

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        _capture = FakeProfiler.CreateCapture(capture => capture.Snapshots =
            [new("snapshot-1", "snapshot-1.json", 10, 14), new("after click", "after click.json", 25, 30)]);
        SaveSnapshot("snapshot-1.json");
        SaveSnapshot("after click.json");
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
    }

    [TestCleanup]
    public void RemoveCapture()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        _capture.Delete(recursive: true);
    }

    private string SaveSnapshot(string name, string text = "a snapshot")
    {
        var path = Path.Join(_capture.CreateSubdirectory("snapshots").FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    private void Change(Action<PerfCaptureDocument> change)
    {
        var capture = PerfCaptureDocument.Load(_capture.FullName);
        change(capture);
        capture.Save();
    }

    private Task<ProfilerResult> QueryAsync(PerfQueryOptions options, string? path = null) =>
        GetRequiredService<ProfilerQuery>().ExecuteAsync(path ?? _capture.FullName, options, json: true, TestContext.CancellationToken);

    private async Task<(int Code, string Output)> AnalyzeAsync(string path, params string[] options)
    {
        var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["analyze", path, .. options]);
        return (code, TestAnsiConsole.Output.Replace("\r\n", "\n"));
    }

    private async Task<string> ErrorAsync(string path, params string[] options)
    {
        var original = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            Assert.AreEqual(1, (await AnalyzeAsync(path, options)).Code);
            return error.ToString().Trim();
        }
        finally
        {
            Console.SetError(original);
        }
    }

    [TestMethod]
    public async Task SnapshotsListsTheNotedOnesAndThenOtherFiles()
    {
        SaveSnapshot("copied.json");

        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "snapshots");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Snapshots                                   at ms  elements  visuals
              s1    snapshot-1                             10         5        3
              s2    after click                            25         5        3
              s3    copied                          not noted         5        3
            """.Replace("\r\n", "\n"), output);
        Assert.Contains($"Next: winapp perf analyze {_capture.FullName} --view tree --id s2\n", output);
        var files = Path.Join(_capture.FullName, "snapshots");
        Assert.Contains($"Compare the last two: winapp perf compare {files}\\snapshot-1.json \"{files}\\after click.json\"\n", output);
        var result = await QueryAsync(new("snapshots"));
        Assert.AreEqual(5, ((SnapshotRow)result.Rows[1]).DurationMs);
        Assert.IsNull(((SnapshotRow)result.Rows[2]).TimeMs);
    }

    [TestMethod]
    public async Task SnapshotsSaysWhichFilesAreMissingOrDamaged()
    {
        File.Delete(Path.Join(_capture.FullName, "snapshots", "snapshot-1.json"));
        SaveSnapshot("after click.json", FakeSnapshots.Damaged);

        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "snapshots");

        Assert.AreEqual(1, code);
        Assert.Contains("  s1    snapshot-1                     The file is missing.\n", output);
        Assert.Contains("  s2    after click                    The file is damaged or not a snapshot.\n", output);
        Assert.DoesNotContain("Next:", output);
        Assert.AreEqual("snapshot-1.json: The file is missing.", (await QueryAsync(new("snapshots"))).Coverage.Reasons[0]);
    }

    [TestMethod]
    public async Task SnapshotsWorksWhileTheRecordingRuns()
    {
        Change(capture => capture.State = "recording");
        var running = await QueryAsync(new("snapshots"));
        Assert.IsTrue(running.StillRecording);
        Assert.HasCount(2, running.Rows);

        Change(capture => capture.Snapshots = null);
        Directory.Delete(Path.Join(_capture.FullName, "snapshots"), recursive: true);
        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "snapshots");
        Assert.AreEqual(0, code);
        Assert.Contains("This recording has no snapshots.\nTake one: winapp perf snapshot ", output);
    }

    [TestMethod]
    [DataRow(null, "s2", "after click.json")]
    [DataRow("s1", "s1", "snapshot-1.json")]
    [DataRow("After Click", "s2", "after click.json")]
    [DataRow("s3", "s3", "copied.json")]
    public async Task TreeShowsTheSnapshotThatIsNamedOrTheNewest(string? id, string expected, string file)
    {
        SaveSnapshot("copied.json");

        var result = await QueryAsync(new("tree", Id: id));

        Assert.AreEqual(expected, result.Snapshot!.Id);
        Assert.AreEqual(Path.Join(_capture.FullName, "snapshots", file), _profiler.Runs.Single()[2]);
    }

    [TestMethod]
    public async Task TreeIndentsNodesByTheirDepth()
    {
        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "tree");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Snapshot s2 (after click) at 25 ms: 5 elements

            ID      Element
            1       Grid  800 x 600
            2         Button RunScroll  159.4 x 32
            3           TextBlock "Run scrolling scenario"  134.9 x 18.6
            4         ListView Quotes  800 x 500
            5           ListViewItem  0 x 0  hidden
            """.Replace("\r\n", "\n"), output);
    }

    [TestMethod]
    public async Task TreeIsReadInPages()
    {
        var (_, output) = await AnalyzeAsync(_capture.FullName, "--view", "tree", "--id", "s1", "--limit", "2", "--offset", "2");

        Assert.Contains("Returned 2/5\n", output);
        Assert.Contains(" --view tree --limit 2 --id s1 --offset 4\n", output);
        var row = (TreeNodeRow)(await QueryAsync(new("tree", Limit: 2, Offset: 2))).Rows[0];
        Assert.AreEqual(("3", 2, "2", 0), (row.Id, row.Depth, row.ParentId, row.Children));
    }

    [TestMethod]
    [DataRow("1,2,4", null, null, 1, null)]
    [DataRow("4,5", "listview", null, null, null)]
    [DataRow("4", "ListView", null, 1, null)]
    [DataRow("4", null, "quote", null, null)]
    [DataRow("2,3", null, null, null, "2")]
    [DataRow("2", null, null, 0, "2")]
    [DataRow("3", "TextBlock", null, null, "2")]
    public async Task TreeFindsNodes(string expected, string? type, string? filter, int? depth, string? element)
    {
        var result = await QueryAsync(new("tree", Type: type, Filter: filter, Depth: depth, Element: element));

        Assert.AreEqual(expected, string.Join(',', result.Rows.Select(row => row.Id)));
    }

    [TestMethod]
    public async Task TreeOfVisualsHasTheirSizes()
    {
        var result = await QueryAsync(new("tree", Family: "composition"));

        Assert.AreEqual("composition", FakeProfiler.Option(_profiler.Runs.Single(), "--tree"));
        var row = (TreeNodeRow)result.Rows[2];
        Assert.AreEqual(("visual", 800d, 500d, true), (row.Kind, row.Width, row.Height, row.Hidden));
    }

    [TestMethod]
    [DataRow("must be 0-64", "tree", "--depth", "65")]
    [DataRow("depth 0-4", "calls", "--depth", "5")]
    [DataRow("must be xaml (elements) or composition (visuals)", "tree", "--family", "layout")]
    [DataRow("must be a node's ID, such as 12", "tree", "--element", "Quotes")]
    [DataRow("visuals have none", "tree", "--family", "composition", "--filter", "Quotes")]
    [DataRow("This snapshot has no element 77.", "tree", "--element", "77")]
    [DataRow("This recording has no snapshot 'before'. List them with --view snapshots.", "tree", "--id", "before")]
    public async Task TreeOptionsThatDoNotFitAreRefused(string expected, string view, params string[] options) =>
        Assert.Contains(expected, await ErrorAsync(_capture.FullName, ["--view", view, .. options]));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ElementShowsWhatIsKnownAboutOneNode(bool popupIsOpen)
    {
        _profiler.Answers["snapshot tree"] = args => FakeProfiler.Json(FakeSnapshots.Tree(FakeProfiler.Option(args, "--tree")!, popup: popupIsOpen));

        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "tree", "--element", "2");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Button RunScroll, element 2
              Inside      Grid (1)
              Visuals     not available in this WinUI version
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("  renderTransform         TranslateTransform, x 0, y -4.5\n", output);
        Assert.Contains("  width                   Auto\n", output);
        Assert.DoesNotContain("snapshot history", string.Join('\n', _profiler.Runs.Select(run => string.Join(' ', run))));
    }

    [TestMethod]
    public async Task ElementNamesItsVisualsWhenWinUITellsThem()
    {
        _profiler.Answers["snapshot tree"] = args => FakeProfiler.Json(FakeSnapshots.Tree(FakeProfiler.Option(args, "--tree")!, linked: true));

        var button = await QueryAsync(new("tree", Element: "2"));
        Assert.AreEqual(new SnapshotNodeReference("2", "Microsoft.UI.Composition.SpriteVisual", null), button.Node!.Matches!.Single());
        Assert.IsEmpty(button.Limitations);

        var text = await QueryAsync(new("tree", Element: "3"));
        Assert.IsEmpty(text.Node!.Matches!);
    }

    [TestMethod]
    public async Task ElementShowsItsEventsWhenAnotherViewHasReadTheRecording()
    {
        _profiler.Answers["snapshot history"] = _ => FakeProfiler.Json("""
            { "status": "available", "objectId": 17, "events": [
                { "relativeMilliseconds": 12, "threadId": 7, "providerName": "Microsoft-Windows-XAML", "name": "FrameworkElement_ApplyTemplate", "frameNumber": 1 } ] }
            """);
        await QueryAsync(new("explain", Id: "c1"));

        var history = (await QueryAsync(new("tree", Element: "2"))).Node!.History!;

        Assert.AreEqual(("o17", 1), (history.Object, history.Events));
        // The session starts 2 ms after the recording was ready.
        Assert.AreEqual(14, history.First.Single().TimeMs);

        _profiler.Answers["snapshot history"] = _ => FakeProfiler.Json("""{ "status": "unavailable", "objectId": null, "events": [] }""");
        var unknown = await QueryAsync(new("tree", Element: "2"));
        Assert.IsNull(unknown.Node!.History);
        Assert.Contains("Look for its type or name with --view objects.", string.Join(' ', unknown.Limitations));
    }

    [TestMethod]
    public async Task TreeResourcesSaysThatThisWinUIVersionHasNoCounts()
    {
        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "tree-resources");

        Assert.AreEqual(0, code);
        Assert.Contains("Resource counts are not available in this WinUI version.\n", output);
        Assert.IsEmpty((await QueryAsync(new("tree-resources"))).Rows);
    }

    [TestMethod]
    public async Task TreeResourcesLeavesOutWhatWinUIDoesNotCount()
    {
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.Counts);

        var rows = (await QueryAsync(new("tree-resources"))).Rows;

        Assert.AreEqual(new ResourceCountRow("WinUI.D2DBrush", 120, null, null), rows[0]);
        Assert.AreEqual(new ResourceCountRow("WinUI.DCompSurfaceWrapper", 9, 7, 2), rows[1]);
        Assert.AreEqual(new AllocatorRow("Allocated so far", 1048576, "bytes"), rows[2]);
        Assert.HasCount(3, rows);
    }

    [TestMethod]
    public async Task TreeResourcesShowsTheTexturesAndObjectsOfThatMoment()
    {
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.Graphics);

        var (code, output) = await AnalyzeAsync(_capture.FullName, "--view", "tree-resources");

        Assert.AreEqual(0, code);
        Assert.Contains($"""
            Snapshot s2 (after click) at 25 ms: 3 textures, at least 8,964 KB

            Textures  size          format                      KB
              t380    2048 x 1120   B8G8R8A8_UNORM           8,960
              t91     32 x 32       A8_UNORM                     4
              t33     256 x 80      B8G8R8A8_UNORM
            Composition objects                             in use
              ContainerVisual                                  207
              type 125                                           6
            What the textures are for: winapp perf analyze {_capture.FullName} --view textures

            The size of 1 of 3 textures isn't known.
            """.Replace("\r\n", "\n"), output);
        var arguments = _profiler.Runs.Single(run => run is ["snapshot", "resources", ..]);
        Assert.AreEqual(Path.Join(_capture.FullName, "snapshots", "after click.json"), arguments[2]);
        Assert.IsNotNull(FakeProfiler.Option(arguments, "--session"));

        // The suggested view needs the recording's folder, also when the snapshot's file was given.
        (code, output) = await AnalyzeAsync(arguments[2], "--view", "tree-resources");
        Assert.AreEqual(0, code);
        Assert.Contains($"What the textures are for: winapp perf analyze {_capture.FullName} --view textures\n", output);
    }

    [TestMethod]
    public async Task TreeResourcesSaysWhatOnlyAdministratorRecordingsHave()
    {
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.GraphicsWithoutAdministrator);

        var result = await QueryAsync(new("tree-resources"));

        Assert.AreEqual(new SnapshotTextureRow("t33", 256, 80, "B8G8R8A8_UNORM", null), result.Rows.Single());
        Assert.AreEqual((1, null, 1), (result.Snapshot!.Textures, result.Snapshot.TextureBytes, result.Snapshot.TexturesWithoutSize));
        Assert.AreSequenceEqual(
            [
                "Only recordings made as administrator tell how much memory a texture takes.",
                "Only recordings made as administrator have composition objects.",
            ], result.Limitations.Take(2).ToArray());
    }

    [TestMethod]
    public async Task TreeResourcesSaysWhyTypesHaveNoNames()
    {
        const string Reason = "DirectComposition only numbers its types. WinUI versions newer than Windows App SDK 2.7.2 tell their names.";
        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.Graphics);
        Assert.DoesNotContain(Reason, (await QueryAsync(new("tree-resources"))).Limitations);

        _profiler.Answers["snapshot resources"] = _ => FakeProfiler.Json(FakeSnapshots.Graphics.Replace("Composition.ContainerVisual", "Native resource type 180", StringComparison.Ordinal));
        Assert.Contains(Reason, (await QueryAsync(new("tree-resources"))).Limitations);
    }

    [TestMethod]
    [DataRow("recording", "is known when the recording has ended.")]
    [DataRow("completed", "isn't known. WinUI Profiler")]
    public async Task TreeResourcesHasTheCountsWhenTheTexturesAreNotKnown(string state, string reason)
    {
        Change(capture => capture.State = state);
        // An older profiler doesn't know the option.
        _profiler.Answers["snapshot resources"] = args => FakeProfiler.Option(args, "--session") is null
            ? FakeProfiler.Json(FakeSnapshots.Counts)
            : new(2, "", "Unknown option --session.");

        var result = await QueryAsync(new("tree-resources"));

        Assert.HasCount(3, result.Rows);
        Assert.StartsWith("Which textures and composition objects the app had " + reason, result.Limitations[0]);
    }

    [TestMethod]
    public async Task ASnapshotFileOutsideARecordingHasOnlyTheTreeViews()
    {
        var file = Path.Join(_tempDirectory.FullName, "before.json");
        File.WriteAllText(file, "a snapshot");

        var (code, output) = await AnalyzeAsync(file);
        Assert.AreEqual(0, code);
        Assert.Contains($"Snapshot {file}: 5 elements\n", output);
        Assert.AreEqual(0, (await AnalyzeAsync(file, "--view", "tree-resources")).Code);
        Assert.Contains("is only known for snapshots of a recording.", (await QueryAsync(new("tree-resources"), file)).Limitations[0]);

        Assert.Contains("A snapshot file has --view tree and --view tree-resources.", await ErrorAsync(file, "--view", "explain"));
        Assert.Contains("Leave it out for a snapshot file.", await ErrorAsync(file, "--id", "s1"));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(await QueryAsync(new("tree"), file), ProfilerResultContext.Default.ProfilerResult));
        Assert.AreEqual(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.IsFalse(json.RootElement.TryGetProperty("captureId", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("range", out _));
    }

    [TestMethod]
    public async Task AFileThatIsNotASnapshotGetsAClearError()
    {
        var file = Path.Join(_tempDirectory.FullName, "package.json");
        File.WriteAllText(file, "{}");
        _profiler.Answers["snapshot tree"] = _ => new(3, "", "Snapshot schemaVersion is missing.");

        Assert.AreEqual($"{file} is damaged, or it isn't a snapshot. winapp perf snapshot saves one.", (await ErrorAsync(file)).Split('\n')[^1].Trim());
    }

    [TestMethod]
    public void FileNamesInCaptureJsonCannotLeaveTheFolder()
    {
        Change(capture => capture.Snapshots = [new("a", @"..\capture.json", 1, 2), new("b", @"C:\other.json", 1, 2), new("c", "x.json:y.json", 1, 2)]);

        var files = SnapshotFiles.Read(PerfCaptureDocument.Load(_capture.FullName));

        Assert.AreSequenceEqual(["after click", "snapshot-1"], files.Select(file => file.Name).Order().ToArray());
        Assert.IsTrue(files.TrueForAll(file => file.Note is null));
    }
}
