// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Tests;

/// <summary><c>winapp perf start --launch</c> with a fake launcher and a fake ETW. The app is a real process.</summary>
[TestClass]
[DoNotParallelize]
public class PerfStartLaunchTests : BaseCommandTests
{
    private const string AppId = "Contoso.MyApp_fakefamily!App";
    private readonly PerfEtwTests.FakeEtwApi etw = new() { StartedHandle = 123 };
    private readonly FakeAppLauncherService launcher = new();
    private Task<int>? recorder;
    private Process? app;

    private string Output => Path.Join(_tempDirectory.FullName, "capture");
    private string Exe => Path.Join(_tempDirectory.FullName, "App.exe");

    protected override IServiceCollection ConfigureServices(IServiceCollection services) => services
        .AddSingleton<IAppLauncherService>(launcher)
        .AddSingleton(provider => new PerfCaptureService(provider.GetRequiredService<IWinappDirectoryService>(), launcher)
        {
            StartElevatedWorker = (_, arguments) => recorder = PerfRecorderTests.RunWorker(arguments, etw),
        });

    [TestInitialize]
    public void CreateApps()
    {
        File.WriteAllText(Exe, "");
        launcher.FakeRegisteredLocation = _tempDirectory.CreateSubdirectory("package").FullName;
        File.WriteAllText(Path.Join(launcher.FakeRegisteredLocation, "AppxManifest.xml"), """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Applications><Application Id="App" Executable="App.exe" EntryPoint="Windows.FullTrustApplication" /></Applications>
            </Package>
            """);
        launcher.LaunchOverride = StartApp;
    }

    [TestCleanup]
    public async Task EndRecordingAndApp()
    {
        if (recorder is not null)
        {
            await GetRequiredService<PerfCaptureService>()
                .ControlAsync(PerfCaptureDocument.Load(Output).Id, "stop", null, CancellationToken.None);
            await recorder.WaitAsync(TimeSpan.FromSeconds(35));
        }
        app?.Kill();
        app?.Dispose();
    }

    [TestMethod]
    [DataRow("", "Choose the app to record: --app for a running app, or --launch to start one.")]
    [DataRow("--app 1 --launch {exe}", "Use either --app or --launch, not both.")]
    [DataRow("--app 1 --args x", "--args, --working-directory and --winui only work together with --launch.")]
    [DataRow("--app 1 --working-directory {folder}", "--args, --working-directory and --winui only work together with --launch.")]
    [DataRow("--app 1 --winui {folder}", "--args, --working-directory and --winui only work together with --launch.")]
    [DataRow("--launch {exe} --mode attach --stacks all", "--stacks all needs an elevated recording.")]
    [DataRow("--launch {exe} --markers {exe}", "App.exe, line 1: ")]
    [DataRow("--launch Missing.exe", "There is no file 'Missing.exe'.")]
    [DataRow("--launch Contoso.MyApp_fakefamily!", "There is no file 'Contoso.MyApp_fakefamily!'.")]
    [DataRow("--launch {folder}", "isn't an .exe.")]
    [DataRow("--launch {exe} --working-directory {folder}\\Missing", "\\Missing' doesn't exist.")]
    [DataRow($"--launch {AppId} --working-directory {{folder}}", "--working-directory needs the path of an .exe.")]
    [DataRow("--launch Contoso.MyApp_fakefamily!Other", $"has no app 'Other'. Use {AppId}.")]
    [DataRow($"--launch {AppId}", "The package 'Contoso.MyApp_fakefamily' isn't installed for your user account.", false)]
    public async Task WrongInputIsRejectedBeforeAnythingStarts(string options, string message, bool installed = true)
    {
        launcher.FakePackageFullName = installed ? launcher.FakePackageFullName : null;
        var (code, error) = await StartErrorAsync([.. options.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(option =>
            option.Replace("{exe}", Exe, StringComparison.Ordinal).Replace("{folder}", _tempDirectory.FullName, StringComparison.Ordinal))]);

        Assert.AreEqual("invalid_arguments", code);
        Assert.Contains(message, error);
        Assert.IsFalse(Directory.Exists(Output));
        Assert.IsEmpty(launcher.LaunchExecutableCalls);
        Assert.IsEmpty(launcher.LaunchCalls);
    }

