// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

extern alias winappcli;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinApp.Cli.Commands;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance;
using EventDataDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DATA_DESCRIPTOR;
using EventDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DESCRIPTOR;
using EventFilter = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_FILTER_DESCRIPTOR;
using EventSourceCommand = winappcli::Windows.Win32.System.Diagnostics.Etw.ENABLECALLBACK_ENABLED_STATE;
using FakeEtwApi = WinApp.Cli.Tests.PerfEtwTests.FakeEtwApi;
using Native = winappcli::Windows.Win32.PInvoke;
using NativeError = winappcli::Windows.Win32.Foundation.WIN32_ERROR;
using RegistrationHandle = winappcli::Windows.Win32.System.Diagnostics.Etw.REGHANDLE;

namespace WinApp.Cli.Tests;

/// <summary>Recordings through the real service, control pipe and worker, with a fake or the real ETW.</summary>
[TestClass]
[DoNotParallelize]
public sealed class PerfRecorderTests
{
    private const uint ProcessFilter = 0x80000004;
    private const uint ExecutableFilter = 0x80000008;
    private const uint EventIdFilter = 0x80000200;
    private const ushort AddedDiagnosticsEvent = 90;
    private const ushort AddedCompositionEvent = 1;
    private const long MiB = 1024 * 1024;
    private static readonly Guid ShellExecute = new("382b5e24-181e-417f-a8d6-2155f749e724");
    private static readonly Guid WindowShown = new("487d6e37-1b9d-46d3-a8fd-54ce8bdf8a53");
    private static readonly Guid AppLifeCycle = new("ef00584a-2655-462c-bc24-e7de630e7fbf");

    [TestMethod]
    public async Task ElevatedRecordingAddsSourcesEachForTheRightProcess()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        var capture = await recorder.StartAsync();

