// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

extern alias winappcli;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WinApp.Cli.Commands;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance;
using EventDataDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DATA_DESCRIPTOR;
using EventDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DESCRIPTOR;
using FakeEtwApi = WinApp.Cli.Tests.PerfEtwTests.FakeEtwApi;
using Native = winappcli::Windows.Win32.PInvoke;
using RegistrationHandle = winappcli::Windows.Win32.System.Diagnostics.Etw.REGHANDLE;

namespace WinApp.Cli.Tests;

/// <summary>Recordings through the real service, control pipe and worker, with a fake or the real ETW.</summary>
[TestClass]
[DoNotParallelize]
public sealed class PerfRecorderTests
{
    private const uint ProcessFilter = 0x80000004;
    private const uint ExecutableFilter = 0x80000008;
    private const ushort AddedDiagnosticsEvent = 90;
    private static readonly Guid ShellExecute = new("382b5e24-181e-417f-a8d6-2155f749e724");
    private static readonly Guid WindowShown = new("487d6e37-1b9d-46d3-a8fd-54ce8bdf8a53");
    private static readonly Guid AppLifeCycle = new("ef00584a-2655-462c-bc24-e7de630e7fbf");

    [TestMethod]
    public async Task ElevatedRecordingAddsFocusAndLaunchStepsEachFromTheRightProcess()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        var capture = await recorder.StartAsync();

        Assert.AreEqual(PerfLaunchSteps.DefaultText,
            File.ReadAllText(Path.Join(recorder.Output, PerfLaunchSteps.FileName)));
        Assert.AreEqual(Environment.ProcessId, capture.Launcher!.Pid);
        Assert.IsNull(capture.Providers.Single(p => p.Id == PerfProviders.Diagnostics).EventIds);
        Assert.IsTrue(capture.ProviderStates.All(state => state.State == "enabled"));
        AssertScope(ShellExecute, ProcessFilter);
        AssertScope(AppLifeCycle, ExecutableFilter);
        AssertScope(PerfProviders.XamlProfiler, ExecutableFilter);
        AssertScope(WindowShown);
        AssertScope(PerfProviders.Win32k);

