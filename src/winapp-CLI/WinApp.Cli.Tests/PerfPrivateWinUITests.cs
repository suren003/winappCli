// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Models;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>
/// Recordings of an app that starts with the user's own WinUI DLLs. A fake profiler starts the app, which is a real
/// process, and the recorder works with a fake ETW.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PerfPrivateWinUITests : BaseCommandTests
{
    private const string AppId = "TestPackage_fakefamily!TestApp";
    private const string Prepared = "prepared-folder";
    private const int LauncherPid = 77;

    private readonly FakeProfiler _profiler = new();
    private readonly PerfEtwTests.FakeEtwApi _etw = new() { StartedHandle = 123 };
    private readonly FakeAppLauncherService _launcher = new();
    private readonly FakeProjectRunService _projects = new();
    private Task<int>? _recorder;
    private Process? _app;

    private string Exe => Path.Join(_tempDirectory.FullName, "App.exe");
    private string Own => Path.Join(_tempDirectory.FullName, "own");
    private string Output => Path.Join(_tempDirectory.FullName, "capture");

    /// <summary>What winapp asked the profiler for, in this order.</summary>
    private string Steps => string.Join(' ', _profiler.Runs.Select(run => run[1]));

    protected override IServiceCollection ConfigureServices(IServiceCollection services) => services
        .AddSingleton<IProcessRunner>(_profiler)
        .AddSingleton<IAppLauncherService>(_launcher)
        .AddSingleton<IProjectRunService>(_projects)
        .AddSingleton<IMsixService>(new FakeMsixService())
        .AddSingleton<IPackageRegistrationService>(new FakePackageRegistrationService())
        .AddSingleton<INugetService, FakeNugetService>()
        .AddSingleton(provider => new PerfCaptureService(provider.GetRequiredService<IWinappDirectoryService>(), _launcher)
        {
            StartElevatedWorker = (_, arguments) => _recorder = PerfRecorderTests.RunWorker(arguments, _etw),
        });

    [TestInitialize]
    public void CreateAppAndProfiler()
    {
        TestAnsiConsole.Profile.Width = 1000;
        File.WriteAllText(Exe, "");
        // The folder is a build output for 'run', and the place of the installed package for 'perf start'.
        File.WriteAllText(Path.Join(_tempDirectory.FullName, "AppxManifest.xml"), RunCommandTests.TestManifestContent);
        _launcher.FakeRegisteredLocation = _tempDirectory.FullName;
        _launcher.LaunchOverride = () =>
        {
            _recorder = PerfRecorderTests.RunWorker(_launcher.LaunchExecutableCalls[^1].Arguments!, _etw);
            return new FakeLaunchedProcess(1, 0);
        };
        Directory.CreateDirectory(Own);
        File.WriteAllText(Path.Join(Own, "Microsoft.UI.Xaml.dll"), "");
        File.WriteAllText(Path.Join(Own, "Microsoft.UI.Xaml.Controls.dll"), "");

        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory, full: true));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
        _profiler.Answers["private-runtime cleanup"] = _ => FakeProfiler.Json("""{ "removed": [], "kept": [] }""");
        _profiler.Answers["private-runtime prepare"] = _ => FakeProfiler.Json($$"""{ "prepared": "{{Prepared}}" }""");
        _profiler.Answers["private-runtime launch"] = _ => Started(StartApp());
        _profiler.Answers["private-runtime remove"] = _ => FakeProfiler.Json("""{ "removed": true }""");
    }

    [TestCleanup]
    public async Task EndRecordingAndApp()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        if (_recorder is not null)
        {
            await GetRequiredService<PerfCaptureService>()
                .ControlAsync(PerfCaptureDocument.Load(Output).Id, "stop", null, CancellationToken.None);
            await _recorder.WaitAsync(TimeSpan.FromSeconds(35));
        }
        _app?.Kill();
        _app?.Dispose();
    }

    [TestMethod]
    [DataRow(false, PerfProfileModes.Elevated, "recorded from launch (elevated session)")]
    [DataRow(true, PerfProfileModes.Attach, "post-launch attachment; early startup may be missing")]
    public async Task AppStartsWithTheDllsWhenTheRecorderIsReady(bool packaged, string mode, string coverage)
    {
        var (recorderWasReady, sessionsAtLaunch) = (false, 0);
        _profiler.Answers["private-runtime launch"] = _ =>
        {
            (recorderWasReady, sessionsAtLaunch) = (_recorder is not null, _etw.StartCalls);
            return Started(StartApp());
        };
        string[] app = packaged ? [AppId] : [Exe, "--args=/x \"two words\""];
        var (code, _) = await StartAsync(["--winui", Own, "--mode", mode, "--launch", .. app]);

        Assert.AreEqual(0, code);
        Assert.IsTrue(recorderWasReady);
        Assert.AreEqual(mode == PerfProfileModes.Elevated ? 1 : 0, sessionsAtLaunch);
        Assert.AreSequenceEqual(
        [
            "private-runtime cleanup --json",
            $"private-runtime prepare {(packaged ? "--aumid " + AppId : "--exe " + Exe)} --dlls {Own} --json",
            $"private-runtime launch --prepared {Prepared} --trust-local-binaries {(packaged ? "" : "--arguments /x \"two words\" ")}--json",
        ], _profiler.Runs.Select(run => string.Join(' ', run)).ToArray());
        Assert.IsEmpty(_launcher.LaunchCalls);

        var capture = PerfCaptureDocument.Load(Output);
        Assert.AreEqual(PerfProcessIdentity.Read(_app!), capture.Target);
        Assert.AreEqual(coverage, capture.StartupCoverage);
        Assert.AreEqual(Own, capture.WinUIFolder);
        Assert.AreEqual(LauncherPid, capture.WinUILauncherPid);
        Assert.StartsWith($"Started {(packaged ? AppId : "App.exe")} (PID {_app!.Id}) with WinUI from {Own}.", TestAnsiConsole.Output);
    }

    [TestMethod]
    [DataRow("prepare", "Turn on Developer Mode in Windows Settings.")]
    [DataRow("launch", "Close all instances of the app first: App (PID 5).")]
    public async Task FailureIsExplainedAndLeavesNothingBehind(string step, string problem)
    {
        _profiler.Answers["private-runtime cleanup"] = _ => new(3, "", "The folder is in use.");
        _profiler.Answers["private-runtime " + step] = _ => new(3, "", problem + "\r\n");

        Assert.AreEqual((ProfilerException.Failed, problem), await StartErrorAsync("--launch", Exe, "--winui", Own));

        if (step == "prepare")
        {
            Assert.AreEqual("cleanup prepare", Steps);
            Assert.IsFalse(Directory.Exists(Output));
        }
        else
        {
            Assert.AreEqual("cleanup prepare launch remove", Steps);
            Assert.AreEqual(Prepared, FakeProfiler.Option(_profiler.Runs[^1], "--prepared"));
            Assert.AreEqual("requested", PerfCaptureDocument.Load(Output).StopReason);
        }
    }

    [TestMethod]
    public async Task AppThatClosesAtOnceEndsTheRecording()
    {
        _profiler.Answers["private-runtime launch"] = _ =>
        {
            var answer = Started(StartApp());
            _app!.Kill();
            _app.WaitForExit();
            return answer;
        };
        var (_, message) = await StartErrorAsync("--launch", Exe, "--winui", Own);

        Assert.StartsWith("App.exe exited right after launch, so the recording ended.", message);
        Assert.AreEqual("cleanup prepare launch remove", Steps);
        Assert.IsTrue(PerfCaptureDocument.Load(Output).Finalized);
    }

    [TestMethod]
    public async Task SlowStartDoesNotShortenTheRecording()
    {
        var start = TimeSpan.FromSeconds(1.5);
        _profiler.Answers["private-runtime launch"] = _ =>
        {
            Thread.Sleep(start);
            return Started(StartApp());
        };
        var (code, _) = await StartAsync("--launch", Exe, "--winui", Own, "--duration-sec", "1");
        await _recorder!.WaitAsync(TimeSpan.FromSeconds(35), TestContext.CancellationToken);

        Assert.AreEqual(0, code);
        var capture = PerfCaptureDocument.Load(Output);
        Assert.AreEqual("duration", capture.StopReason);
        Assert.IsGreaterThanOrEqualTo(start + TimeSpan.FromSeconds(1), Stopwatch.GetElapsedTime(capture.ReadyQpc!.Value, capture.StopQpc!.Value));
    }

    [TestMethod]
    [DataRow("--launch {exe} --winui {folder}\\Missing", "The WinUI folder '{folder}\\Missing' doesn't exist.")]
    [DataRow("--launch {exe} --winui {folder}", "'{folder}' has no Microsoft.UI.Xaml.dll.")]
    [DataRow("--launch {exe} --winui {own} --working-directory {folder}", "--winui can't be combined with --working-directory.")]
    [DataRow($"--launch {AppId} --winui {{own}} --args x", "A packaged app can't get arguments")]
    [DataRow($"--launch {AppId} --winui {{own}}", $"{AppId} is an x86 app.", "x86")]
    [DataRow("--launch {x86} --winui {own}", "ping.exe is an x86 app.")]
    public async Task WrongInputIsRejectedBeforeTheProfilerRuns(string options, string message, string architecture = "x64")
    {
        _launcher.FakePackageFullName = $"TestPackage_1.0.0.0_{architecture}__fakefamily";
        var (code, error) = await StartErrorAsync(Fill(options).Split(' '));

        Assert.AreEqual("invalid_arguments", code);
        Assert.StartsWith(Fill(message), error);
        Assert.IsEmpty(_profiler.Runs);
        Assert.IsFalse(Directory.Exists(Output));

        string Fill(string text) => text
            .Replace("{exe}", Exe, StringComparison.Ordinal)
            .Replace("{x86}", Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "ping.exe"), StringComparison.Ordinal)
            .Replace("{own}", Own, StringComparison.Ordinal)
            .Replace("{folder}", _tempDirectory.FullName, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("off", ProfilerException.Unavailable)]
    [DataRow("ask", ProfilerException.ConsentRequired)]
    public async Task NothingStartsWithoutPermissionForTheProfiler(string permission, string expected)
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        GetRequiredService<UserSettings>().Set(UserSettings.PerfProfiler, new(permission));

        var (start, _) = await StartErrorAsync("--launch", Exe, "--winui", Own);
        var (_, run) = await RunAsync(CreateProject(ProjectPackaging.Unpackaged), "--json");

        Assert.AreEqual(expected, start);
        Assert.AreEqual(expected, Error(run).Code);
        Assert.IsEmpty(_profiler.Runs);
        Assert.IsEmpty(_projects.BuildAndResolveCalls);
        Assert.IsFalse(Directory.Exists(Output));
    }

    [TestMethod]
    public async Task RunNamesTheDllsAndKeepsTheFolderOfTheRunningApp()
    {
        var (code, _) = await RunAsync(_tempDirectory.FullName, "--profile-mode", "elevated", "--detach", "--json");

        Assert.AreEqual(0, code);
        using var result = JsonDocument.Parse(TestAnsiConsole.Output[TestAnsiConsole.Output.IndexOf('{')..]);
        Assert.AreEqual(_app!.Id, result.RootElement.GetProperty("ProcessId").GetInt32());
        Assert.AreEqual(Own, result.RootElement.GetProperty("Profile").GetProperty("WinUIFolder").GetString());
        Assert.AreEqual("cleanup prepare launch", Steps);
        Assert.AreEqual(AppId, FakeProfiler.Option(_profiler.Runs[1], "--aumid"));
        Assert.AreEqual(PerfProcessIdentity.Read(_app), PerfCaptureDocument.Load(Output).Target);
    }

    [TestMethod]
    public async Task RunRemovesTheFolderAfterTheAppHasClosed()
    {
        var appHadClosed = false;
        _profiler.Answers["private-runtime launch"] = _ => Started(StartApp("cmd.exe", "/c ping -n 2 127.0.0.1 >nul & exit 5"));
        _profiler.Answers["private-runtime remove"] = _ =>
        {
            appHadClosed = _app!.HasExited;
            return FakeProfiler.Json("""{ "removed": true }""");
        };
        var (code, _) = await RunAsync(CreateProject(ProjectPackaging.Unpackaged));

        Assert.AreEqual(5, code);
        Assert.AreEqual("cleanup prepare launch remove", Steps);
        Assert.IsTrue(appHadClosed);
        Assert.AreEqual(Exe, FakeProfiler.Option(_profiler.Runs[1], "--exe"));
        Assert.AreEqual("target-exited", PerfCaptureDocument.Load(Output).StopReason);
    }

    [TestMethod]
    public async Task RunStartsAConsoleAppByItsAppIdInsteadOfItsAlias()
    {
        _profiler.Answers["private-runtime launch"] = _ => Started(StartApp("ping.exe", "-n 2 127.0.0.1"));

        var (code, _) = await RunAsync(CreateProject(ProjectPackaging.Packaged, "Exe"));

        Assert.AreEqual(0, code);
        Assert.AreEqual("cleanup prepare launch remove", Steps);
        Assert.AreEqual(AppId, FakeProfiler.Option(_profiler.Runs[1], "--aumid"));
    }

    [TestMethod]
    [DataRow("--with-alias", "--profile-winui can't start the app through its alias. Remove --with-alias or --profile-winui.")]
    [DataRow("--watch", "it can't be combined with --profile.")]
    [DataRow("--detach", "has no Microsoft.UI.Xaml.Controls.dll.", false)]
    public async Task RunRejectsWhatCannotWorkBeforeItBuilds(string option, string message, bool bothDlls = true)
    {
        if (!bothDlls)
        {
            File.Delete(Path.Join(Own, "Microsoft.UI.Xaml.Controls.dll"));
        }
        var (code, _) = await RunAsync(CreateProject(ProjectPackaging.Packaged), option);

        Assert.AreEqual(1, code);
        Assert.Contains(message, ConsoleStdErr.ToString());
        Assert.IsEmpty(_profiler.Runs);
        Assert.IsEmpty(_projects.BuildAndResolveCalls);
    }

    /// <summary>A project that has been built when <c>run</c> gets it.</summary>
    private string CreateProject(ProjectPackaging packaging, string outputType = "WinExe")
    {
        var project = new FileInfo(Path.Join(_tempDirectory.FullName, "App.csproj"));
        File.WriteAllText(project.FullName, "<Project />");
        _projects.BuildOutcome = new(new(project, _tempDirectory.FullName, packaging == ProjectPackaging.Unpackaged ? Exe : null,
            packaging, SelfContained: true, "x64", OutputType: outputType), 0);
        return project.FullName;
    }

    private Process StartApp(string program = "ping.exe", string arguments = "-n 120 127.0.0.1")
    {
        _app = Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, program), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
        })!;
        _etw.TargetPid = _app.Id;
        return _app;
    }

    /// <summary>What the profiler prints when the app has loaded the DLLs.</summary>
    private static ProcessRunResult Started(Process app) => FakeProfiler.Json($$"""
        { "processId": {{app.Id}}, "creationTimeFileTime": {{app.StartTime.ToFileTimeUtc()}}, "launcherProcessId": {{LauncherPid}} }
        """);

    private Task<(int Code, string Error)> StartAsync(params string[] options) =>
        InvokeAsync(GetRequiredService<PerfCommand>(), ["start", "--output", Output, .. options]);

    private async Task<(string Code, string Message)> StartErrorAsync(params string[] options)
    {
        var (code, error) = await StartAsync([.. options, "--json"]);
        Assert.AreEqual(1, code);
        return Error(error);
    }

    private Task<(int Code, string Error)> RunAsync(string input, params string[] options) =>
        InvokeAsync(GetRequiredService<RunCommand>(), [input, "--profile", Output, "--profile-winui", Own, .. options]);

    private async Task<(int Code, string Error)> InvokeAsync(Command command, string[] arguments)
    {
        var previous = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            return (await ParseAndInvokeWithCaptureAsync(command, arguments), error.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    private static (string Code, string Message) Error(string json)
    {
        using var error = JsonDocument.Parse(json);
        return (error.RootElement.GetProperty("code").GetString()!, error.RootElement.GetProperty("message").GetString()!);
    }
}
