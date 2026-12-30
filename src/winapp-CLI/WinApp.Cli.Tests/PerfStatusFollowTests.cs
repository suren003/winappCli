// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Commands;
using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PerfStatusFollowTests : IAsyncDisposable
{
    private const long MiB = 1024 * 1024;
    private static readonly string[] OneStatusRequest = ["status"];
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("WinApp-Perf-Follow-");
    private readonly LiveText output = new();
    private readonly LiveText errors = new();
    private readonly FakeRecorder recorder;

    public PerfStatusFollowTests()
    {
        using var worker = Process.GetCurrentProcess();
        recorder = new(root, worker);
    }

    public async ValueTask DisposeAsync()
    {
        await recorder.DisposeAsync();
        await output.DisposeAsync();
        await errors.DisposeAsync();
        root.Delete(recursive: true);
    }

    [TestMethod]
    public async Task FollowShowsEachSampleOnceAndThenTheFinalState()
    {
        var halfOfAllProcessors = 500 * Environment.ProcessorCount;
        recorder.Publish(Sample(0, cpuMs: 0));
        var follow = FollowAsync();
        await ShownAsync("   0.0 ");
        recorder.Capture.ProcessResources!.GpuUnavailable = "This PC has no GPU that Windows can measure.";
        recorder.Publish(Sample(1000, cpuMs: halfOfAllProcessors));
        await ShownAsync("   1.0 ");
        recorder.Publish(Sample(2000, cpuMs: halfOfAllProcessors));
        await ShownAsync("   2.0 ");
        recorder.Capture.State = "stopping";
        recorder.Publish(Sample(2100, cpuMs: halfOfAllProcessors + 220 * Environment.ProcessorCount));
        await ShownAsync("closing the trace");
        recorder.End("completed");

        Assert.AreEqual(0, await follow);
        Assert.AreEqual("""
            Ctrl+C ends this display, not the recording.
                                   Working Private
                           Private     set working                           Trace
            Time s   CPU %     MiB     MiB set MiB GPU % Threads Handles       MiB
               0.0       -    50.0   120.0    30.0     -      20     700       1.5
            GPU use: not available. This PC has no GPU that Windows can measure.
               1.0    50.0    50.0   120.0    30.0     -      20     700       1.5
               2.0     0.0    50.0   120.0    30.0     -      20     700       1.5
               2.1    20.0    50.0   120.0    30.0     -      20     700       1.5
            The recording has ended. Windows is closing the trace, which can take until the app closes.
            Capture state: completed.
            Stop reason: requested.

            """.ReplaceLineEndings("\n"), output.ToString());
        Assert.AreEqual("", errors.ToString());
        Assert.AreSequenceEqual(OneStatusRequest, recorder.Requests,
            "The recorder answers one request at a time, so following must leave it free for mark and stop.");
    }

    [TestMethod]
    public async Task FollowWithJsonPrintsOneObjectPerLineAndTheCaptureLast()
    {
        recorder.Publish(Sample(0, cpuMs: 0));
        var follow = FollowAsync(json: true);
        await ShownAsync("\"timeMs\":0,");
        recorder.Publish(Sample(1000, cpuMs: 250 * Environment.ProcessorCount, gpuPercent: 12.5));
        await ShownAsync("\"timeMs\":1000,");
        recorder.Capture.State = "stopping";
        recorder.Capture.Save();
        await ShownAsync("stopping");
        recorder.End("completed");

        Assert.AreEqual(0, await follow);
        Assert.AreEqual("""
            {"state":"recording","timeMs":0,"values":{"privateBytes":52428800,"workingSetBytes":125829120,"threadCount":20,"handleCount":700,"privateWorkingSetBytes":31457280},"traceBytes":1572864}
            {"state":"recording","timeMs":1000,"cpuPercent":25,"values":{"privateBytes":52428800,"workingSetBytes":125829120,"threadCount":20,"handleCount":700,"privateWorkingSetBytes":31457280,"gpuPercent":12.5},"traceBytes":1572864}
            {"state":"stopping","timeMs":1000,"cpuPercent":25,"values":{"privateBytes":52428800,"workingSetBytes":125829120,"threadCount":20,"handleCount":700,"privateWorkingSetBytes":31457280,"gpuPercent":12.5},"traceBytes":1572864}

            """.ReplaceLineEndings("\n") + JsonSerializer.Serialize(recorder.Capture, PerfJsonContext.Default.PerfCaptureDocument) + "\n",
            output.ToString());
        Assert.AreEqual("", errors.ToString());
    }

    [TestMethod]
    [DataRow("recording", false, "The recording continues.\nStop: winapp perf stop <id>\n")]
    [DataRow("stopping", false, "Windows is still closing the trace. The capture is complete at the latest when the app closes.\nCheck it with: winapp perf status <id>\n")]
    [DataRow("recording", true, "\"traceBytes\":1572864}\n")]
    public async Task CtrlCEndsTheDisplayButNotTheRecording(string state, bool json, string lastLines)
    {
        recorder.Capture.State = state;
        recorder.Publish(Sample(0, cpuMs: 0));
        using var ctrlC = new CancellationTokenSource();
        var follow = FollowAsync(json, ctrlC: ctrlC.Token);
        await ShownAsync("700");
        ctrlC.Cancel();

        Assert.AreEqual(0, await follow);
        Assert.EndsWith(lastLines.Replace("<id>", recorder.Capture.Id), output.ToString());
        Assert.AreEqual("", errors.ToString());
        Assert.AreSequenceEqual(OneStatusRequest, recorder.Requests);
        Assert.AreEqual(state, PerfCaptureDocument.Load(recorder.Capture.Directory).State);
    }

    [TestMethod]
    public async Task FollowingAFinishedRecordingShowsOnlyItsFinalState()
    {
        recorder.Publish(Sample(0, cpuMs: 0));
        recorder.End("completed");

        Assert.AreEqual(0, await FollowAsync());
        Assert.AreEqual("Capture state: completed.\nStop reason: requested.\n", output.ToString());
    }

    [TestMethod]
    public async Task FollowEndsWithAnErrorWhenTheRecorderIsGone()
    {
        using var worker = Process.Start(new ProcessStartInfo("ping.exe", "-t 127.0.0.1")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
        })!;
        try
        {
            await using var recorder = new FakeRecorder(root.CreateSubdirectory("other"), worker);
            recorder.Publish(Sample(0, cpuMs: 0));
            var follow = FollowAsync(of: recorder);
            await ShownAsync("   0.0 ");
            worker.Kill();

            Assert.AreEqual(1, await follow);
            Assert.EndsWith("Capture state: failed.\n", output.ToString());
            Assert.StartsWith("Worker unavailable", errors.ToString());
        }
        finally
        {
            worker.Kill();
        }
    }

    private static PerfResourceSample Sample(int timeMs, double cpuMs, double? gpuPercent = null) =>
        new(1000 + timeMs, cpuMs, 0, new(50 * MiB, 120 * MiB, 20, 700, 30 * MiB, gpuPercent));

    private async Task<int> FollowAsync(bool json = false, FakeRecorder? of = null, CancellationToken ctrlC = default)
    {
        of ??= recorder;
        var console = AnsiConsole.Create(new() { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(output) });
        console.Profile.Width = 120;
        var command = new PerfCommand(new PerfCaptureService(new FakeWinappDirectoryService(of.WinappDirectory),
            new FakeAppLauncherService()), null!, null!, null!, null!, null!, null!, new CommentTestTargetResolver(), null!, console);
        var (previousOutput, previousErrors) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            string[] args = ["status", of.Capture.Id, "--follow", .. json ? ["--json"] : Array.Empty<string>()];
            return await command.Parse(args).InvokeAsync(cancellationToken: ctrlC);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousErrors);
        }
    }

    private async Task ShownAsync(string text)
    {
        var watch = Stopwatch.StartNew();
        while (!output.ToString().Contains(text, StringComparison.Ordinal))
        {
            Assert.IsLessThan(TimeSpan.FromSeconds(30), watch.Elapsed, $"'{text}' is missing in: {output} {errors}");
            await Task.Delay(20);
        }
    }

    /// <summary>Text that one thread writes and another one reads.</summary>
    private sealed class LiveText : TextWriter
    {
        private readonly StringBuilder text = new();
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (text)
            {
                text.Append(value);
            }
        }

        public override string ToString()
        {
            lock (text)
            {
                return text.ToString().ReplaceLineEndings("\n");
            }
        }
    }

    /// <summary>Stands in for the recorder: writes what it recorded to capture.json and answers control requests.</summary>
    private sealed class FakeRecorder : IAsyncDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly NamedPipeServerStream pipe;
        private readonly Task answering;

        public DirectoryInfo WinappDirectory { get; }
        public PerfCaptureDocument Capture { get; }
        public List<string> Requests { get; } = [];

        public FakeRecorder(DirectoryInfo directory, Process worker)
        {
            WinappDirectory = directory;
            var id = Guid.NewGuid().ToString("N");
            Capture = new()
            {
                Id = id, Directory = directory.CreateSubdirectory("capture").FullName, SessionId = Guid.NewGuid(),
                SessionName = "WinApp-Perf-" + id, State = "recording", Frequency = 1000, ReadyQpc = 1000,
                Worker = PerfProcessIdentity.Read(worker), ProcessResources = new(),
            };
            File.WriteAllBytes(Path.Join(Capture.Directory, "trace.etl"), new byte[3 * MiB / 2]);
            var registration = new PerfControlRegistration(id, Capture.Directory, new string('a', 64), Capture.SessionId,
                30, 128, Capture.Worker);
            File.WriteAllText(Path.Join(directory.CreateSubdirectory(Path.Join("perf-control", id)).FullName, "control.json"),
                JsonSerializer.Serialize(registration, PerfJsonContext.Default.PerfControlRegistration));

            using var identity = WindowsIdentity.GetCurrent();
            var security = new PipeSecurity();
            security.SetOwner(identity.User!);
            security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            pipe = NamedPipeServerStreamAcl.Create(PerfControlChannel.PipeName(id), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            answering = AnswerAsync();
        }

        public void Publish(PerfResourceSample sample)
        {
            Capture.ProcessResources!.Samples.Add(sample);
            Capture.Save();
        }

        public void End(string state)
        {
            Capture.State = state;
            Capture.StopReason = "requested";
            Capture.Save();
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            await answering;
            pipe.Dispose();
            lifetime.Dispose();
        }

        private async Task AnswerAsync()
        {
            try
            {
                while (true)
                {
                    await pipe.WaitForConnectionAsync(lifetime.Token);
                    var request = await PerfControlChannel.ReadAsync(pipe, PerfJsonContext.Default.PerfControlRequest,
                        4096, lifetime.Token);
                    Requests.Add(request.Operation);
                    await PerfControlChannel.WriteAsync(pipe, new(Capture), PerfJsonContext.Default.PerfControlResponse,
                        lifetime.Token);
                    pipe.WaitForPipeDrain();
                    pipe.Disconnect();
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }
    }
}
