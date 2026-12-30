// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>How winapp gets WinUI Profiler, asks before it does, and explains why it can't run.</summary>
[TestClass]
[DoNotParallelize]
public class ProfilerToolTests : BaseCommandTests
{
    private const string Native = "ConnectionPayloads/manifest.json";
    private readonly FakeProfiler _profiler = new();
    private UserSettings _settings = null!;
    private int _builds;

    [TestInitialize]
    public void UseTemporaryState()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        _settings = GetRequiredService<UserSettings>();
        _settings.StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
    }

    [TestCleanup]
    public void ClearDirectory() => Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);

    private ProfilerToolCache Cache(Func<ProfilerBuildRequest, CancellationToken, Task>? build = null) =>
        new(GetRequiredService<IWinappDirectoryService>()) { Build = build ?? Publish };

    private ProfilerTool Tool(ProfilerToolCache? cache = null) => new(cache ?? Cache(), _settings, _profiler, TestAnsiConsole);

    private Task Publish(ProfilerBuildRequest request, CancellationToken token)
    {
        Interlocked.Increment(ref _builds);
        foreach (var file in ProfilerToolCache.RequiredFiles(request.Parts).Append("runtime-extra.dll"))
        {
            var path = Path.Join(request.Output, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
        }
        return Task.CompletedTask;
    }

    [TestMethod]
    public async Task ConcurrentCallersBuildOnceAndLaterOnesNotAtAll()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Build(ProfilerBuildRequest request, CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await Publish(request, token);
        }

        var first = Cache(Build).GetAsync(ProfilerParts.Reader, null, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var second = Cache(Build).GetAsync(ProfilerParts.Reader, null, timeout.Token);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var waiter = Cache(Build).GetAsync(ProfilerParts.Reader, null, canceled.Token);
        await canceled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter);
        release.SetResult();
        var folders = await Task.WhenAll(first, second).WaitAsync(timeout.Token);

        Assert.AreEqual(1, _builds);
        Assert.AreEqual(folders[0], folders[1]);
        Assert.AreEqual(folders[0], Cache().Find(ProfilerParts.Reader));
        // The native parts are a separate, larger build.
        Assert.IsNull(Cache().Find(ProfilerParts.Full));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ABuildThatFailsKeepsWhatWasThere(bool fails)
    {
        var token = TestContext.CancellationToken;
        var folder = await Cache().GetAsync(ProfilerParts.Reader, null, token);
        File.Delete(Path.Join(folder, "runtime-extra.dll"));
        var broken = Cache((request, _) =>
        {
            File.WriteAllText(Path.Join(request.Output, ProfilerToolCache.Executable), "partial");
            return fails ? throw new IOException("build failed") : Task.CompletedTask;
        });

        await Assert.ThrowsAsync<Exception>(() => broken.GetAsync(ProfilerParts.Reader, null, token));
        Assert.AreEqual("fixture", File.ReadAllText(Path.Join(folder, ProfilerToolCache.Executable)));

        Assert.AreEqual(folder, await Cache().GetAsync(ProfilerParts.Reader, null, token));
        Assert.IsTrue(File.Exists(Path.Join(folder, "runtime-extra.dll")));
    }

    [TestMethod]
    public async Task ABuildWithNativePartsAlsoReads()
    {
        var full = await Cache().GetAsync(ProfilerParts.Full, null, TestContext.CancellationToken);

        Assert.IsTrue(File.Exists(Path.Join(full, Native)));
        Assert.AreEqual(full, Cache().Find(ProfilerParts.Reader));
    }

    [TestMethod]
    public async Task TheDesktopAppIsABuildOfItsOwn()
    {
        var token = TestContext.CancellationToken;
        TestAnsiConsole.Input.PushTextWithEnter("y");
        var app = await Tool().LocateAsync(ProfilerParts.App, json: false, token);

        Assert.AreEqual("WinUIProfiler.App.exe", Path.GetFileName(app.Executable));
        Assert.IsTrue(File.Exists(app.Executable));
        Assert.Contains("desktop app needs Git, PowerShell,", TestAnsiConsole.Output);
        // It has no command line, so it can't read a recording.
        Assert.IsNull(Cache().Find(ProfilerParts.Reader));
        var full = await Cache().GetAsync(ProfilerParts.Full, null, token);
        Assert.AreEqual(full, Cache().Find(ProfilerParts.Reader));
        Assert.AreEqual(app.Directory, Cache().Find(ProfilerParts.App));
        Assert.AreEqual(2, _builds);
    }

    [TestMethod]
    public async Task AFolderWithATooLongPathForTheDesktopAppIsSaidBeforeTheBuild()
    {
        var stage = _tempDirectory.CreateSubdirectory(new string('a', 80)).FullName;

        var error = await Assert.ThrowsExactlyAsync<PathTooLongException>(() => ProfilerSourceBuild.BuildAsync(
            new(stage, stage, "x64", ProfilerParts.App, null), TestContext.CancellationToken));

        Assert.Contains("Set WINAPP_CLI_CACHE_DIRECTORY to a folder with a shorter path", error.Message);
    }

    [TestMethod]
    public async Task TheFirstUseAsksAndRemembersTheAnswer()
    {
        TestAnsiConsole.Input.PushTextWithEnter("y");
        var profiler = await Tool().LocateAsync(ProfilerParts.Reader, json: false, TestContext.CancellationToken);

        Assert.IsTrue(File.Exists(profiler.Executable));
        Assert.Contains("github.com/microsoft/microsoft-ui-xaml", TestAnsiConsole.Output);
        Assert.AreEqual("allow", _settings.Get(UserSettings.PerfProfiler).Value);
        // Doesn't ask again: there is no answer to read.
        await Tool().LocateAsync(ProfilerParts.Full, json: true, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task WithoutAnAnswerNothingIsBuilt()
    {
        TestAnsiConsole.Input.PushTextWithEnter("n");
        var refused = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.Reader, json: false, TestContext.CancellationToken));
        var script = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.Reader, json: true, TestContext.CancellationToken));

        foreach (var error in new[] { refused, script })
        {
            Assert.AreEqual("profiler_consent_required", error.Code);
            Assert.Contains("winapp config set perf.profiler allow", error.Message);
        }
        Assert.AreEqual(0, _builds);
    }

    [TestMethod]
    public async Task TurnedOffMeansOffEvenWithAnOwnBuild()
    {
        _settings.Set(UserSettings.PerfProfiler, new("off"));
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_tempDirectory));

        var error = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.Reader, json: true, TestContext.CancellationToken));

        Assert.AreEqual("profiler_unavailable", error.Code);
    }

    [TestMethod]
    public async Task AnOwnBuildNeedsNoConsentButItsParts()
    {
        var own = FakeProfiler.Install(_tempDirectory);
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, own);

        Assert.AreEqual(own, (await Tool().LocateAsync(ProfilerParts.Reader, json: true, TestContext.CancellationToken)).Directory);
        var noNativeParts = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.Full, json: true, TestContext.CancellationToken));
        Assert.Contains("Build-Cli.ps1", noNativeParts.Message);
        var noApp = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.App, json: true, TestContext.CancellationToken));
        Assert.Contains("Build-App.ps1", noApp.Message);
        Assert.EndsWith(Path.Join(own, "App") + ".", noApp.Message);

        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, _tempDirectory.FullName);
        var wrongFolder = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().LocateAsync(ProfilerParts.Reader, json: true, TestContext.CancellationToken));
        Assert.Contains($"no {ProfilerToolCache.Executable} in it", wrongFolder.Message);
        Assert.AreEqual(0, _builds);
    }

    [TestMethod]
    [DataRow(2, "Unknown option --creation-time.\nUsage: ...", "performance_error", "doesn't match this winapp version: Unknown option --creation-time.")]
    [DataRow(3, "The trace is damaged.", "performance_error", "could not answer. The trace is damaged.")]
    [DataRow(-1073741819, "", "performance_error", "stopped unexpectedly with exit code -1073741819.")]
    [DataRow(unchecked((int)0x80008096), "You must install or update .NET", "profiler_unavailable", "winget install Microsoft.DotNet.Runtime.10")]
    public async Task FailuresSayWhatWentWrong(int exitCode, string printed, string code, string message)
    {
        _profiler.Answers["info"] = _ => new(exitCode, "", printed);

        var error = await Assert.ThrowsExactlyAsync<ProfilerException>(() =>
            Tool().RunAsync(new(_tempDirectory.FullName, "test"), ["info"], json: true, TestContext.CancellationToken));

        Assert.AreEqual(code, error.Code);
        Assert.EndsWith(message, error.Message);
    }
}
