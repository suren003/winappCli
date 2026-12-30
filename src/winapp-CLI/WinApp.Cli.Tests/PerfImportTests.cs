// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary><c>winapp perf import</c> with small traces, and with sessions of a profiler that gives prepared answers.</summary>
[TestClass]
[DoNotParallelize]
public class PerfImportTests() : BaseCommandTests(logLevel: LogLevel.Warning)
{
    private const int Pid = FakeProfiler.Pid;
    private const int OtherPid = 5000;
    private readonly FakeProfiler _profiler = new();
    private DirectoryInfo _files = null!;
    private string _output = null!;

    protected override IServiceCollection ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IProcessRunner>(_profiler);

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
        _files = _tempDirectory.CreateSubdirectory("files");
        _output = Path.Join(_files.FullName, "captures", "app");
    }

    [TestCleanup]
    public void ForgetPreparedProfiler() => Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);

    private Task<PerfImportResult> ImportAsync(FileInfo file, string? app = null) =>
        GetRequiredService<PerfImporter>().ImportAsync(file.FullName, app, _output, json: true, TestContext.CancellationToken);

    private Task<ProfilerResult> QueryAsync(PerfQueryOptions options) =>
        GetRequiredService<ProfilerQuery>().ExecuteAsync(_output, options, json: true, TestContext.CancellationToken);

    private PerfAnalysis OpenAnalysis() => PerfAnalysisStore.Open(_output, TestContext.CancellationToken);

    /// <summary>The profiler's session of the imported trace starts so long after time 0.</summary>
    private void StartSession(int ms = 0)
    {
        var start = PerfCaptureDocument.Load(_output).ReadyQpc + ms * Stopwatch.Frequency / 1000;
        _profiler.Answers["record"] = _ => FakeProfiler.Json(FakeProfiler.Record(startQpc: $"{start}")
            .Replace("\"QpcFrequency\": 1000", $"\"QpcFrequency\": {Stopwatch.Frequency}"));
    }

    private void AssertFiles(params string[] names) => Assert.AreSequenceEqual(names,
        _files.GetFileSystemInfos("*", SearchOption.AllDirectories).Select(item => item.Name).ToArray(), SequenceOrder.InAnyOrder);

    [TestMethod]
    public async Task WithoutAnAppTheOnesInTheTraceAreListedAndNothingIsWritten()
    {
        var trace = new TestTrace().Running(OtherPid, "explorer.exe").Start(Pid, "App.exe", 100).Running(6000, "NoWinUI.exe")
            .Load(Pid, @"\Device\HarddiskVolume99\App\Microsoft.UI.Xaml.dll", "3.2.1.0", 150)
            .Frame(OtherPid, 160, 170).Frame(OtherPid, 180, 190).Frame(Pid, 200, 230).Write(_files);

        var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["import", trace.FullName]);

        Assert.AreEqual(0, code);
        var output = TestAnsiConsole.Output.Replace("\r\n", "\n");
        Assert.Contains("""
              explorer.exe                    5000             4
              App.exe                         4242             2  recorded  3.2.1.0

            """.Replace("\r\n", "\n"), output);
        Assert.Contains($@"winapp perf import {trace.FullName} --app 4242 --output .\traces\App" + "\n", output);

        var (stdout, _, _) = await RunJsonAsync(trace.FullName);
        using var list = JsonDocument.Parse(stdout);
        Assert.AreEqual(1, list.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreSequenceEqual([OtherPid, Pid],
            list.RootElement.GetProperty("processes").EnumerateArray().Select(row => row.GetProperty("pid").GetInt32()).ToArray());
        AssertFiles("app.etl");
    }

    [TestMethod]
    public async Task ANameThatAShellActsOnIsNotInTheSuggestedCommand()
    {
        var trace = new TestTrace().Running(Pid, "\u001b[2JApp\"; calc; \".exe").Frame(Pid, 10, 20).Write(_files);

        Assert.AreEqual(0, await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["import", trace.FullName]));

        var output = TestAnsiConsole.Output.Replace("\r\n", "\n");
        Assert.Contains("  App\"; calc; \".exe  ", output);
        Assert.Contains(@"--app 4242 --output .\traces\app-4242" + "\n", output);
    }

    [TestMethod]
    public async Task AnImportedTraceKeepsItsTimesAndWorksInTheViews()
    {
        // Longer than winapp's own recordings can be.
        var trace = new TestTrace().Running(OtherPid, "Other.exe").ContextSwitch(1).Start(Pid, "App.exe", 100)
            .Load(Pid, @"\Device\HarddiskVolume99\App\Microsoft.UI.Xaml.dll", "3.2.1.0", 150)
            .Frame(Pid, 200, 230).Frame(OtherPid, 240, 290).Frame(Pid, 300, 310.5).End(Pid, "App.exe", 350).ContextSwitch(400_000)
            .Write(_files, eventsLost: 3);
        var original = File.ReadAllBytes(trace.FullName);

        var result = await ImportAsync(trace, "app");

        Assert.AreSequenceEqual(original, File.ReadAllBytes(trace.FullName));
        Assert.AreSequenceEqual(original, File.ReadAllBytes(Path.Join(_output, "trace.etl")));
        Assert.AreEqual((Pid, "App.exe", true, "3.2.1.0"),
            (result.Process.Pid, result.Process.Name, result.Process.StartRecorded, result.Process.WinUIVersion));
        // The trace has no CPU samples, no garbage collections and no graphics events.
        Assert.AreSequenceEqual(["summary", "parsing", "elements", "element", "frames", "hotspots", "events", "calls", "call",
            "launch", "explain", "waits", "dlls", "regions", "objects", "raw-events"], result.Views.ToArray());
        // The lost events are the only reason. That the app closed meanwhile isn't one.
        Assert.HasCount(1, result.Coverage.Reasons);

        var capture = PerfCaptureDocument.Load(_output);
        Assert.AreEqual(new PerfImport("app.etl", "App.exe", "Windows Performance Recorder", Session: false, TargetStartKnown: true, DllLoads: true), capture.Imported);
        Assert.AreEqual((Pid, 100d), (capture.Target!.Pid, (capture.Target.CreationUtc - capture.ReadyUtc!.Value).TotalMilliseconds));
        Assert.AreEqual(400, capture.DurationSec);
        var frames = PerfQuery.Execute(OpenAnalysis(), new("frames")).Rows.Select(row => row.Call!).ToArray();
        Assert.AreSequenceEqual([(200, 230), (300, 310.5)], frames.Select(call => (call.StartMs!.Value, call.EndMs!.Value)).ToArray());
        Assert.IsEmpty(_profiler.Runs);

        // The limits of winapp's own recordings stay.
        capture.Imported = null;
        capture.Save();
        Assert.ThrowsExactly<InvalidDataException>(() => PerfCaptureDocument.Load(_output));
    }

    [TestMethod]
    public async Task AnAppThatWasAlreadyRunningHasNoLaunch()
    {
        var result = await ImportAsync(new TestTrace().Running(Pid, "App.exe").Frame(Pid, 10, 20).Write(_files), "App.exe");

        Assert.StartsWith("attached; startup not recorded", result.Coverage.Startup);
        Assert.DoesNotContain("launch", result.Views);
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => QueryAsync(new("launch")));
        Assert.Contains("The imported file doesn't have the start of this app", error.Message);
    }

    [TestMethod]
    public async Task ATraceWithoutProcessNamesIsImportedByPid()
    {
        var trace = new TestTrace().Frame(Pid, 10, 20).Write(_files);
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => ImportAsync(trace, "App"));
        Assert.Contains("choose one by its PID", error.Message);

        var result = await ImportAsync(trace, "4242");

        Assert.Contains("no names and start times of processes", result.Warnings.Single());
        StartSession();
        await QueryAsync(new("explain"));
        // The profiler gets no start time, because the one in capture.json is a guess.
        Assert.DoesNotContain("--creation-time", _profiler.Runs[0]);
    }

    [TestMethod]
    public async Task ARecordingThatKeptOnlyTheNewestEventsBeginsWithThem()
    {
        // A processor with few new events still has older ones, but not all that belong to them.
        var trace = new TestTrace().Replaced(50, 2500).Running(OtherPid, "Other.exe").Frame(OtherPid, 60, 70).Start(Pid, "App.exe", 100)
            .Frame(Pid, 200, 230).Frame(Pid, 2600, 2620).ContextSwitch(3000).Write(_files);

        var result = await ImportAsync(trace, "App");

        Assert.AreEqual(500, result.DurationMs, 0.001);
        Assert.Contains("begin 2.5 s after its start", result.Warnings.Single());
        Assert.IsFalse(result.Process.StartRecorded);
        Assert.AreEqual(100, PerfQuery.Execute(OpenAnalysis(), new("frames")).Rows.Single().Call!.StartMs!.Value, 0.001);
        var list = await GetRequiredService<PerfImporter>().ListAsync(trace.FullName, json: true, TestContext.CancellationToken);
        Assert.AreEqual("App.exe", list.Processes.Single().Name);
    }

    [TestMethod]
    public async Task ARecordingWithoutTheTimesOfReplacedEventsBeginsWithItsFirstEvent()
    {
        var trace = new TestTrace().ContextSwitch(12_500).Frame(Pid, 12_600, 12_620).ContextSwitch(13_000).Write(_files);

        var result = await ImportAsync(trace, "4242");

        Assert.AreEqual(500, result.DurationMs, 0.001);
        Assert.Contains("begin 12.5 s after its start", result.Warnings[0]);
    }

    [TestMethod]
    public async Task TheViewsLeaveOutWhatIsFromBeforeTheCompletePart()
    {
        await ImportAsync(new TestTrace().Replaced(50, 2500).Running(Pid, "App.exe").Frame(Pid, 200, 230).Frame(Pid, 2600, 2620)
            .Load(Pid, @"\Device\HarddiskVolume99\App\Some.dll", null, 2700).ContextSwitch(3000).Write(_files), "App");
        _profiler.AddCpuSamples();
        StartSession(-20);

        // The profiler's frame 2 starts at 33 ms, its other frame and its regions earlier than 20 ms.
        Assert.AreEqual(("f2", 13d), (await QueryAsync(new("explain"))).Rows.Cast<IntervalRow>().Select(row => (row.Id, row.FromMs)).Single());
        Assert.IsEmpty((await QueryAsync(new("regions"))).Rows);
        foreach (var options in new PerfQueryOptions[] { new("cpu"), new("dlls"), new("raw-events") { Thread = 7 } })
        {
            await QueryAsync(options);
            Assert.AreEqual("20", FakeProfiler.Option(_profiler.Runs[^1], "--from-ms"), options.View);
        }
        Assert.Contains("The recorder replaced many events from before 0 ms. What is left of them is included here.",
            (await QueryAsync(new("objects"))).Limitations);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ATimeBeforeTheOldestCpuSampleIsMissingAndNotIdle(bool replaced)
    {
        const string Missing = "Before 5,000.0 ms, the recording has no CPU samples or only some of them.";
        // The profiler's frame 1 is from 10 to 30 ms.
        var trace = (replaced ? new TestTrace().Replaced(0).Replaced(5000) : new TestTrace()).Running(Pid, "App.exe").Frame(Pid, 10, 30)
            .ContextSwitch(5000).Load(Pid, @"\Device\HarddiskVolume99\App\Some.dll", null, 5500).ContextSwitch(9000).Write(_files);

        var result = await ImportAsync(trace, "App");

        // Without the times of replaced events, the recorder can also have started late.
        Assert.AreEqual(replaced, result.Warnings is [var warning] && warning.Contains("All of them are there from 5.0 s on"));
        Assert.AreEqual(replaced ? 1 : 0, result.Warnings.Count);
        StartSession();
        _profiler.AddCpuSamples();
        _profiler.Answers["attribution"] = _ => FakeProfiler.Json(FakeProfiler.Attribution(FakeProfiler.IdleCpu)
            .Replace("\"unpaired\": 0", "\"unpaired\": 0, \"sampledCpuMilliseconds\": 0"));

        var frame = await QueryAsync(new("explain") { Id = "f1" });
        Assert.AreEqual((null, null, null), (frame.Explain!.Cpu, frame.Explain.AppFunctions, frame.Explain.HottestFunctions));
        Assert.IsTrue(frame.Rows.Cast<StepTimeRow>().All(step => step.CpuMs is null));
        Assert.Contains(Missing, frame.Limitations);

        // The whole recording has some, and only that.
        var cpu = await QueryAsync(new("cpu"));
        Assert.IsNotEmpty(cpu.Rows);
        Assert.Contains(Missing, cpu.Limitations);
        Assert.Contains("The recording has no call stacks", cpu.Limitations[0]);
        Assert.DoesNotContain(Missing, (await QueryAsync(new("cpu") { FromMs = 5000 })).Limitations);
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json(FakeProfiler.Cpu("").Replace("}, \"Samples\": 40", "}, \"Samples\": 0"));
        Assert.AreEqual(Missing, (await QueryAsync(new("cpu") { ToMs = 4000 })).Unavailable);
        Assert.AreEqual(Missing.Replace("CPU samples", "thread waits"), (await QueryAsync(new("waits") { Id = "f1" })).Unavailable);
        Assert.Contains(Missing.Replace("CPU samples", "DLL loads"), (await QueryAsync(new("dlls"))).Limitations);
    }

    [TestMethod]
    [DataRow("app", "Several processes match 'app': App.exe (PID 4242), App.exe (PID 4243). Choose one by its PID.")]
    [DataRow("Nothing", "No app in the trace matches 'Nothing'. It has: App.exe (PID 4242), App.exe (PID 4243).")]
    [DataRow("explorer", "The trace has no WinUI events of explorer.exe (PID 5000).")]
    public async Task AnAppThatIsNotClearIsAnErrorAndLeavesNothing(string app, string message)
    {
        var trace = new TestTrace().Running(4243, "App.exe").Running(Pid, "App.exe").Running(OtherPid, "explorer.exe")
            .Frame(Pid, 10, 20).Frame(4243, 30, 40).Frame(Pid, 50, 60).Write(_files);

        await AssertRefusedAsync("invalid_arguments", message, trace.FullName, "--app", app, "--output", _output);

        AssertFiles("app.etl");
    }

    [TestMethod]
    public async Task AnIdThatTwoAppsHadIsAnErrorEvenIfOnlyOneHasTheName()
    {
        var trace = new TestTrace().Start(Pid, "App.exe", 100).Frame(Pid, 110, 120).End(Pid, "App.exe", 130)
            .Start(Pid, "Other.exe", 140).Frame(Pid, 150, 160).Write(_files);

        await AssertRefusedAsync("invalid_arguments", "Windows gave the process ID 4242 to 2 apps during this recording",
            trace.FullName, "--app", "App", "--output", _output);
    }

    [TestMethod]
    [DataRow("", "The file is empty")]
    [DataRow("PK\u0003\u0004 and more", "Extract the trace (.etl) from it")]
    [DataRow("The notes about a recording.", "Windows can't read")]
    public async Task AFileThatIsNoTraceIsAnErrorAndLeavesNothing(string content, string message)
    {
        var file = Path.Join(_files.FullName, "app.etl");
        File.WriteAllText(file, content);

        await AssertRefusedAsync("performance_error", message, file, "--app", "App", "--output", _output);

        AssertFiles("app.etl");
    }

    [TestMethod]
    public async Task ATraceThatIsStillBeingWrittenOrHasAnotherClockIsAnError()
    {
        var trace = new TestTrace().Frame(Pid, 10, 20).Write(_files);
        using (trace.Open(FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            await AssertRefusedAsync("performance_error", "Another program is still writing to the file", trace.FullName);
        }

        trace = new TestTrace().Frame(Pid, 10, 20).Write(_files, clock: 2);
        await AssertRefusedAsync("performance_error", "Record it again with QPC", trace.FullName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ACancelledCopyRemovesOnlyWhatItWrote(bool existed)
    {
        var source = Path.Join(_files.FullName, "large.etl");
        using (var file = File.Create(source))
        {
            file.SetLength(64 << 20);
        }
        if (existed)
        {
            Directory.CreateDirectory(_output);
        }
        using var cancel = new CancellationTokenSource();

        using (var folder = new PerfImportFolder(_output))
        {
            Assert.ThrowsExactly<ArgumentException>(() => new PerfImportFolder(_output));
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                folder.Copy([(source, @"profiler\session.sqlite")], _ => cancel.Cancel(), cancel.Token));
        }

        AssertFiles(existed ? ["large.etl", "captures", "app"] : ["large.etl"]);
    }

    [TestMethod]
    public async Task AnImportedSessionIsNeverMadeAgainOrDeleted()
    {
        var session = WriteSession();
        _profiler.AddCpuSamples();

        var result = await ImportAsync(session);

        Assert.AreSequenceEqual([@"profiler\session.sqlite", @"profiler\session.sqlite.cpu"], result.Files.ToArray());
        Assert.Contains("isn't there anymore", result.Warnings[0]);
        Assert.AreSequenceEqual(["launch", "explain", "cpu", "dlls", "regions", "objects", "raw-events"], result.Views.ToArray());
        Assert.IsTrue(result.Coverage.Complete);
        await QueryAsync(new("explain"));
        Assert.AreEqual(1, _profiler.Commands.Count(command => command == "frames"));

        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory, "newer-build"));
        await QueryAsync(new("explain"));

        // Only the answers are asked again.
        Assert.AreEqual(2, _profiler.Commands.Count(command => command == "frames"));
        Assert.DoesNotContain("record", _profiler.Commands);
        foreach (var suffix in new[] { "", ".cpu" })
        {
            Assert.AreEqual(File.ReadAllText(session.FullName + suffix),
                File.ReadAllText(Path.Join(_output, "profiler", "session.sqlite" + suffix)));
        }
        var error = Assert.ThrowsExactly<InvalidDataException>(OpenAnalysis);
        Assert.Contains("These views work: launch, explain, cpu, dlls, regions, objects, raw-events", error.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASessionWithoutCpuFunctionsIsImportedWithoutThem(bool fileIsMissing)
    {
        var session = WriteSession();
        _profiler.Answers["cpu"] = _ => FakeProfiler.Json("null");
        if (fileIsMissing)
        {
            File.Delete(session.FullName + ".cpu");
            _profiler.Answers["cpu"] = arguments => new(3, "", $"The session's CPU database was not found: {arguments[1]}.cpu");
        }

        var result = await ImportAsync(session);

        Assert.AreSequenceEqual(["launch", "explain", "regions", "objects", "raw-events"], result.Views.ToArray());
        Assert.AreEqual(fileIsMissing, result.Warnings.Contains(
            $"The session's CPU functions are in a second file, which isn't there: {session.FullName}.cpu"));
        Assert.IsNotEmpty((await QueryAsync(new("explain") { Id = "f1" })).Rows);
        Assert.AreEqual(CpuView.NotRecorded, (await QueryAsync(new("cpu"))).Unavailable);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(-1, false)]
    public async Task TheTraceOfASessionComesAlongUnlessAnotherOneReplacedIt(int sessionMadeAfterMinutes, bool taken)
    {
        var trace = new TestTrace().Start(Pid, "App.exe", 100).Frame(Pid, 200, 230).Write(_files);
        var start = PerfTraceFile.Read(trace.FullName, null, TestContext.CancellationToken).StartQpc;
        var session = WriteSession(trace.FullName, start + 1, Stopwatch.Frequency, trace.LastWriteTimeUtc.AddMinutes(sessionMadeAfterMinutes));

        var result = await ImportAsync(session, "app");

        Assert.AreEqual(taken, result.Files.Contains("trace.etl"));
        Assert.AreEqual(taken, result.Views.Contains("frames"));
        Assert.AreEqual(!taken, result.Warnings.Any(warning => warning.Contains("has been replaced by another one", StringComparison.Ordinal)));
        await QueryAsync(new("explain"));
        Assert.DoesNotContain("record", _profiler.Commands);
    }

    [TestMethod]
    public async Task ASessionThatCannotBeUsedIsAnErrorAboutTheOriginalAndLeavesNothing()
    {
        var session = WriteSession();
        await AssertRefusedAsync("invalid_arguments", "The session has only App.exe (PID 4242), not 'Other'.",
            session.FullName, "--app", "Other", "--output", _output);

        _profiler.Answers["info"] = arguments => new(3, "", $"{arguments[1]} is not a session file of version 2.");
        await AssertRefusedAsync("performance_error", $"{session.FullName} is not a session file of version 2.", session.FullName, "--output", _output);

        AssertFiles("session.sqlite", "session.sqlite.cpu");
    }

    private FileInfo WriteSession(string trace = @"C:\traces\gone.etl", long startQpc = 2, long frequency = 1000, DateTime? made = null)
    {
        _profiler.Answers["info"] = _ => FakeProfiler.Json($$"""
            { "ProcessId": {{Pid}}, "ProcessName": "App", "Source": "Trace", "EtlPath": "{{trace.Replace(@"\", @"\\")}}",
              "StartedUtc": "{{made ?? DateTime.UtcNow:O}}", "EndedUtc": "{{made ?? DateTime.UtcNow:O}}", "StoredEvents": 900,
              "StartQpc": {{startQpc}}, "QpcFrequency": {{frequency}}, "CompleteFromQpc": null, "CompleteFromSeq": null, "LostByEtw": 0,
              "DroppedByProfiler": 0, "ProcessStartMilliseconds": -1, "LauncherProcessId": 11, "HardFaultsRecorded": true }
            """);
        _profiler.Answers["summary"] = _ => FakeProfiler.Json($$"""
            { "ProcessId": {{Pid}}, "Events": 900, "LauncherEvents": 0, "DurationMilliseconds": 40, "Counts": [
                { "ProviderId": "{{PerfProviders.Xaml}}", "Provider": "XAML", "Name": "InitializeCore/Start", "Fields": "", "Launcher": false, "Count": 1 } ] }
            """);
        var session = new FileInfo(Path.Join(_files.FullName, "session.sqlite"));
        File.WriteAllText(session.FullName, "SQLite format 3\0 with the events");
        File.WriteAllText(session.FullName + ".cpu", "SQLite format 3\0 with the functions");
        return session;
    }

    private async Task AssertRefusedAsync(string code, string message, params string[] arguments)
    {
        var (stdout, stderr, exitCode) = await RunJsonAsync(arguments);

        Assert.AreEqual((1, ""), (exitCode, stdout));
        using var error = JsonDocument.Parse(stderr);
        Assert.Contains(message, error.RootElement.GetProperty("message").GetString()!);
        Assert.AreEqual(code, error.RootElement.GetProperty("code").GetString());
    }

    private async Task<(string Stdout, string Stderr, int Code)> RunJsonAsync(params string[] arguments)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["import", .. arguments, "--json"]);
            return (stdout.ToString(), stderr.ToString(), code);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
