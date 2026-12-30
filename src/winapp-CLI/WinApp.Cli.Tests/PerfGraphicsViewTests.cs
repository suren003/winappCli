// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>What <c>winapp perf analyze</c> says about composition objects, textures, and storyboards.</summary>
[TestClass]
[DoNotParallelize]
public class PerfGraphicsViewTests : PerfProfilerTestBase
{
    [TestInitialize]
    public void RecordGraphics() => _profiler.AddGraphics();

    [TestMethod]
    public async Task CompositionObjectsAreCountedPerTypeWithAllTypesOnOnePage()
    {
        var (code, output) = await AnalyzeAsync("--view", "composition");

        Assert.AreEqual(0, code);
        // Only type 180 gets a name. There is a single object of type 164, and WinUI has two names for type 73.
        Assert.Contains("""
            Created by WinUI                                 created
              Surface                                              3
              ContainerVisual                                      2
              SpriteVisual                                         1
              InsetClip                                            1
              ColorBrush                                           1

            DirectComposition's objects                      created  released
              type 180, likely ContainerVisual                     2         1
              type 73                                              2         0
              type 164                                             1         0
              type not recorded                                    0         1
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("isn't a leak", output);
        Assert.Contains("Returned 9/9", output);
    }

    [TestMethod]
    public async Task AFamilyOfCompositionObjectsIsReadOnePageAtATime()
    {
        _profiler.Answers["composition"] = _ => FakeProfiler.Json("""
            { "Total": 9, "Rows": [ { "NativeResourceId": 35, "ResourceType": 180, "CreationMilliseconds": 11, "ReleaseMilliseconds": 28 } ] }
            """);

        var result = await QueryAsync(new("composition", Family: "native", Offset: 4, Limit: 1));

        Assert.AreSequenceEqual(["--view", "native", "--offset", "4", "--count", "1", "--json"], _profiler.Runs[^1][2..]);
        Assert.AreEqual((9, 5), (result.Total, result.NextOffset));
        Assert.AreEqual(new CompositionObjectRow("n35", "native", null, 180, 13, 30, null), result.Rows.Single());
    }

    [TestMethod]
    public async Task OneCompositionObjectIsShownTheWayBothSidesReportedIt()
    {
        _profiler.Answers["composition"] = arguments => FakeProfiler.Json(FakeProfiler.Option(arguments, "--view") == "winui"
            ? """{ "Total": 1, "Rows": [ { "ThreadId": 7, "ResourceName": "Composition.ContainerVisual", "WinUIMilliseconds": 11.1, "NativeResourceId": 35, "ResourceType": 180, "ReleaseMilliseconds": 28 } ] }"""
            : """{ "Total": 1, "Rows": [ { "NativeResourceId": 35, "ResourceType": 180, "CreationMilliseconds": 11, "ReleaseMilliseconds": 28 } ] }""");

        var (code, output) = await AnalyzeAsync("--view", "composition", "--id", "n35");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Composition objects                         created ms  released ms   thread
              n35     type 180                                13.0         30.0
              n35     ContainerVisual                         13.1         30.0        7
            """.Replace("\r\n", "\n"), output);
        foreach (var run in _profiler.Runs.Where(run => run[0] == "composition"))
        {
            Assert.AreEqual("35", FakeProfiler.Option(run, "--resource"));
        }
    }

    [TestMethod]
    public async Task TexturesAreListedByMemoryWithTheElementsTheyHold()
    {
        var (code, output) = await AnalyzeAsync("--view", "textures");

        Assert.AreEqual(0, code);
        // An element with the name of its type isn't called "Image Image".
        Assert.Contains("""
            Textures         size          format                     KB  elements  surfaces
              t374           1024 x 1024   B8G8R8A8_UNORM          4,096        12         3
                Image (o60) x5, Image Thumbnail (o56), Image Thumbnail (o58) and 9 more
              t121           704 x 704     A8_UNORM                  484         1        40
                Button RunScroll (o17) x40
              0x1A609CDAAA0  64 x 64       A8_UNORM                              1         1
                type not recorded (0x1A608856FFF)
            """.Replace("\r\n", "\n"), output);
    }

    [TestMethod]
    public async Task OnlyTexturesOfSeveralElementsAreShared()
    {
        var result = await QueryAsync(new("textures", Family: "shared"));

        Assert.AreEqual("t374", result.Rows.Single().Id);
        Assert.AreEqual(1, result.Total);
    }

