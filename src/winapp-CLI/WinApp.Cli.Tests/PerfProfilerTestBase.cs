// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using WinApp.Cli.Commands;
using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>Runs <c>winapp perf analyze</c> on a small recording, with a profiler that gives prepared answers.</summary>
[DoNotParallelize]
public abstract class PerfProfilerTestBase : BaseCommandTests
{
    private protected readonly FakeProfiler _profiler = new();
    private protected DirectoryInfo _capture = null!;

    protected override IServiceCollection ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IProcessRunner>(_profiler);

    [TestInitialize]
    public void UsePreparedProfiler()
    {
        _capture = FakeProfiler.CreateCapture();
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, FakeProfiler.Install(_testCacheDirectory));
        GetRequiredService<UserSettings>().StateDirectory = _tempDirectory.CreateSubdirectory("state").FullName;
    }

    [TestCleanup]
    public void RemoveCapture()
    {
        Environment.SetEnvironmentVariable(ProfilerTool.DirectoryVariable, null);
        _capture.Delete(recursive: true);
    }

    private protected Task<ProfilerResult> QueryAsync(PerfQueryOptions options) =>
        GetRequiredService<ProfilerQuery>().ExecuteAsync(_capture.FullName, options, json: true, TestContext.CancellationToken);

    private protected async Task<(int Code, string Output)> AnalyzeAsync(params string[] options)
    {
        var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["analyze", _capture.FullName, .. options]);
        return (code, TestAnsiConsole.Output.Replace("\r\n", "\n"));
    }

    private protected async Task<(string Stdout, string Stderr, int Code)> RunJsonAsync(params string[] options)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var code = await ParseAndInvokeWithCaptureAsync(GetRequiredService<PerfCommand>(), ["analyze", _capture.FullName, .. options, "--json"]);
            return (stdout.ToString(), stderr.ToString(), code);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}