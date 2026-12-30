// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>What <c>winapp perf analyze</c> says about functions, their names and the DLLs of an app.</summary>
[TestClass]
[DoNotParallelize]
public class PerfCpuViewTests : PerfProfilerTestBase
{
    [TestInitialize]
    public void RecordCpuSamples() => _profiler.AddCpuSamples();

    [TestMethod]
    public async Task FunctionsShowTheirOwnTimeAndTheTimeOfWhatTheyCall()
    {
        var (code, output) = await AnalyzeAsync("--view", "cpu", "--limit", "4");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            CPU time of all threads: 40.0 ms

            Busiest threads                                       ms
              7, UI thread                                      30.0    75%
              8                                                 10.0    25%

            Functions                                   self ms        inclusive ms
              ucrtbase.dll!sin                             20.0   50%          22.0   55%
              App.Chart.MeasureOverride                     8.0   20%          30.0   75%
              unknown code                                  6.0   15%           6.0   15%
              DWrite.dll (no symbols)                       4.0   10%           5.0   12%
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--view cpu --limit 4 --offset 4\n", output);
    }

    [TestMethod]
    public async Task ThreadTimeAndPageReachTheProfilerOnItsOwnClock()
    {
        var result = await QueryAsync(new("cpu", Limit: 4, Offset: 0, Thread: 7, FromMs: 12, ToMs: 32));

        var asked = _profiler.Runs.Last(run => run[0] == "cpu");
        Assert.Contains("--functions --sort self --offset 0 --count 4", string.Join(' ', asked));
        Assert.AreEqual(("7", "10", "30"), (FakeProfiler.Option(asked, "--thread"), FakeProfiler.Option(asked, "--from-ms"), FakeProfiler.Option(asked, "--to-ms")));
        Assert.AreEqual((9, 4), (result.Total, result.NextOffset));
        // 20 of the 40 samples were in sin itself.
        Assert.AreEqual(new FunctionRow("sin", "ucrtbase.dll", 20, 50, 22, 55), result.Rows[0]);
    }

    [TestMethod]
    public async Task AFrameIdSelectsItsThreadAndTime()
    {
        await QueryAsync(new("cpu", Id: "c1"));

        var asked = _profiler.Runs.Last(run => run[0] == "cpu");
        Assert.AreEqual(("7", "10", "30"), (FakeProfiler.Option(asked, "--thread"), FakeProfiler.Option(asked, "--from-ms"), FakeProfiler.Option(asked, "--to-ms")));
    }

    [TestMethod]
    public async Task FunctionsThatAllOthersRunInDontFillTheInclusiveList()
    {
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json(FakeProfiler.Cpu("""
            , "Functions": { "Total": 9, "Rows": [
                { "Module": "App.exe", "Frame": "wmain", "SelfSamples": 0, "SelfMs": 0, "InclusiveSamples": 40, "InclusiveMs": 40 },
                { "Module": "App.dll", "Frame": "App.Program.Main", "SelfSamples": 0, "SelfMs": 0, "InclusiveSamples": 40, "InclusiveMs": 40 },
                { "Module": "App.dll", "Frame": "App.Chart.Calculate", "SelfSamples": 0, "SelfMs": 0, "InclusiveSamples": 40, "InclusiveMs": 40 },
                { "Module": "ucrtbase.dll", "Frame": "sin", "SelfSamples": 40, "SelfMs": 40, "InclusiveSamples": 40, "InclusiveMs": 40 },
                { "Module": "DWrite.dll", "Frame": null, "SelfSamples": 4, "SelfMs": 4, "InclusiveSamples": 5, "InclusiveMs": 5 } ] }
            """));

        var first = await QueryAsync(new("cpu", Limit: 2, Sort: "inclusive"));
        var second = await QueryAsync(new("cpu", Limit: 2, Offset: 2, Sort: "inclusive"));

        Assert.AreEqual("196", FakeProfiler.Option(_profiler.Runs.Last(run => run[0] == "cpu"), "--count"));
        Assert.AreSequenceEqual(["App.Chart.Calculate", "sin"], first.Rows.Cast<FunctionRow>().Select(row => row.Name).ToArray());
        Assert.AreSequenceEqual(["DWrite.dll"], second.Rows.Cast<FunctionRow>().Select(row => row.Module).ToArray());
        Assert.AreEqual((7, 2), (first.Total, first.NextOffset));
        Assert.Contains("Left out: 2 functions", string.Join(' ', first.Limitations));
    }