        void AssertScope(Guid provider, params uint[] filters)
        {
            Assert.IsTrue(capture.Providers.Any(p => p.Id == provider));
            Assert.AreSequenceEqual(filters, recorder.Api.EnabledFilterTypes[recorder.Api.EnabledProviders.IndexOf(provider)]);
        }
    }

    [TestMethod]
    [DataRow("control.json")]
    [DataRow("markers.json")]
    public async Task FileChangedWhileWindowsAsksForApprovalIsNotUsed(string name)
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        recorder.WhileAskingForApproval = folder =>
            File.AppendAllText(Directory.GetFiles(folder, name, SearchOption.AllDirectories).Single(), " ");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(recorder.StartAsync);
        await recorder.CompleteAsync();

        Assert.AreEqual(0, recorder.Api.StartCalls);
        Assert.AreEqual("failed", PerfCaptureDocument.Load(recorder.Output).State);
    }

    [TestMethod]
    public async Task AttachedRecordingLeavesOutWhatNeedsAnAdministrator()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach);
        var capture = await recorder.StartAsync();

        Assert.IsFalse(File.Exists(Path.Join(recorder.Output, PerfLaunchSteps.FileName)));
        Assert.AreSequenceEqual(PerfProviders.All.Select(p => p.Id), capture.Providers.Select(p => p.Id));
        Assert.IsNotNull(capture.Providers.Single(p => p.Id == PerfProviders.Diagnostics).EventIds);
        // More launch-step sources than this have kept Windows from ending the session.
        Assert.HasCount(10, capture.Providers);
    }

    [TestMethod]
    public async Task AddedSourceThatWindowsRefusesDoesNotEndTheRecording()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        var analyzed = PerfProviders.Analyzed.Select(p => p.Id).ToHashSet();
        recorder.Api.RefuseProvider = id => !analyzed.Contains(id);
        var capture = await recorder.StartAsync();

        Assert.AreEqual("recording", capture.State);
        Assert.AreEqual(capture.Providers.Length, capture.ProviderStates.Count);
        Assert.IsTrue(capture.ProviderStates.All(state => analyzed.Contains(state.Id)
            ? state.State == "enabled" : state is { State: "unavailable", Error: not null }));
    }

    [TestMethod]
    public void OwnSourceThatIsAlreadyRecordedAddsItsEventsToIt()
    {
        var own = new PerfProvider(PerfProviders.Clr, "Microsoft-Windows-DotNETRuntime", "10", Level: 5, Optional: true);
        var merged = PerfProviders.Elevated([own]).Single(p => p.Id == PerfProviders.Clr);

        Assert.AreEqual("11", merged.Keywords);
        Assert.AreEqual((byte)5, merged.Level);
        Assert.IsNull(merged.EventIds);
    }

    [TestMethod]
    public async Task SlowStopIsReportedAsStoppingUntilTheTraceIsClosed()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach);
        await recorder.StartAsync();
        using var closed = new ManualResetEventSlim();
        recorder.Api.BeforeStop = closed.Wait;
        try
        {
            var first = await recorder.ControlAsync("stop");
            Assert.AreEqual("stopping", first.State);
            Assert.IsNull(first.StopQpc);
            Assert.IsEmpty(first.TraceFiles);
            Assert.AreEqual("stopping", (await recorder.ControlAsync("status")).State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.ControlAsync("flush"));
            var second = recorder.ControlAsync("stop");
            closed.Set();
            Assert.IsNotNull((await second).StopQpc);
        }
        finally
        {
            closed.Set();
            await recorder.CompleteAsync();
        }
        var capture = PerfCaptureDocument.Load(recorder.Output);
        Assert.AreEqual("requested", capture.StopReason);
        Assert.AreEqual(1, recorder.Api.StopCalls);
        Assert.IsFalse(capture.TargetExited);
    }

    [TestMethod]
    public async Task RefusedStopIsTriedOnceMore()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach);
        await recorder.StartAsync();
        recorder.Api.BeforeStop = () => recorder.Api.FailStop = recorder.Api.StopCalls == 0;

        var capture = await recorder.ControlAsync("stop");

        Assert.IsNotNull(capture.StopQpc);
        Assert.AreEqual("requested", capture.StopReason);
        Assert.AreEqual(2, recorder.Api.StopCalls);
        Assert.DoesNotContain("refused", capture.Error!);
    }

    [TestMethod]
    public async Task AttachedRecordingWhoseStopIsRefusedCanBeStoppedAgain()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach);
        await recorder.StartAsync();
        recorder.Api.FailStop = true;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.ControlAsync("stop"));
        Assert.Contains("Windows refused to end the recording", refused.Message);
        Assert.Contains("when the app closes", refused.Message);
        Assert.AreEqual("stopping", (await recorder.ControlAsync("status")).State);

        recorder.Api.FailStop = false;
        Assert.IsNotNull((await recorder.ControlAsync("stop")).StopQpc);
    }

    [TestMethod]
    public async Task AttachedRecordingWhoseStopIsRefusedCompletesWhenTheAppCloses()
    {
        using var app = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p unused=")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        await using var recorder = new Recorder(PerfProfileModes.Attach, app);
        await recorder.StartAsync();
        recorder.Api.FailStop = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.ControlAsync("stop"));

        app.StandardInput.Close();
        await recorder.CompleteAsync();

        var capture = PerfCaptureDocument.Load(recorder.Output);
        Assert.AreEqual("completed", capture.State);
        Assert.AreEqual("target-exited", capture.StopReason);
        Assert.IsTrue(capture.TargetExited);
        Assert.IsNull(capture.EventsLost, "Windows reported no losses, so none may be claimed.");
    }

    [TestMethod]
    public async Task ElevatedRecordingWhoseStopIsRefusedSaysHowToEndIt()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        await recorder.StartAsync();
        recorder.Api.FailStop = true;

        var capture = await recorder.ControlAsync("stop");

        Assert.AreEqual("failed", capture.State);
        Assert.Contains($"logman stop {capture.SessionName} -ets", capture.Error!);
    }

    [TestMethod]
    public async Task RecordingEndsShortlyBeforeTheSizeLimit()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach, maxSizeMiB: 1);
        await recorder.StartAsync();
        var limit = PerfCaptureWorker.SizeLimit(1, PerfProfileModes.Attach);
        Assert.IsLessThan(1024L * 1024, limit);
        using (var trace = File.Create(Path.Join(recorder.Output, "trace.etl")))
        {
            trace.SetLength(limit - 1);
            await Task.Delay(500);
            Assert.AreEqual("recording", (await recorder.ControlAsync("status")).State);
            trace.SetLength(limit);
        }
        await recorder.CompleteAsync();

        var capture = PerfCaptureDocument.Load(recorder.Output);
        Assert.AreEqual("size-limit", capture.StopReason);
        Assert.AreEqual("failed", capture.State);
        Assert.AreSequenceEqual(["trace.etl"], capture.TraceFiles);
    }

    [TestMethod]
    [DataRow(PerfProfileModes.Elevated, 1)]
    [DataRow(PerfProfileModes.Attach, 0)]
    public async Task FlushWritesTheEventsOfASessionThatKeepsThem(string mode, int flushes)
    {
        await using var recorder = new Recorder(mode);
        await recorder.StartAsync();

        Assert.AreEqual("recording", (await recorder.ControlAsync("flush")).State);
        Assert.AreEqual(flushes, recorder.Api.FlushCalls);

        await recorder.ControlAsync("stop");
        await recorder.CompleteAsync();
        var ended = await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.ControlAsync("flush"));
        Assert.AreEqual("This recording has already ended.", ended.Message);
    }

    [TestMethod]
    public void ViewsAnswerTheSameWithAndWithoutTheAddedSources()
    {
        var root = Directory.CreateTempSubdirectory("WinApp-Perf-Added-Sources-");
        try
        {
            var before = RecordTestEvents(root.CreateSubdirectory("before"), addedIds: false);
            before.Providers = PerfProviders.Analyzed;
            before.Save();
            var after = CopyCapture(before, root.CreateSubdirectory("after"));
            after.Providers = PerfProviders.Elevated(PerfLaunchSteps.Parse(PerfLaunchSteps.DefaultText, PerfLaunchSteps.FileName));
            after.Save();

            var expected = Analyze(before.Directory);
            var actual = Analyze(after.Directory);
            Assert.IsGreaterThan(20, expected.Manifest.Events);
            Assert.AreEqual(expected.Manifest.TargetRecords, actual.Manifest.TargetRecords);
            Assert.AreSequenceEqual(expected.Manifest.CacheHashes, actual.Manifest.CacheHashes);

            var call = PerfQuery.Execute(expected, new("calls")).Rows[0].Id;
            var element = PerfQuery.Execute(expected, new("elements")).Rows[0].Id;
            PerfQueryOptions[] views =
            [
                new(), new("parsing"), new("elements"), new("element", Id: element), new("frames"), new("hotspots", MinFrameMs: 1),
                new("events", Limit: 100, MaxBytes: 1048576), new("calls"), new("call", Id: call), new("gc"), new("resources"), new("components"),
            ];
            foreach (var view in views)
            {
                var answer = Answer(expected, view);
                Assert.IsGreaterThan(0, answer.Rows.Count + (answer.Activity?.Count ?? 0), view.View);
                Assert.AreEqual(Json(answer), Json(Answer(actual, view)), view.View);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static PerfQueryResult Answer(PerfAnalysis analysis, PerfQueryOptions view) => view.View == "resources"
            ? PerfQuery.ExecuteResources(analysis.Capture, view) : PerfQuery.Execute(analysis, view);
        static string Json(PerfQueryResult result) => JsonSerializer.Serialize(result, PerfJsonContext.Default.PerfQueryResult);
    }

    [TestMethod]
    public void AddedEventsOfAnAnalyzedSourceAreNotRead()
    {
        var root = Directory.CreateTempSubdirectory("WinApp-Perf-Added-Events-");
        try
        {
            var capture = RecordTestEvents(root, addedIds: true);
            capture.Providers = PerfProviders.Elevated([]);
            capture.Save();
            var all = 0;
            var added = 0;
            foreach (var file in capture.TraceFiles)
            {
                PerfEtwReader.Read(Path.Join(root.FullName, file), Environment.ProcessId,
                    PerfProviders.Analyzed.Select(p => p.Id), raw =>
                    {
                        all++;
                        added += raw.Provider == PerfProviders.Diagnostics && raw.EventId == AddedDiagnosticsEvent ? 1 : 0;
                    });
            }

            var manifest = Analyze(root.FullName).Manifest;

            Assert.AreEqual(3, added);
            Assert.AreEqual(all - added, manifest.TargetRecords);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Records what this process writes for the XAML, GC, composition, Reactor and added sources.</summary>
    private static PerfCaptureDocument RecordTestEvents(DirectoryInfo directory, bool addedIds)
    {
        using var process = Process.GetCurrentProcess();
        var id = Guid.NewGuid().ToString("N");
        var capture = new PerfCaptureDocument
        {
            Id = id, Directory = directory.FullName, SessionName = "WinApp-Perf-" + id, SessionId = Guid.NewGuid(),
            Target = PerfProcessIdentity.Read(process), Runtime = new("Microsoft.UI.Xaml.dll", null, null, "x64"),
            ProcessResources = new(),
        };
        using (var xaml = new EventWriter(PerfProviders.Xaml))
        using (var diagnostics = new EventWriter(PerfProviders.Diagnostics))
        using (var composition = new EventWriter(PerfProviders.DirectComposition))
        using (var reactor = new ReactorTraceLoggingWriter())
        using (var profiler = new EventWriter(PerfProviders.XamlProfiler))
        using (var controls = new EventWriter(PerfProviders.ControlsTelemetry))
        using (var shell = new EventWriter(ShellExecute))
        using (var trace = new PrivateEtwSession(capture.SessionName, capture.SessionId, process.Id,
            Path.Join(directory.FullName, "trace.etl"), 16))
        {
            foreach (var provider in PerfProviders.All)
            {
                capture.ProviderStates.Add(PerfCaptureWorker.EnableProvider(trace, provider));
            }
            trace.Enable(ShellExecute, ulong.MaxValue);
            capture.ReadyQpc = Stopwatch.GetTimestamp();
            capture.ProcessResources.Samples.Add(PerfProcessResources.Read(process));
            const ulong Panel = 0x1000, Button = 0x2000;
            xaml.Write(1, 1, "ms-appx:///MainPage.xaml");
            shell.Write(1, 1);
            foreach (var element in new[] { Panel, Button })
            {
                xaml.Write(61, 0, element);
                profiler.Write(12, 0, element);
                xaml.Write(213, 0, element, element == Panel ? "Panel" : "Button");
                diagnostics.Write(61, 0, element, element == Panel ? 0UL : Panel);
                diagnostics.Write(83, 0, element, "MainPage.xaml", 12u, 5u, "hash");
            }
            xaml.Write(2, 2, "ms-appx:///MainPage.xaml");
            reactor.RenderPassStart(1);
            reactor.ComponentRenderStart(1, "App", "state");
            controls.Write(3, 0);
            reactor.ComponentRenderStop(1);
            reactor.RenderPassStop(1);
            for (var frame = 0; frame < 3; frame++)
            {
                diagnostics.Write(60, 0, Button, Panel);
                if (addedIds)
                {
                    diagnostics.Write(AddedDiagnosticsEvent, 0, Button);
                }
                xaml.Write(63, 1);
                xaml.Write(41, 1);
                xaml.Write(47, 1, Button, 100f, 50f);
                profiler.Write(20, 1, Button);
                diagnostics.Write(64, 1, Button);
                Thread.Sleep(2);
                diagnostics.Write(65, 2, Button);
                profiler.Write(21, 2, Button);
                xaml.Write(48, 2, Button, 80f, 20f);
                xaml.Write(42, 2);
                composition.Write(10, 1, 1u, 2u, 3UL);
                composition.Write(11, 2);
                composition.Write(25, 0, 4UL, 1u, (uint)frame, (uint)frame);
                xaml.Write(65, 2);
            }
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            capture.ProcessResources.Samples.Add(PerfProcessResources.Read(process));
            trace.Stop();
            capture.StopQpc = Stopwatch.GetTimestamp();
            capture.EventsLost = trace.EventsLost;
            capture.BuffersLost = trace.BuffersLost;
        }
        capture.TraceFiles = [.. directory.GetFiles("trace.etl*").Select(file => file.Name)];
        capture.State = "completed";
        return capture;
    }

    // A virus scanner that opens a new file for a moment makes renaming the analysis folder fail.
    private static PerfAnalysis Analyze(string directory)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return PerfAnalysisStore.Open(directory, CancellationToken.None);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static PerfCaptureDocument CopyCapture(PerfCaptureDocument capture, DirectoryInfo directory)
    {
        foreach (var file in capture.TraceFiles)
        {
            File.Copy(Path.Join(capture.Directory, file), Path.Join(directory.FullName, file));
        }
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(capture, PerfJsonContext.Default.PerfCaptureDocument),
            PerfJsonContext.Default.PerfCaptureDocument)!;
        copy.Directory = directory.FullName;
        return copy;
    }

    /// <summary>Writes events without a self-describing schema, as Windows' XAML and composition frameworks do.</summary>
    private sealed unsafe class EventWriter : IDisposable
    {
        private readonly RegistrationHandle registration;

        public EventWriter(Guid provider) =>
            Assert.AreEqual(0u, Native.EventRegister(in provider, null, null, out registration));

        public void Write(ushort id, byte opcode, params object[] fields)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            foreach (var field in fields)
            {
                switch (field)
                {
                    case ulong pointer:
                        writer.Write(pointer);
                        break;
                    case uint number:
                        writer.Write(number);
                        break;
                    case float number:
                        writer.Write(number);
                        break;
                    default:
                        writer.Write(Encoding.Unicode.GetBytes((string)field + "\0"));
                        break;
                }
            }
            var descriptor = new EventDescriptor { Id = id, Level = 4, Opcode = opcode };
            fixed (byte* payload = stream.ToArray())
            {
                var data = new EventDataDescriptor { Ptr = (ulong)payload, Size = (uint)stream.Length };
                Assert.AreEqual(0u, Native.EventWrite(registration, &descriptor, stream.Length == 0 ? 0u : 1u, &data));
            }
        }

        public void Dispose() => _ = Native.EventUnregister(registration);
    }

    /// <summary>A recording of this test process, or of <paramref name="app"/>, as <c>winapp run --profile</c> makes it.</summary>
    private sealed class Recorder : IAsyncDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("WinApp-Perf-Recorder-");
        private readonly PerfCaptureService service;
        private readonly PerfRunCapture run;
        private readonly int target;
        private Task<int>? worker;

        public Recorder(string mode, Process? app = null, int maxSizeMiB = 128)
        {
            target = app?.Id ?? Environment.ProcessId;
            Api = new() { StartedHandle = 123, TargetPid = target };
            Output = Path.Join(root.FullName, "capture");
            var launcher = new FakeAppLauncherService();
            launcher.LaunchOverride = () =>
            {
                StartWorker(launcher.LaunchExecutableCalls[^1].Arguments!);
                return new FakeLaunchedProcess(1, 0);
            };
            service = new(new FakeWinappDirectoryService(root), launcher)
            {
                StartElevatedWorker = (_, arguments) =>
                {
                    WhileAskingForApproval?.Invoke(root.FullName);
                    StartWorker(arguments);
                    if (worker!.IsCompleted)
                    {
                        throw new InvalidOperationException("The recorder has already ended.");
                    }
                },
            };
            run = new(service, Output, 30, maxSizeMiB, mode, false);
        }

        public FakeEtwApi Api { get; }
        public string Output { get; }
        public Action<string>? WhileAskingForApproval { get; set; }

        public async Task<PerfCaptureDocument> StartAsync()
        {
            await run.PrepareAsync(new(ExecutableName: "app.exe"), CancellationToken.None);
            await run.BindAsync((uint)target, DateTime.MinValue, CancellationToken.None);
            Assert.IsNull(run.Error);
            return PerfCaptureDocument.Load(Output);
        }

        public Task<PerfCaptureDocument> ControlAsync(string operation) =>
            service.ControlAsync(run.CaptureId!, operation, null, CancellationToken.None);

        /// <summary>Waits until the worker has closed the capture.</summary>
        public Task<int> CompleteAsync() => worker!.WaitAsync(TimeSpan.FromSeconds(35));

        public async ValueTask DisposeAsync()
        {
            if (worker is { IsCompleted: false })
            {
                Api.BeforeStop = null;
                Api.FailStop = false;
                await ControlAsync("stop");
                await CompleteAsync();
            }
            root.Delete(recursive: true);
        }

        private void StartWorker(string arguments) => worker = PerfCaptureWorker.RunAsync(
            [.. WindowsCommandLine.SplitArguments(arguments).SkipWhile(argument => argument != PerfCaptureWorker.InternalVerb)], Api);
    }
}