        Assert.AreEqual(PerfLaunchSteps.DefaultText,
            File.ReadAllText(Path.Join(recorder.Output, PerfLaunchSteps.FileName)));
        Assert.AreEqual(Environment.ProcessId, capture.Launcher!.Pid);
        Assert.IsNull(capture.Providers.Single(p => p.Id == PerfProviders.Diagnostics).EventIds);
        Assert.IsTrue(capture.ProviderStates.All(state => state.State == "enabled"));
        Assert.AreSequenceEqual([ProcessFilter], recorder.Filters(ShellExecute));
        Assert.AreSequenceEqual([ExecutableFilter], recorder.Filters(AppLifeCycle));
        Assert.AreSequenceEqual([ExecutableFilter], recorder.Filters(PerfProviders.XamlProfiler));
        Assert.IsEmpty(recorder.Filters(WindowShown));
        Assert.IsEmpty(recorder.Filters(PerfProviders.Win32k));
        Assert.AreSequenceEqual([EventIdFilter], recorder.Filters(PerfProviders.DxgKrnl));
    }

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(true, "dllhost.exe")]
    public async Task LaunchRequestOfAnAppWithTheUsersWinUIComesFromTheProcessThatStartsIt(bool packaged, string? expected)
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated);
        string? launcher = null;
        recorder.Api.RefuseProvider = provider =>
        {
            launcher = provider == ShellExecute ? recorder.Api.EnabledScopeName : launcher;
            return false;
        };
        await PerfCaptureService.ArmAsync(await recorder.PrepareAsync(),
            packaged ? new(PackageFullName: "App_1.0.0.0_x64__abc") : new(ExecutableName: "app.exe"),
            CancellationToken.None, privateWinUI: new(@"D:\out"));

        Assert.AreEqual(expected, launcher);
    }

    [TestMethod]
    public async Task ElevatedRecordingOfARunningAppFollowsItsProcess()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated, options: new(PerfStackModes.All));
        var capture = await recorder.AttachAsync();

        Assert.AreEqual("recording", capture.State);
        Assert.AreEqual(PerfStackModes.All, capture.Stacks);
        Assert.AreSequenceEqual([ProcessFilter], recorder.Filters(PerfProviders.XamlProfiler));
        Assert.AreSequenceEqual([ProcessFilter], recorder.Filters(AppLifeCycle));
        Assert.IsEmpty(recorder.Filters(WindowShown));
        Assert.IsNull(capture.Launcher);
        Assert.IsFalse(capture.Providers.Any(p => p.Id == ShellExecute), "The recording doesn't know who started the app.");
    }

    [TestMethod]
    [DataRow(PerfProfileModes.Attach)]
    [DataRow(PerfProfileModes.Elevated)]
    public async Task RunningAppIsAskedForTheGraphicsObjectsItHas(string mode)
    {
        await using var recorder = new Recorder(mode);
        await recorder.AttachAsync();

        Guid[] asked = mode == PerfProfileModes.Attach ? [PerfProviders.Direct3D11] : [PerfProviders.Direct3D11, PerfProviders.DxgKrnl];
        Assert.AreSequenceEqual(asked, recorder.Api.StateRequests);
    }

    [TestMethod]
    public async Task RecordingGoesOnWithoutTheGraphicsObjectsThatTheAppDoesNotReport()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach);
        recorder.Api.RequestStateResult = NativeError.ERROR_ACCESS_DENIED;
        var capture = await recorder.AttachAsync();

        Assert.AreEqual("recording", capture.State);
        Assert.IsTrue(capture.ProviderStates.All(state => state.State == "enabled"));
        Assert.StartsWith("Microsoft-Windows-Direct3D11 didn't report what existed", capture.Warnings[^1]);
    }

    [TestMethod]
    public async Task FunctionsAreRecordedWithTheirNames()
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated, options: new(PerfStackModes.All));
        var capture = await recorder.StartAsync();

        Assert.AreEqual(PerfStackModes.All, capture.Stacks);
        Assert.AreEqual(1, recorder.Api.StartCalls);
        Assert.AreEqual(1, recorder.Api.AllowSamplingCalls);
        Assert.AreNotEqual(0u, recorder.Api.StartedKernelEvents);
        // Below level 5, .NET leaves the names out of most of its function events.
        foreach (var names in new[] { PerfProviders.Clr, PerfProviders.ClrRundown })
        {
            Assert.AreEqual((byte)5, capture.Providers.Single(p => p.Id == names).Level);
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitsAreRecordedNextToTheFunctions(bool waits)
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated, options: new(PerfStackModes.All, waits));
        var capture = await recorder.StartAsync();

        const uint contextSwitchesAndReadyThreads = 0x810;
        Assert.AreEqual(waits ? true : null, capture.Waits);
        Assert.AreEqual(waits ? contextSwitchesAndReadyThreads : 0, recorder.Api.StartedKernelEvents & contextSwitchesAndReadyThreads);
        Assert.HasCount(waits ? 3 : 1, recorder.Api.StackEvents);
    }

    [TestMethod]
    [DataRow(PerfProfileModes.Attach)]
    [DataRow(PerfProfileModes.Elevated)]
    public async Task FunctionsAreOnlyRecordedOnRequest(string mode)
    {
        await using var recorder = new Recorder(mode);
        var capture = await recorder.StartAsync();

        Assert.IsNull(capture.Stacks);
        Assert.AreEqual(0, recorder.Api.AllowSamplingCalls);
        Assert.AreEqual(0u, recorder.Api.StartedKernelEvents);
        Assert.IsEmpty(recorder.Api.StackEvents);
        Assert.IsFalse(capture.Providers.Any(p => p.Id == PerfProviders.ClrRundown));
    }

    [TestMethod]
    [DataRow("right", "Profile system performance", 0, 0)]
    [DataRow("session", "too many are already running", 1, 0)]
    [DataRow("stacks", "TraceSetInformation", 1, 1)]
    public async Task RefusedRecordingOfFunctionsSaysWhyAndLeavesNoSession(string refused, string message, int starts, int stops)
    {
        await using var recorder = new Recorder(PerfProfileModes.Elevated, options: new(PerfStackModes.All));
        recorder.Api.AllowSamplingResult = refused == "right" ? NativeError.ERROR_NOT_ALL_ASSIGNED : 0;
        recorder.Api.StartResult = refused == "session" ? NativeError.ERROR_NO_SYSTEM_RESOURCES : 0;
        recorder.Api.RecordStacksResult = refused == "stacks" ? NativeError.ERROR_ACCESS_DENIED : 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(recorder.StartAsync);
        await recorder.CompleteAsync();

        Assert.Contains(message, error.Message);
        Assert.AreEqual(starts, recorder.Api.StartCalls);
        Assert.AreEqual(stops, recorder.Api.StopCalls);
        var capture = PerfCaptureDocument.Load(recorder.Output);
        Assert.AreEqual("failed", capture.State);
        Assert.IsNull(capture.ReadyQpc);
        Assert.IsNull(capture.Stacks);
    }

    [TestMethod]
    [DataRow(PerfProfileModes.Attach, PerfStackModes.All, false, 30)]
    [DataRow(PerfProfileModes.Elevated, "other", false, 30)]
    [DataRow(PerfProfileModes.Elevated, PerfStackModes.None, true, 30)]
    [DataRow(PerfProfileModes.Elevated, PerfStackModes.All, false, 601)]
    public async Task OptionsThatDoNotFitTheModeAreRejected(string mode, string stacks, bool waits, int bindTimeoutSec)
    {
        var options = new PerfRecordingOptions(stacks, waits, bindTimeoutSec);
        await using var recorder = new Recorder(mode, options: options);
        await Assert.ThrowsAsync<ArgumentException>(recorder.PrepareAsync);
        Assert.IsFalse(Directory.Exists(recorder.Output));

        // The recorder that runs as administrator gets the options from a file, so it checks them again.
        var file = recorder.Output + ".json";
        File.WriteAllText(file, JsonSerializer.Serialize(new(Guid.NewGuid().ToString("N"), recorder.Output, new string('a', 64),
            Guid.NewGuid(), 30, 128, Mode: mode, Options: options), PerfJsonContext.Default.PerfControlRegistration));
        Assert.Throws<InvalidDataException>(() => PerfCaptureService.ReadRegistration(file));
    }

    [TestMethod]
    public async Task RecorderWaitsForTheAppAsLongAsAsked()
    {
        await using var recorder = new Recorder(PerfProfileModes.Attach, options: new(BindTimeoutSec: 1));
        await recorder.PrepareAsync();
        var waited = Stopwatch.StartNew();
        await recorder.CompleteAsync();

        Assert.IsLessThan(20, waited.Elapsed.TotalSeconds);
        Assert.AreEqual("binding-timeout", PerfCaptureDocument.Load(recorder.Output).StopReason);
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
        Assert.HasCount(11, capture.Providers);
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
        Assert.IsEmpty(recorder.Api.StateRequests);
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
    [DataRow(PerfProfileModes.Attach, PerfStackModes.None, false)]
    [DataRow(PerfProfileModes.Elevated, PerfStackModes.All, true)]
    public async Task RecordingEndsShortlyBeforeTheSizeLimit(string mode, string stacks, bool waits)
    {
        await using var recorder = new Recorder(mode, options: new(stacks, waits));
        var maximum = (await recorder.StartAsync()).MaxSizeMiB * MiB;
        using (var trace = File.Create(Path.Join(recorder.Output, "trace.etl")))
        {
            trace.SetLength(maximum / 2 - 1);
            // The recorder checks the size before it answers. After ten checks, this growth no longer counts.
            for (var check = 0; check < 10; check++)
            {
                Assert.AreEqual("recording", (await recorder.ControlAsync("status")).State);
            }
            trace.SetLength(maximum / 2 + MiB);
            Assert.AreEqual("recording", (await recorder.ControlAsync("status")).State);
            // Too close to the maximum for a trace that has grown this much in so short a time.
            trace.SetLength(maximum - 5 * MiB);
        }
        await recorder.CompleteAsync();

        var capture = PerfCaptureDocument.Load(recorder.Output);
        Assert.AreEqual("size-limit", capture.StopReason);
        Assert.AreEqual("failed", capture.State);
        Assert.AreSequenceEqual(["trace.etl"], capture.TraceFiles);
    }

    // Real recordings with waits: what the trace grew by in the last second before winapp ended it, and after that.
    [TestMethod]
    [DataRow(62, 42)]
    [DataRow(77, 46)]
    [DataRow(92, 59)]
    [DataRow(103, 68)]
    public void TraceThatGrowsFastLeavesRoomForItsEnd(int growthMiB, int stillArrivedMiB)
    {
        var limit = PerfCaptureWorker.SizeLimit(512, PerfProfileModes.Elevated, new(PerfStackModes.All, Waits: true),
            growthMiB * MiB);

        Assert.IsLessThanOrEqualTo(512 * MiB, limit + stillArrivedMiB * MiB);
        Assert.IsGreaterThan(256 * MiB, limit, "Most of the maximum size must remain usable.");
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
            capture.Providers = PerfProviders.Elevated([], functions: true);
            capture.Save();
            var analyzed = PerfProviders.Analyzed.ToDictionary(p => p.Id, p => p.EventIds);
            var all = 0;
            var added = new Dictionary<Guid, int>();
            foreach (var file in capture.TraceFiles)
            {
                PerfEtwReader.Read(Path.Join(root.FullName, file), Environment.ProcessId, analyzed.Keys, raw =>
                {
                    all++;
                    if (analyzed[raw.Provider] is { } ids && !ids.Contains(raw.EventId))
                    {
                        added[raw.Provider] = added.GetValueOrDefault(raw.Provider) + 1;
                    }
                });
            }

            var manifest = Analyze(root.FullName).Manifest;

            Assert.AreEqual(3, added[PerfProviders.Diagnostics]);
            Assert.AreEqual(3, added[PerfProviders.DirectComposition]);
            Assert.IsGreaterThan(0, added[PerfProviders.Clr]);
            Assert.AreEqual(all - added.Values.Sum(), manifest.TargetRecords);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public unsafe void WindowsPassesTheRequestForExistingObjectsToTheApp()
    {
        var root = Directory.CreateTempSubdirectory("WinApp-Perf-State-");
        var provider = Guid.NewGuid();
        Assert.AreEqual(0u, Native.EventRegister(in provider, &OnCommand, null, out var registration));
        try
        {
            using var session = new PrivateEtwSession("WinApp-Perf-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(),
                Environment.ProcessId, Path.Join(root.FullName, "trace.etl"), 16);
            session.Enable(provider, ulong.MaxValue);
            session.RequestState(provider, ulong.MaxValue, level: 5);
            Assert.IsTrue(SpinWait.SpinUntil(
                () => Commands.Contains(EventSourceCommand.EVENT_CONTROL_CODE_CAPTURE_STATE), TimeSpan.FromSeconds(10)));
            session.Stop();
        }
        finally
        {
            _ = Native.EventUnregister(registration);
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void WindowsRecordsDllLoadsNextToTheAppsEvents()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Assert.Inconclusive("Recording DLL loads needs an administrator.");
        }
        const string LoadedFile = "loaded-while-recording.dll";
        var imageLoad = new Guid("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");
        var root = Directory.CreateTempSubdirectory("WinApp-Perf-Functions-");
        try
        {
            var trace = Path.Join(root.FullName, "trace.etl");
            var library = Path.Join(root.FullName, LoadedFile);
            File.Copy(Path.Join(Environment.SystemDirectory, "cabinet.dll"), library);
            using (var xaml = new EventWriter(PerfProviders.Xaml))
            using (var session = StartSession(trace))
            {
                session.Enable(PerfProviders.Xaml, ulong.MaxValue);
                xaml.Write(1, 1, "ms-appx:///MainPage.xaml");
                NativeLibrary.Free(NativeLibrary.Load(library));
                session.Stop();
            }

            var appEvents = 0;
            var loads = 0;
            PerfEtwReader.Read(trace, Environment.ProcessId, [PerfProviders.Xaml, imageLoad], raw =>
            {
                appEvents += raw.Provider == PerfProviders.Xaml ? 1 : 0;
                loads += raw is { Opcode: 10 } && Encoding.Unicode.GetString(raw.Payload).Contains(LoadedFile, StringComparison.Ordinal) ? 1 : 0;
            });
            Assert.AreEqual(1, appEvents);
            Assert.AreEqual(1, loads);
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static PrivateEtwSession StartSession(string path)
        {
            try
            {
                return new("WinApp-Perf-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), new(ProcessId: Environment.ProcessId),
                    path, 64, elevated: true, kernelEvents: PerfKernelEvents.Functions);
            }
            catch (InvalidOperationException ex)
            {
                throw new AssertInconclusiveException(ex.Message);
            }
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
                    composition.Write(AddedCompositionEvent, 0, 4UL);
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

    /// <summary>What Windows told the event source of <see cref="OnCommand"/>.</summary>
    private static readonly ConcurrentQueue<EventSourceCommand> Commands = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnCommand(Guid* source, EventSourceCommand command, byte level, ulong anyKeywords,
        ulong allKeywords, EventFilter* filter, void* context) => Commands.Enqueue(command);

    /// <summary>Runs the recorder that <paramref name="arguments"/> describe in this process, with a fake ETW.</summary>
    internal static Task<int> RunWorker(string arguments, FakeEtwApi api) => PerfCaptureWorker.RunAsync(
        [.. WindowsCommandLine.SplitArguments(arguments).SkipWhile(argument => argument != PerfCaptureWorker.InternalVerb)], api);

    /// <summary>A recording of this test process, or of <paramref name="app"/>.</summary>
    private sealed class Recorder : IAsyncDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("WinApp-Perf-Recorder-");
        private readonly PerfCaptureService service;
        private readonly PerfRunCapture run;
        private readonly int target;
        private readonly Func<Task<PerfControlRegistration>> prepare;
        private string? attachedId;
        private Task<int>? worker;

        public Recorder(string mode, Process? app = null, PerfRecordingOptions? options = null)
        {
            const int maxSizeMiB = 256;
            target = app?.Id ?? Environment.ProcessId;
            Api = new() { StartedHandle = 123, TargetPid = target };
            Output = Path.Join(root.FullName, "capture");
            var launcher = new FakeAppLauncherService();
            launcher.LaunchOverride = () =>
            {
                worker = RunWorker(launcher.LaunchExecutableCalls[^1].Arguments!, Api);
                return new FakeLaunchedProcess(1, 0);
            };
            service = new(new FakeWinappDirectoryService(root), launcher)
            {
                StartElevatedWorker = (_, arguments) =>
                {
                    WhileAskingForApproval?.Invoke(root.FullName);
                    worker = RunWorker(arguments, Api);
                    if (worker.IsCompleted)
                    {
                        throw new InvalidOperationException("The recorder has already ended.");
                    }
                },
            };
            run = new(service, Output, 30, maxSizeMiB, mode, false, options);
            prepare = () => service.PrepareAsync(Output, 30, maxSizeMiB, mode, CancellationToken.None, options);
        }

        public FakeEtwApi Api { get; }
        public string Output { get; }
        public Action<string>? WhileAskingForApproval { get; set; }

        /// <summary>The types of the filters that a source was turned on with.</summary>
        public uint[] Filters(Guid provider) => [.. Api.EnabledFilterTypes[Api.EnabledProviders.IndexOf(provider)]];

        /// <summary>Starts the recorder, which then waits for the app.</summary>
        public async Task<PerfControlRegistration> PrepareAsync()
        {
            var registration = await prepare();
            attachedId = registration.Id;
            return registration;
        }

        /// <summary>Records as <c>winapp perf start --app</c> does.</summary>
        public async Task<PerfCaptureDocument> AttachAsync()
        {
            var registration = await PrepareAsync();
            using var process = Process.GetProcessById(target);
            await PerfCaptureService.BindAsync(registration, PerfProcessIdentity.Read(process), "attached; startup not recorded",
                false, CancellationToken.None);
            return PerfCaptureDocument.Load(Output);
        }

        /// <summary>Records as <c>winapp run --profile</c> does.</summary>
        public async Task<PerfCaptureDocument> StartAsync()
        {
            await run.PrepareAsync(new(ExecutableName: "app.exe"), CancellationToken.None);
            await run.BindAsync((uint)target, DateTime.MinValue, CancellationToken.None);
            Assert.IsNull(run.Error);
            return PerfCaptureDocument.Load(Output);
        }

        public Task<PerfCaptureDocument> ControlAsync(string operation) =>
            service.ControlAsync(run.CaptureId ?? attachedId!, operation, null, CancellationToken.None);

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
    }
}