    [TestMethod]
    [DataRow("textures", null, "o17", "ElementTextures --count 0 --object 17")]
    [DataRow("textures", null, "0x22E8262F400", "ElementTextures --count 0 --element 0x22E8262F400")]
    [DataRow(null, "t374", null, "ElementTextures --count 0 --texture-object 374")]
    [DataRow(null, "0x1A609CDCEE0", null, "ElementTextures --count 0 --texture 0x1A609CDCEE0")]
    [DataRow("surfaces", null, "o17", "ElementSurfaces --offset 3 --count 2 --object 17")]
    [DataRow("surfaces", "0x1A6085EAEB0", null, "ElementSurfaces --offset 3 --count 2 --surface 0x1A6085EAEB0")]
    public async Task OneElementTextureOrSurfaceIsAskedForByIdOrAddress(string? family, string? id, string? element, string asked)
    {
        await QueryAsync(new("textures", Family: family, Id: id, Element: element, Offset: 3, Limit: 2));

        Assert.AreEqual($"--view {asked} --json", string.Join(' ', _profiler.Runs[^1][2..]));
    }

    [TestMethod]
    public async Task UsesOfATextureSaySinceWhenAndUntilWhat()
    {
        var (code, output) = await AnalyzeAsync("--view", "textures", "--element", "o17");

        Assert.AreEqual(0, code);
        Assert.Contains("""
                 from ms       to ms  texture               size  element
                    12.0        22.0  t121             704 x 704  Button RunScroll (o17), mask, until element unlinked
                    22.0              0x1A609CDAAA0      64 x 64  Button RunScroll (o17), mask
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("Returned 2/2", output);
    }

    [TestMethod]
    public async Task SurfacesAreCountedPerElementMostFirst()
    {
        var (code, output) = await AnalyzeAsync("--view", "textures", "--family", "surfaces");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Elements                                        surfaces  for its   latest size
              Button RunScroll (o17)                               3  mask          82 x 13
              ListView Quotes (o21)                                1  brush      1600 x 400
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--view textures --family surfaces --element o17\n", output);
    }

    [TestMethod]
    public async Task StoryboardsThatStillRanAreListed()
    {
        var (code, output) = await AnalyzeAsync("--view", "animations");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            1 of 3 storyboards still ran when the recording ended.
            The app deleted 1 more while they ran, for example because it closed.

            Running storyboards                        from ms      for ms  animations
              a10     LoadingPulse                        32.0     5,000.0           2  independent, last seen at 1,032.0 ms
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--view animations --id a10\n", output);
    }

    [TestMethod]
    public async Task AStoryboardListsItsAnimationsAndEachEventOnce()
    {
        var (code, output) = await AnalyzeAsync("--view", "animations", "--id", "a10");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Storyboard a10, LoadingPulse: ran for 5,000.0 ms, up to the end of the recording
              a11     animation of LoadingDot.Opacity
              a12     animation Grow of Width

                 time ms  event
                    31.0  begin (not started)
                    32.0  observed (active)
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("Returned 2/2", output);
    }

    [TestMethod]
    [DataRow(499, false)]
    [DataRow(500, true)]
    public async Task AStoryboardWithMoreEventsThanTheProfilerReturnsSaysSo(int events, bool said)
    {
        const string Observed = """{ "Milliseconds": 30, "Source": "StoryboardActivity", "Operation": "Observed", "State": "Active", "Name": "LoadingPulse" }""";
        _profiler.Answers["animations"] = _ => FakeProfiler.Json(
            $$"""{ "Storyboard": null, "Timelines": [], "Records": [ {{string.Join(", ", Enumerable.Repeat(Observed, events))}} ] }""");

        var result = await QueryAsync(new("animations", Id: "a10"));

        Assert.AreEqual(said, result.Limitations.Contains("Only the storyboard's latest events are listed."));
    }

    [TestMethod]
    public async Task AFinishedStoryboardKeepsItsNameAndAnimations()
    {
        _profiler.Answers["animations"] = _ => FakeProfiler.Json("""
            { "Storyboard": null, "Timelines": [ { "TimelineId": 21, "Name": null, "TargetName": "Banner", "PropertyPath": "Opacity", "InCurrentRun": true } ],
              "Records": [ { "Milliseconds": 30, "Source": "StoryboardActivity", "TimelineId": 20, "Operation": "Unregistered", "State": "Filling", "Name": "FadeIn" },
                { "Milliseconds": 31, "Source": "StoryboardActivity", "TimelineId": 20, "Operation": "Destroyed", "State": "Destroyed", "Name": null } ] }
            """);

        var storyboard = (await QueryAsync(new("animations", Id: "a20"))).Storyboard!;

        Assert.AreEqual(("a20", "FadeIn", false), (storyboard.Id, storyboard.Name, storyboard.Running));
        Assert.AreEqual(new("a21", null, "Banner", "Opacity"), storyboard.Animations!.Single());
    }

    [TestMethod]
    [DataRow("composition", "n99", "composition object is n99")]
    [DataRow("textures", "t99", "use texture t99")]
    [DataRow("animations", "a99", "storyboard is a99")]
    public async Task AnUnknownIdSaysWhereToFindOthers(string view, string id, string message)
    {
        _profiler.Answers["composition"] = _profiler.Answers["gpu"] = _ => FakeProfiler.Json("""{ "Total": 0, "Rows": [] }""");

        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => QueryAsync(new(view, Id: id)));

        Assert.Contains(message, error.Message);
        Assert.Contains("--view " + view, error.Message);
    }

    [TestMethod]
    [DataRow("composition", "winui", null, "new composition objects")]
    [DataRow("textures", null, null, "textures and surfaces")]
    [DataRow("textures", null, "t374", "textures and surfaces")]
    [DataRow("animations", null, null, "storyboards")]
    [DataRow("animations", null, "a10", "storyboards")]
    public async Task ARecordingWithoutTheseEventsSaysWhatItNeeds(string view, string? family, string? id, string what)
    {
        foreach (var (name, answer) in new FakeProfiler().Answers)
        {
            _profiler.Answers[name] = answer;
        }
        _profiler.Answers["animations"] = arguments => arguments.Contains("--storyboard")
            ? new(3, "", "No bookkeeping record names storyboard 10.")
            : FakeProfiler.Json("""{ "Storyboards": 0, "DestroyedWhileActive": 0, "Active": [] }""");

        var older = await QueryAsync(new(view, Family: family, Id: id));
        Assert.IsEmpty(older.Rows);
        Assert.Contains($"about {what}. Record again with this version of winapp.", older.Unavailable!);

        _capture.Delete(recursive: true);
        _capture = FakeProfiler.CreateCapture(capture => capture.Providers = [new(Guid.Empty, "Microsoft-Windows-XAML-Profiler", "0x0", 5)]);
        var olderWinUI = await QueryAsync(new(view, Family: family, Id: id));
        Assert.IsEmpty(olderWinUI.Rows);
        Assert.AreEqual($"The app's WinUI version doesn't report {what}. That needs a version newer than Windows App SDK 2.7.2.", olderWinUI.Unavailable);
    }

    [TestMethod]
    [DataRow("elevated", "")]
    [DataRow("attach", " Recordings made as administrator have those of DirectComposition, for every WinUI version.")]
    public async Task NoCompositionObjectsAtAllSaysHowToGetThem(string mode, string more)
    {
        _profiler.Answers["composition"] = _ => FakeProfiler.Json("""{ "Total": 0, "Rows": [] }""");
        _capture.Delete(recursive: true);
        _capture = FakeProfiler.CreateCapture(capture => capture.Mode = mode);

        var result = await QueryAsync(new("composition"));

        Assert.IsEmpty(result.Rows);
        Assert.AreEqual("WinUI created no composition objects in this time." + more, result.Unavailable);
    }

    [TestMethod]
    [DataRow("composition", "--family", "visual")]
    [DataRow("composition", "--id", "34")]
    [DataRow("composition", "--id", "n34", "--family", "native")]
    [DataRow("composition", "--from-ms", "5")]
    [DataRow("textures", "--family", "images")]
    [DataRow("textures", "--id", "o17")]
    [DataRow("textures", "--id", "t1", "--family", "surfaces")]
    [DataRow("textures", "--element", "Banner")]
    [DataRow("textures", "--element", "o17", "--family", "shared")]
    [DataRow("animations", "--id", "10")]
    [DataRow("animations", "--family", "running")]
    public async Task OptionsThatDoNotFitAreRefusedBeforeAnythingRuns(string view, params string[] options)
    {
        var (_, stderr, code) = await RunJsonAsync(["--view", view, .. options]);

        Assert.AreEqual(1, code);
        Assert.Contains("invalid_arguments", stderr);
        Assert.IsEmpty(_profiler.Runs);
    }
}