    [TestMethod]
    public async Task AppIsRecordedFromItsStart()
    {
        Assert.AreEqual(0, await StartAsync("--launch", Exe, "--args=--json", "--working-directory", _tempDirectory.FullName));

        var capture = PerfCaptureDocument.Load(Output);
        Assert.AreEqual("recording", capture.State);
        Assert.AreEqual(PerfProfileModes.Elevated, capture.Mode);
        Assert.AreEqual("recorded from launch (elevated session)", capture.StartupCoverage);
        Assert.AreEqual(app!.Id, capture.Target!.Pid);
        Assert.AreEqual(Environment.ProcessId, capture.Launcher!.Pid);
        Assert.AreEqual("App.exe", etw.EnabledScopeName);
        Assert.IsEmpty(etw.StateRequests, "The recording has everything that the app creates.");
        Assert.AreEqual((Exe, "--json", _tempDirectory.FullName), launcher.LaunchExecutableCalls.Single());
        Assert.AreEqual(LaunchStdioMode.Suppress, launcher.LastLaunchStdioMode);
        Assert.StartsWith($"Started App.exe (PID {app.Id}).", TestAnsiConsole.Output);
    }

    [TestMethod]
    public async Task OwnLaunchStepsReplaceTheUsualOnes()
    {
        const string steps = """
            {
              "version": 1,
              "providers": [ { "name": "Contoso.App" } ],
              "milestones": [ { "provider": "Contoso.App", "event": "Ready", "label": "Ready" } ], // my step
            }
            """;
        var file = Path.Join(_tempDirectory.FullName, "steps.json");
        File.WriteAllText(file, steps);
        Assert.AreEqual(0, await StartAsync("--launch", Exe, "--markers", file));

        Assert.AreEqual(steps, File.ReadAllText(Path.Join(Output, PerfLaunchSteps.FileName)));
        var usual = PerfLaunchSteps.Parse(PerfLaunchSteps.DefaultText, PerfLaunchSteps.FileName).Select(source => source.Id);
        Assert.Contains(PerfLaunchSteps.SourceId("Contoso.App"), etw.EnabledProviders);
        Assert.IsEmpty(etw.EnabledProviders.Intersect(usual));
    }

    [TestMethod]
    public async Task InstalledAppThatAlreadyRunsIsRecordedWithoutItsLaunch()
    {
        StartApp().Dispose();
        launcher.FakeProcessId = (uint)app!.Id;
        Assert.AreEqual(0, await StartAsync("--launch", AppId, "--args", "x"));

        var capture = PerfCaptureDocument.Load(Output);
        Assert.AreEqual("attached-to-existing; startup not recorded", capture.StartupCoverage);
        Assert.AreEqual(app.Id, capture.Target!.Pid);
        Assert.IsNull(capture.Launcher);
        Assert.Contains(PerfProviders.Direct3D11, etw.StateRequests);
        Assert.AreEqual(launcher.FakePackageFullName, etw.EnabledScopeName);
        Assert.AreEqual((AppId, "x"), launcher.LaunchCalls.Single());
        Assert.StartsWith($"{AppId} was already running (PID {app.Id})", TestAnsiConsole.Output);
    }