    [TestMethod]
    public async Task ACallTreeShowsWhereTheTimeDividesAndMarksWhatTheDepthHides()
    {
        var result = await QueryAsync(new("cpu", Limit: 100, Depth: 3));

        // wmain and Measure only lead to one other call. So does Points, but it's the app's own.
        Assert.AreSequenceEqual(
            [
                new("call", 0, "App.Program.Main", "App.dll", 40, 100, 0, null),
                new("call", 1, "App.Chart.MeasureOverride", "App.dll", 30, 75, 8, null),
                new("call", 2, "App.Chart.Points", "App.dll", 22, 55, 0, true),
                new("call", 1, null, "DWrite.dll", 5, 12.5, 4, null),
            ], result.Rows.Cast<CallRow>().ToArray());
        Assert.Contains("calls that only lead to one other call", string.Join(' ', result.Limitations));
    }

    [TestMethod]
    public async Task AFunctionShowsWhoCallsItAndWhatItCalls()
    {
        var (code, output) = await AnalyzeAsync("--view", "cpu", "--filter", " ucrtbase.dll!sin ");

        Assert.AreEqual(0, code);
        Assert.Contains("--function ucrtbase.dll!sin --depth 3", string.Join(' ', _profiler.Runs.Last(run => run[0] == "cpu")));
        // The dots say that --depth hides more callers.
        Assert.Contains("""
            ucrtbase.dll!sin
              In the function itself                            20.0    50%
              Including what it calls                           22.0    55%

                      ms         self ms  Called by
                    22.0   55%       0.0  App.Chart.Points ...

                      ms         self ms  Calls
                     2.0    5%       2.0  ucrtbase.dll!__remainder
            """.Replace("\r\n", "\n"), output);
    }

    [TestMethod]
    public async Task AFilterThatMatchesSeveralFunctionsListsThem()
    {
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json(FakeProfiler.Cpu("""
            , "Function": { "Text": "Measure", "Selected": null, "Callers": [], "Callees": [], "Matches": [
                { "Module": "App.dll", "Frame": "App.Chart.MeasureOverride", "SelfSamples": 8, "SelfMs": 8, "InclusiveSamples": 30, "InclusiveMs": 30 },
                { "Module": "Microsoft.UI.Xaml.dll", "Frame": "CUIElement::Measure", "SelfSamples": 0, "SelfMs": 0, "InclusiveSamples": 34, "InclusiveMs": 34 } ] }
            """));

        var result = await QueryAsync(new("cpu", Filter: "Measure"));

        Assert.AreSequenceEqual(["App.Chart.MeasureOverride", "CUIElement::Measure"], result.Rows.Cast<FunctionRow>().Select(row => row.Name).ToArray());
        Assert.Contains("2 functions match", string.Join(' ', result.Limitations));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow(null)]
    public async Task ARecordingWithoutSamplesSaysHowToRecordThem(string? answer)
    {
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json(answer ?? FakeProfiler.Cpu("", samples: 0));

        var (code, output) = await AnalyzeAsync("--view", "cpu", "--symbols");

        Assert.AreEqual(0, code);
        Assert.Contains("no CPU samples", output);
        Assert.Contains("--profile-stacks all", output);
        // Without samples there is nothing to name, so nothing is downloaded.
        Assert.DoesNotContain("symbolize", _profiler.Commands);
    }

    [TestMethod]
    public async Task ExplainSeparatesTheAppsFunctionsFromTheHottestOnes()
    {
        var (code, output) = await AnalyzeAsync("--view", "explain", "--id", "c1");

        Assert.AreEqual(0, code);
        Assert.Contains("""
            Frame c1, the first frame: 20.0 ms on UI thread 7
              Running on the CPU                                18.0    90%
              Not running                                        2.0    10%
            """.Replace("\r\n", "\n"), output);
        // Main runs around the frame, App.exe only starts .NET, and the XAML compiler wrote XamlTypeInfoProvider.
        Assert.Contains("""
            Your app's functions, including what they call                    ms
              App.Chart.MeasureOverride                                     15.0    75%
              App.Data.Prices.Load                                           1.0     5%

            Hottest functions                                                 ms
              ucrtbase.dll!sin                                              12.0    60%
              App.Chart.MeasureOverride                                      3.0    15%
              unknown code                                                   2.0    10%
              DWrite.dll (no symbols)                                        1.0     5%
            """.Replace("\r\n", "\n"), output);
        Assert.Contains("--view cpu --id c1 --filter App.dll!App.Chart.MeasureOverride\n", output);
    }

