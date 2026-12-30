// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>
/// <c>winapp perf snapshot</c>. A fake profiler writes the files, and this test process stands in for the app. The
/// recordings have a real recorder with a fake trace session.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PerfSnapshotTests : BaseCommandTests
{
    private readonly FakeProfiler _profiler = new();
    private readonly PerfProcessIdentity _app = PerfProcessIdentity.Read(Process.GetCurrentProcess());
    private readonly List<(PerfControlRegistration Registration, Task<int> Worker)> _recorders = [];
    private string _output = null!;

    protected override IServiceCollection ConfigureServices(IServiceCollection services) => services
        .AddSingleton<IProcessRunner>(_profiler)
        .AddSingleton<IUiTargetResolver>(new FakeUiTargetResolver());

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        _output = Path.Join(_tempDirectory.CreateSubdirectory("files").FullName, "before.json");
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory, full: true));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
        GetRequiredService<SnapshotService>().OpenTargetAsync = (_, _, _) => Task.FromResult(new SnapshotTarget(_app, "ScrollLab"));
        _profiler.Capture = (arguments, print, token) => CaptureAsync(arguments, print, int.MaxValue);
    }

    [TestCleanup]
    public async Task StopRecorders()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        foreach (var (registration, worker) in _recorders)
        {
            if (!worker.IsCompleted)
            {
                await StopAsync(registration, worker);
            }
        }
    }

    /// <summary>Saves a series like the profiler: a line for each file, and one about the end.</summary>
    private static Task<ProcessRunResult> CaptureAsync(string[] arguments, Action<string> print, int endsAfter, string? error = null)
    {
        var count = int.Parse(FakeProfiler.Option(arguments, "--count") ?? "1", CultureInfo.InvariantCulture);
        var path = FakeProfiler.Option(arguments, "--out")!;
        print("""{"type":"status","data":{"state":"Connected","detail":"hello received"}}""");
        for (var position = 1; position <= Math.Min(count, endsAfter); position++)
        {
            var file = position == 1 ? path : Path.ChangeExtension(path, null) + $"-{position}.json";
            File.WriteAllText(file, "snapshot " + position);
            print(FakeSnapshots.Saved(file, Stopwatch.GetTimestamp()));
        }
        var complete = count <= endsAfter;
        var summary = FakeSnapshots.Summary(complete ? "completed" : "incomplete", complete ? 0 : 3, error);
        print(summary);
        return Task.FromResult(new ProcessRunResult(complete ? 0 : 3, summary, ""));
    }

    private async Task<(int Code, string Output, string Error)> SnapshotAsync(string[] arguments, CancellationToken? token = null)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        using var json = new StringWriter();
        using var error = new StringWriter();
        var before = TestAnsiConsole.Output.Length;
        try
        {
            Console.SetOut(json);
            Console.SetError(error);
            var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["snapshot", .. arguments],
                token ?? TestContext.CancellationToken);
            return (code, (TestAnsiConsole.Output[before..] + json).Replace("\r\n", "\n"), error.ToString().Trim().Split(Environment.NewLine)[^1]);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private Task<(int Code, string Output, string Error)> SaveAsync(params string[] options) =>
        SnapshotAsync(["--app", "ScrollLab", "--output", _output, .. options]);

    private string[] SavedFiles() => [.. Directory.GetFileSystemEntries(Path.GetDirectoryName(_output)!).Select(entry => Path.GetFileName(entry)).Order()];

    /// <summary>Starts a recorder whose app is this process.</summary>
    private async Task<PerfControlRegistration> RecordAsync(Action<PerfCaptureDocument>? change = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var directory = _tempDirectory.CreateSubdirectory("capture-" + id).FullName;
        var registration = new PerfControlRegistration(id, directory, new string('a', 64), Guid.NewGuid(), 60, 128, Mode: PerfProfileModes.Elevated);
        var path = Register(registration);
        var capture = Document(registration);
        change?.Invoke(capture);
        capture.Save();
        _recorders.Add((registration, PerfCaptureWorker.RunAsync([PerfCaptureWorker.InternalVerb, path], new PerfEtwTests.FakeEtwApi { StartedHandle = 123 })));
        await PerfCaptureService.ArmAsync(registration, new PerfEtwScope(ExecutableName: "app.exe"), TestContext.CancellationToken);
        await PerfCaptureService.BindAsync(registration, _app, "recorded from launch (elevated session)", false, TestContext.CancellationToken);
        return registration;
    }

    private string Register(PerfControlRegistration registration)
    {
        var path = Path.Join(_testCacheDirectory.CreateSubdirectory(Path.Join("perf-control", registration.Id)).FullName, "control.json");
        File.WriteAllText(path, JsonSerializer.Serialize(registration, PerfJsonContext.Default.PerfControlRegistration));
        return path;
    }

    private static PerfCaptureDocument Document(PerfControlRegistration registration) => new()
    {
        Id = registration.Id,
        Directory = registration.Directory,
        SessionId = registration.SessionId,
        SessionName = "WinApp-Perf-" + registration.Id,
        Mode = registration.Mode,
    };

    private static async Task StopAsync(PerfControlRegistration registration, Task<int> worker)
    {
        await PerfControlChannel.SendAsync(registration, new(registration.Credential, "stop"), CancellationToken.None);
        await worker.WaitAsync(TimeSpan.FromSeconds(35));
    }

    [TestMethod]
    [DataRow("Give the ID of a running recording, or --app and --output")]
    [DataRow("Give the ID of a running recording, or --app and --output", "0a", "--app", "ScrollLab", "--output", "a.json")]
    [DataRow("--app needs --output", "--app", "ScrollLab")]
    [DataRow("--output needs --app", "0a", "--output", "a.json")]
    [DataRow("A series needs both --every and --count.", "0a", "--every", "2")]
    [DataRow("A series needs both --every and --count.", "0a", "--count", "2")]
    [DataRow("--every must be 1-3600 seconds and --count 1-100.", "0a", "--every", "0.5", "--count", "2")]
    [DataRow("--every must be 1-3600 seconds and --count 1-100.", "0a", "--every", "NaN", "--count", "2")]
    [DataRow("--every must be 1-3600 seconds and --count 1-100.", "0a", "--every", "2", "--count", "101")]
    [DataRow("--name must have 1-64 characters that are allowed in a file name.", "0a", "--name", @"..\capture")]
    [DataRow("--name S3 looks like the ID of a snapshot.", "0a", "--name", "S3")]
    public async Task ArgumentsThatDoNotFitTogetherAreRefused(string expected, params string[] arguments)
    {
        var (code, _, error) = await SnapshotAsync(arguments);

        Assert.AreEqual(1, code);
        Assert.StartsWith(expected, error);
        Assert.IsEmpty(_profiler.Runs);
    }

    [TestMethod]
    public async Task SavesAFileWithoutARecording()
    {
        var (code, output, _) = await SaveAsync();

        Assert.AreEqual(0, code);
        Assert.AreEqual($"5 elements and 3 visuals saved to {_output}\nNext: winapp perf analyze {_output} --view tree\n", output);
        Assert.AreEqual("snapshot 1", File.ReadAllText(_output));
        Assert.AreSequenceEqual(["before.json"], SavedFiles());
        var arguments = _profiler.Runs.Single();
        Assert.AreEqual(_app.CreationUtc.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture), FakeProfiler.Option(arguments, "--creation-time"));
        Assert.Contains("--no-recording", arguments);
        Assert.Contains("--trust-local-binaries", arguments);
    }

    [TestMethod]
    [DataRow("before.json")]
    [DataRow("before-3.json")]
    public async Task ExistingFilesAreNeverReplaced(string existing)
    {
        var path = Path.Join(Path.GetDirectoryName(_output), existing);
        File.WriteAllText(path, "mine");

        var (code, _, error) = await SaveAsync("--every", "1", "--count", "3");

        Assert.AreEqual(1, code);
        Assert.AreEqual($"{path} already exists, and winapp never overwrites a snapshot. Choose another --output.", error);
        Assert.AreEqual("mine", File.ReadAllText(path));
        Assert.IsEmpty(_profiler.Runs);
    }

    [TestMethod]
    public async Task ASeriesIsOneJsonDocument()
    {
        var (code, output, _) = await SaveAsync("--every", "1.5", "--count", "3", "--name", "scrolling", "--json");

        Assert.AreEqual(0, code);
        Assert.AreEqual("1.5", FakeProfiler.Option(_profiler.Runs.Single(), "--interval"));
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        Assert.AreEqual((1, 3, _app.Pid), (root.GetProperty("schemaVersion").GetInt32(), root.GetProperty("requested").GetInt32(),
            root.GetProperty("process").GetProperty("pid").GetInt32()));
        var snapshots = root.GetProperty("snapshots").EnumerateArray().ToArray();
        Assert.AreSequenceEqual(["s1 scrolling", "s2 scrolling-2", "s3 scrolling-3"],
            snapshots.Select(snapshot => $"{snapshot.GetProperty("id").GetString()} {snapshot.GetProperty("name").GetString()}").ToArray());
        Assert.AreSequenceEqual(["before-2.json", "before-3.json", "before.json"], SavedFiles());
        Assert.AreEqual(5, snapshots[0].GetProperty("elements").GetInt32());
        Assert.IsGreaterThan(0L, long.Parse(snapshots[0].GetProperty("startQpc").GetString()!, CultureInfo.InvariantCulture));
        Assert.IsFalse(snapshots[0].TryGetProperty("timeMs", out _));
    }

    [TestMethod]
    [DataRow(true, "The app closed after 2 of 3 snapshots.")]
    [DataRow(false, "Only 2 of 3 snapshots were saved. WinUI Profiler could not save the element tree. The connection ended. Check that the app's window is open and responds, then retry.")]
    public async Task ASeriesThatEndsEarlyKeepsWhatWasSaved(bool closed, string expected)
    {
        GetRequiredService<SnapshotService>().IsRunning = _ => !closed;
        _profiler.Capture = (arguments, print, _) => CaptureAsync(arguments, print, 2, "The connection ended.");

        var (code, output, error) = await SaveAsync("--every", "1", "--count", "3");

        Assert.AreEqual(1, code);
        Assert.AreEqual(expected, error);
        Assert.Contains("before-2.json\nNext: ", output);
        Assert.AreSequenceEqual(["before-2.json", "before.json"], SavedFiles());
    }

    [TestMethod]
    [DataRow(true, "The app closed before its element tree was saved. Start it again and retry.")]
    [DataRow(false, "WinUI Profiler could not save the element tree. No answer. Check that the app's window is open and responds, then retry.")]
    public async Task AFailedSnapshotLeavesNothing(bool closed, string expected)
    {
        GetRequiredService<SnapshotService>().IsRunning = _ => !closed;
        _profiler.Capture = (arguments, print, _) => CaptureAsync(arguments, print, 0, "No answer.");
        _output = Path.Join(Path.GetDirectoryName(_output), "new", "before.json");

        var (code, _, error) = await SaveAsync();

        Assert.AreEqual((1, expected), (code, error));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(_output)));
    }

    [TestMethod]
    [DataRow(1, "Stopped after 1 of 3 snapshots.", "before.json")]
    [DataRow(0, "Stopped. No snapshot was saved.")]
    public async Task CtrlCKeepsOnlyCompleteFiles(int saved, string expected, params string[] files)
    {
        using var ctrlC = new CancellationTokenSource();
        _profiler.Capture = async (arguments, print, token) =>
        {
            await CaptureAsync(arguments, print, saved);
            File.WriteAllText(FakeProfiler.Option(arguments, "--out") + ".partial", "half of a snap");
            await ctrlC.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            throw new UnreachableException();
        };

        var (code, _, error) = await SnapshotAsync(["--app", "ScrollLab", "--output", _output, "--every", "1", "--count", "3"], ctrlC.Token);

        Assert.AreEqual((1, expected), (code, error));
        Assert.AreSequenceEqual(files, SavedFiles());
    }

    [TestMethod]
    public async Task ARecordingNotesItsSnapshots()
    {
        var recording = await RecordAsync();

        var (code, output, _) = await SnapshotAsync([recording.Id]);
        Assert.AreEqual(0, code);
        var file = Path.Join(recording.Directory, "snapshots", "snapshot-1.json");
        Assert.MatchesRegex("^s1 at [0-9,]+ ms: 5 elements and 3 visuals saved to .*snapshot-1.json\nNext: winapp perf analyze .* --view tree --id s1\n$", output);
        Assert.AreEqual("snapshot 1", File.ReadAllText(file));

        using var second = JsonDocument.Parse((await SnapshotAsync([recording.Id, "--name", "after click", "--json"])).Output);
        var saved = second.RootElement.GetProperty("snapshots")[0];
        Assert.AreEqual("s2", saved.GetProperty("id").GetString());
        Assert.IsGreaterThan(0d, saved.GetProperty("timeMs").GetDouble());

        // The recorder writes capture.json again from its memory.
        await PerfControlChannel.SendAsync(recording, new(recording.Credential, "mark", Name: "later"), TestContext.CancellationToken);
        var capture = PerfCaptureDocument.Load(recording.Directory);
        Assert.AreSequenceEqual(["snapshot-1 snapshot-1.json", "after click after click.json"],
            capture.Snapshots!.Select(note => $"{note.Name} {note.File}").ToArray());
        Assert.AreEqual(saved.GetProperty("startQpc").GetString(), capture.Snapshots![1].StartQpc.ToString(CultureInfo.InvariantCulture));

        var (_, _, taken) = await SnapshotAsync([recording.Id, "--name", "After Click"]);
        Assert.AreEqual("This recording already has a snapshot 'After Click'. Choose another --name.", taken);
        Assert.HasCount(2, _profiler.Runs);
    }

    [TestMethod]
    public async Task ASeriesEndsWithItsRecording()
    {
        var recording = await RecordAsync();
        GetRequiredService<SnapshotService>().IsRunning = _ => false;
        _profiler.Capture = async (arguments, print, token) =>
        {
            await CaptureAsync(arguments, print, 1);
            await Task.Delay(Timeout.Infinite, token);
            throw new UnreachableException();
        };

        var (code, _, error) = await SnapshotAsync([recording.Id, "--every", "1", "--count", "3"]);

        Assert.AreEqual((1, "The recording ended after 1 of 3 snapshots."), (code, error));
        Assert.HasCount(1, PerfCaptureDocument.Load(recording.Directory).Snapshots!);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnEndedRecordingTakesNoMoreSnapshots(bool endsMeanwhile)
    {
        var recording = await RecordAsync();
        if (endsMeanwhile)
        {
            GetRequiredService<SnapshotService>().OpenTargetAsync = async (_, _, _) =>
            {
                await StopAsync(recording, _recorders[0].Worker);
                return new(_app, "ScrollLab");
            };
        }
        else
        {
            await StopAsync(recording, _recorders[0].Worker);
        }

        var (code, _, error) = await SnapshotAsync([recording.Id]);

        Assert.AreEqual(1, code);
        Assert.AreEqual("This recording has already ended. To save the app's element tree as it is at the moment, run: " +
            $"winapp perf snapshot --app {_app.Pid} --output <file>", error);
        Assert.IsFalse(Directory.Exists(Path.Join(recording.Directory, "snapshots")));
    }

    [TestMethod]
    public async Task ARecordingHasAtMostOneHundredSnapshots()
    {
        var recording = await RecordAsync(capture => capture.Snapshots =
            [.. Enumerable.Range(1, 99).Select(number => new PerfSnapshotNote("n" + number, $"n{number}.json", 1, 2))]);

        var (code, _, error) = await SnapshotAsync([recording.Id, "--every", "1", "--count", "2"]);
        Assert.AreEqual((1, "A recording can have at most 100 snapshots, and this one has 99. Choose a smaller --count."), (code, error));

        Assert.AreEqual(0, (await SnapshotAsync([recording.Id])).Code);
        var full = PerfCaptureDocument.Load(recording.Directory);
        Assert.HasCount(100, full.Snapshots!);
        Assert.ThrowsExactly<ArgumentException>(() => full.AddSnapshot(new("more", "more.json", 1, 2)));
    }

    [TestMethod]
    public async Task ALateSnapshotIsNotedAfterTheRecorderIsGone()
    {
        var id = Guid.NewGuid().ToString("N");
        var registration = new PerfControlRegistration(id, _tempDirectory.CreateSubdirectory("ended").FullName, new string('a', 64),
            Guid.NewGuid(), 30, 128, Worker: new PerfProcessIdentity(int.MaxValue, DateTime.UnixEpoch));
        Register(registration);
        var ended = Document(registration);
        ended.State = "completed";
        ended.Save();
        var note = new PerfSnapshotNote("snapshot-1", "snapshot-1.json", 10, 20);

        // The second time is a repetition after an answer that got lost.
        await GetRequiredService<PerfCaptureService>().NoteSnapshotAsync(id, note);
        await GetRequiredService<PerfCaptureService>().NoteSnapshotAsync(id, note);

        var capture = PerfCaptureDocument.Load(registration.Directory);
        Assert.AreEqual(note, capture.Snapshots!.Single());
        Assert.AreEqual("completed", capture.State);
    }

    [TestMethod]
    [DataRow("x64", null)]
    [DataRow("arm64", null)]
    [DataRow("x86", "ScrollLab (PID 1) is an x86 app. Snapshots work only for x64 and ARM64 apps. Build the app for one of them and retry.")]
    public void OnlyX64AndArm64AppsHaveSnapshots(string architecture, string? expected) =>
        Assert.AreEqual(expected, SnapshotTarget.WhyNot(1, "ScrollLab", @"C:\app\ScrollLab.exe",
            ["Microsoft.UI.Xaml.dll", "Microsoft.WindowsAppRuntime.dll"], architecture));

    [TestMethod]
    public async Task AProcessWithTheSameIdIsNotTheApp()
    {
        var error = await Assert.ThrowsExactlyAsync<SnapshotTargetException>(() =>
            SnapshotTarget.OpenAsync(_app.Pid, _app.CreationUtc.AddSeconds(-1), TestContext.CancellationToken));
        Assert.Contains("The app has closed", error.Message);

        error = await Assert.ThrowsExactlyAsync<SnapshotTargetException>(() => SnapshotTarget.OpenAsync(_app.Pid, null, TestContext.CancellationToken));
        Assert.Contains("Snapshots work only for WinUI 3 apps with an open window.", error.Message);
    }
}