    [TestMethod]
    public async Task AttachModeConnectsRightAfterTheStart()
    {
        launcher.LaunchOverride = () =>
        {
            if (recorder is not null)
            {
                var started = StartApp();
                etw.TargetPid = app!.Id;
                return started;
            }
            recorder = PerfRecorderTests.RunWorker(launcher.LaunchExecutableCalls[^1].Arguments!, etw);
            return new FakeLaunchedProcess(1, 0);
        };
        Assert.AreEqual(0, await StartAsync("--launch", Exe, "--mode", "attach"));

        var capture = PerfCaptureDocument.Load(Output);
        Assert.AreEqual(PerfProfileModes.Attach, capture.Mode);
        Assert.AreEqual("post-launch attachment; early startup may be missing", capture.StartupCoverage);
        Assert.AreEqual(app!.Id, capture.Target!.Pid);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AppThatWindowsCannotStartEndsTheRecording(bool installed)
    {
        const int notAnApp = 193;
        launcher.LaunchExecutableThrows = new Win32Exception(notAnApp);
        launcher.LaunchByAumidThrows = Marshal.GetExceptionForHR(unchecked((int)0x80070000 | notAnApp));
        var (code, error) = await StartErrorAsync("--launch", installed ? AppId : Exe);

        Assert.AreEqual("performance_error", code);
        Assert.StartsWith($"Windows can't start {(installed ? AppId : "App.exe")}: ", error);
        Assert.DoesNotContain("%1", error);
        Assert.AreEqual("requested", PerfCaptureDocument.Load(Output).StopReason);
    }

    [TestMethod]
    public async Task AppThatClosesAtOnceEndsTheRecording()
    {
        launcher.LaunchOverride = () =>
        {
            StartApp().Dispose();
            app!.Kill();
            app.WaitForExit();
            return new FakeLaunchedProcess((uint)app.Id, 3);
        };
        var (code, error) = await StartErrorAsync("--launch", Exe);

        Assert.AreEqual("performance_error", code);
        Assert.StartsWith("App.exe exited right after launch (exit code 3), so the recording ended.", error);
        Assert.IsTrue(PerfCaptureDocument.Load(Output).Finalized);
    }

    [TestMethod]
    [DataRow("stopping")]
    [DataRow("failed")]
    public async Task AppThatStartsAfterTheRecordingEndedIsReported(string state)
    {
        using var closed = new ManualResetEventSlim(state != "stopping");
        etw.BeforeStop = closed.Wait;
        var closing = Task.CompletedTask;
        launcher.LaunchOverride = () =>
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => PerfCaptureDocument.Load(Output).State == state, TimeSpan.FromSeconds(30)));
            closing = Task.Delay(1000).ContinueWith(_ => closed.Set(), TaskScheduler.Default);
            return StartApp();
        };
        var (_, error) = await StartErrorAsync("--launch", Exe, "--duration-sec", "1");
        await closing;

        Assert.StartsWith("The recording ended before the app had started.", error);
        Assert.EndsWith($"App.exe is still running (PID {app!.Id}).", error);
    }

    [TestMethod]
    public async Task CancellingTheLaunchEndsTheRecording()
    {
        using var cancelled = new CancellationTokenSource();
        launcher.LaunchOverride = () =>
        {
            cancelled.Cancel();
            return StartApp();
        };
        var (code, _) = await StartErrorAsync(["--launch", Exe], cancelled.Token);

        Assert.AreEqual("cancelled", code);
        Assert.AreEqual("requested", PerfCaptureDocument.Load(Output).StopReason);
    }

    private LaunchedProcess StartApp()
    {
        app = Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "ping.exe"), "-n 120 127.0.0.1")
        {
            UseShellExecute = false, CreateNoWindow = true,
        })!;
        return new(Process.GetProcessById(app.Id));
    }

    private Task<int> StartAsync(params string[] options) => StartAsync(options, TestContext.CancellationToken);

    private Task<int> StartAsync(string[] options, CancellationToken token) => ParseAndInvokeWithCaptureAsync(
        GetRequiredService<PerfCommand>(), ["start", "--output", Output, .. options], token);

    private Task<(string Code, string Message)> StartErrorAsync(params string[] options) =>
        StartErrorAsync(options, TestContext.CancellationToken);

    private async Task<(string Code, string Message)> StartErrorAsync(string[] options, CancellationToken token)
    {
        var previous = Console.Error;
        using var stderr = new StringWriter();
        Console.SetError(stderr);
        try
        {
            Assert.AreEqual(1, await StartAsync([.. options, "--json"], token));
        }
        finally
        {
            Console.SetError(previous);
        }
        using var error = JsonDocument.Parse(stderr.ToString());
        return (error.RootElement.GetProperty("code").GetString()!, error.RootElement.GetProperty("message").GetString()!);
    }
}