    [TestMethod]
    public async Task ExplainWithoutSamplesStillShowsTheSteps()
    {
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution(FakeProfiler.NoCpu));
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json("null");

        var result = await QueryAsync(new("explain", Id: "c1"));

        Assert.IsNotEmpty(result.Rows);
        Assert.IsNull(result.Explain!.Cpu);
        Assert.Contains("--profile-stacks all", string.Join(' ', result.Limitations));
    }

    [TestMethod]
    public async Task ExplainSaysThatSamplesAreMissing()
    {
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution("""
            { "availability": "Partial", "note": "The recording noted incomplete CPU sampling: 17 were left out.", "sampleIntervalMilliseconds": 1,
              "samples": 18, "onCpuMilliseconds": 18, "notObservedRunningMilliseconds": 2, "exclusive": [], "inclusive": [] }
            """));

        var limitations = string.Join(' ', (await QueryAsync(new("explain", Id: "c1"))).Limitations);

        Assert.Contains("missing from the recording", limitations);
        Assert.DoesNotContain("17", limitations);
    }

    [TestMethod]
    public async Task ASmallByteBudgetShortensTheFunctionsBeforeTheSteps()
    {
        var functions = Enumerable.Range(0, 60).Select(index => $$"""{ "module": "Big.dll", "frame": "Big.dll!A.Function.With.A.Long.Name{{index}}", "samples": 1, "ms": 1 }""");
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution($$"""
            { "availability": "Available", "note": null, "sampleIntervalMilliseconds": 1, "samples": 60, "onCpuMilliseconds": 60, "notObservedRunningMilliseconds": 0,
              "exclusive": [ {{string.Join(',', functions)}} ], "inclusive": [] }
            """));

        var result = await QueryAsync(new("explain", Id: "c1", Limit: 60, MaxBytes: 4096));

        Assert.IsTrue(result.ByteBudgetLimited);
        Assert.HasCount(3, result.Rows);
        Assert.IsGreaterThan(1, result.Explain!.HottestFunctions!.Count);
    }

    [TestMethod]
    public async Task DllsAreListedInLoadOrderWithTheirDiskReads()
    {
        var result = await QueryAsync(new("dlls", Limit: 2, FromMs: 2, ToMs: 12));

        Assert.Contains("--offset 0 --count 2 --from-ms 0 --to-ms 10", string.Join(' ', _profiler.Runs.Single(run => run[0] == "dlls")));
        Assert.AreSequenceEqual(
            [
                new("ntdll.dll", @"C:\Windows\System32\ntdll.dll", 3.5, 3),
                new("App.dll", @"C:\app\App.dll", 6, null),
            ], result.Rows.Cast<DllRow>().ToArray());
        Assert.AreEqual((3, 2), (result.Total, result.NextOffset));
    }

    [TestMethod]
    public async Task DllsCanBeFilteredAndListedByTheirDiskReads()
    {
        var (code, output) = await AnalyzeAsync("--view", "dlls", "--filter", @"System32\nt", "--sort", "disk-reads", "--limit", "2");

        Assert.AreEqual(0, code);
        Assert.EndsWith(@"--filter System32\nt --sort faults --json", string.Join(' ', _profiler.Runs.Single(run => run[0] == "dlls")));
        Assert.Contains("Disk reads count how often", output);
        Assert.Contains(@"--view dlls --limit 2 --filter System32\nt --sort disk-reads --offset 2" + "\n", output);
    }

    [TestMethod]
    public async Task AnImportedRecordingCanLackDiskReads()
    {
        _profiler.Answers["dlls"] = _ => FakeProfiler.Json("""
            { "Recorded": true, "HardFaultsRecorded": false, "Note": null, "Total": 1, "Dlls": [ { "Path": "C:\\app\\App.dll", "LoadMilliseconds": 4, "HardFaults": null } ] }
            """);

        var result = await QueryAsync(new("dlls"));

        Assert.IsNull(((DllRow)result.Rows[0]).HardFaults);
        Assert.Contains("doesn't say how often", result.Limitations.Single());
    }

    [TestMethod]
    public async Task ARecordingWithoutDllsSaysHowToRecordThem()
    {
        _profiler.Answers["dlls"] = _ => FakeProfiler.Json("""{ "Recorded": false, "Note": "none", "Total": 0, "Dlls": [] }""");

        var result = await QueryAsync(new("dlls"));

        Assert.Contains("--profile-stacks all", result.Unavailable!);
        Assert.IsEmpty(result.Rows);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 2)]
    public async Task SymbolsAreLookedUpAgainOnlyWhenAFileFailed(int failed, int lookups)
    {
        _profiler.Answers["symbolize"] = _ => FakeProfiler.Json(FakeProfiler.Symbolize(failed));

        await QueryAsync(new("cpu", Symbols: true));
        await QueryAsync(new("explain", Id: "c1", Symbols: true));

        var runs = _profiler.Runs.Where(run => run[0] == "symbolize").ToList();
        Assert.HasCount(lookups, runs);
        Assert.AreEqual($@"C:\app;srv*{CrashDumpService.SymbolCacheDirectory}*https://msdl.microsoft.com/download/symbols",
            FakeProfiler.Option(runs[0], "--symbol-path"));

        // Another place to look is another question.
        await QueryAsync(new("cpu", SymbolPath: @"D:\pdbs"));
        Assert.AreEqual(@"C:\app;D:\pdbs", FakeProfiler.Option(_profiler.Runs.Last(run => run[0] == "symbolize"), "--symbol-path"));
    }

    [TestMethod]
    [DataRow("App.dll", false, DisplayName = "C# app")]
    [DataRow("ntoskrnl.exe", true, DisplayName = "C++ app")]
    public async Task ACppAppBuiltHereGetsTheNamesOfItsOwnFunctionsOnce(string otherModule, bool named)
    {
        var build = _tempDirectory.CreateSubdirectory("build").FullName;
        File.WriteAllText(Path.Join(build, "App.pdb"), "");
        var executable = Path.Join(build, "AppX", "App.exe").Replace(@"\", @"\\");
        var cpu = _profiler.Answers["cpu"];
        _profiler.Answers["cpu"] = arguments => FakeProfiler.Json(cpu(arguments).StandardOutput
            .Replace(@"C:\\app\\App.exe", executable).Replace(@"""App.dll"", ""FilePath""", $@"""{otherModule}"", ""FilePath"""));
        _profiler.Answers["dlls"] = _ => FakeProfiler.Json($$"""{ "Recorded": true, "Note": null, "Total": 1, "Dlls": [ { "Path": "C:\\app\\{{otherModule}}" } ] }""");

        await QueryAsync(new("explain", Limit: 1));
        Assert.DoesNotContain("symbolize", _profiler.Commands);
        await QueryAsync(new("cpu"));
        await QueryAsync(new("explain", Id: "c1"));

        Assert.AreSequenceEqual(named ? [$@"{build}\AppX;{build}"] : [],
            _profiler.Runs.Where(run => run[0] == "symbolize").Select(run => FakeProfiler.Option(run, "--symbol-path")).ToArray());
    }

    [TestMethod]
    [DataRow(@"App.dll!App.Chart.Measure", @"App.dll!App.Chart.Measure")]
    [DataRow(@"C:\my app", @"""C:\my app""")]
    [DataRow(@"C:\app;D:\pdbs\", @"""C:\app;D:\pdbs\\""")]
    [DataRow(@"App.exe!Run<int>", @"""App.exe!Run<int>""")]
    [DataRow(@"App.dll!List`1.Add", @"'App.dll!List`1.Add'")]
    [DataRow(@"App.exe!`anonymous namespace'::Run", @"'App.exe!`anonymous namespace''::Run'")]
    public void ACommandToCopyKeepsItsArgumentsInPowerShell(string argument, string printed) =>
        Assert.AreEqual(printed, WinApp.Cli.Commands.PerfCommand.Quote(argument));

    [TestMethod]
    [DataRow(@"C:\app\bin\AppX\App.exe", @"C:\app\bin\AppX;C:\app\bin;D:\pdbs")]
    [DataRow(@"\\server\share\App.exe", @"D:\pdbs")]
    [DataRow(@"C:\a;srv*\\server\share\App.exe", @"D:\pdbs")]
    [DataRow(null, @"D:\pdbs")]
    public void OnlyAFolderOnADriveIsSearchedWithoutBeingAskedFor(string? executable, string path) =>
        Assert.AreEqual(path, ProfilerSymbols.SearchPath(executable, @"D:\pdbs", download: false));

    [TestMethod]
    [DataRow("App.dll", true)]
    [DataRow("App.exe", false, DisplayName = "The exe of a C# app only starts .NET")]
    [DataRow("App.Data.dll", true)]
    [DataRow("Charts.dll", true, DisplayName = "In the app's folder")]
    [DataRow("Bundled.dll", true, DisplayName = "Without a path, as in a single-file app")]
    [DataRow("Newtonsoft.Json.dll", true)]
    [DataRow("Microsoft.UI.Xaml.dll", false)]
    [DataRow("coreclr.dll", false)]
    [DataRow("shell32.dll", false)]
    [DataRow("WinTypes.dll", false, DisplayName = "Without a path, but Windows has it")]
    [DataRow("wdfilter.sys", false)]
    [DataRow("?", false)]
    public void TheAppsOwnFilesAreTheOnesItBrings(string module, bool own)
    {
        var app = new AppCode("App", [new("App.exe", @"C:\app\App.exe"), new("wdfilter.sys", null), new("?", null)],
            [@"C:\app\App.dll", @"C:\app\plugins\Charts.dll", @"C:\app\Newtonsoft.Json.dll", @"C:\app\Microsoft.UI.Xaml.dll", @"C:\app\coreclr.dll",
                @"C:\Windows\System32\shell32.dll"]);

        Assert.AreEqual(own, app.IsOwn(module));
    }

    [TestMethod]
    public void TheExeOfAnAppWithoutADllOfItsNameIsItsCode()
    {
        var app = new AppCode("App", [new("App.exe", @"C:\Program Files\WindowsApps\Contoso.App_1.0\bin\App.exe")],
            [@"C:\Program Files\WindowsApps\Contoso.App_1.0\lib\Engine.dll", @"C:\Program Files\WindowsApps\Contoso.Other_1.0\Other.dll"]);

        Assert.IsTrue(app.IsOwn("App.exe"));
        // A packaged app can have its exe in a folder of its own.
        Assert.IsTrue(app.IsOwn("Engine.dll"));
        Assert.IsFalse(app.IsOwn("Other.dll"));
    }

    [TestMethod]
    [DataRow("winrt::App::implementation::MainWindow::LoadButton_Click", true)]
    [DataRow("`Prices::Load'::`2'::<lambda_1>::operator()", true)]
    [DataRow("DrawChart", true)]
    [DataRow("App._Cache.Load", true)]
    [DataRow("`winrt::Microsoft::UI::Xaml::Application::Start'::`2'::<lambda_1>::operator()", false)]
    [DataRow("std::scoped_lock<std::mutex>::scoped_lock<std::mutex>", false)]
    [DataRow("_vscwprintf_l", false)]
    [DataRow("swprintf_s", false)]
    [DataRow("operator new", false)]
    [DataRow("wWinMain", false)]
    [DataRow("wWinMainCRTStartup", false)]
    public void WhatLibrariesPutIntoAnAppIsNotItsOwnCode(string function, bool own) =>
        Assert.AreEqual(own, new AppCode("App", [new("App.exe", @"C:\app\App.exe")], []).IsOwnFunction("App.exe", function));

    [TestMethod]
    public void FilesWithoutNamesAreShownOnlyWhenNoFunctionOfTheAppHasOne()
    {
        var app = new AppCode("App", [new("App.exe", @"C:\app\App.exe")], []);
        SampledFunction unnamed = new("App.exe", null, 9, 9, false);
        SampledFunction draw = new("App.exe", "App.exe!Draw", 5, 5, false);

        Assert.AreSequenceEqual([unnamed], app.Own([unnamed, new("App.exe", "App.exe!wWinMain", 9, 9, true)]).ToArray());
        Assert.AreSequenceEqual([draw], app.Own([unnamed, draw]).ToArray());
    }
}