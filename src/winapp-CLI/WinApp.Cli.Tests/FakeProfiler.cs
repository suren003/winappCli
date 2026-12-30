// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Services;
using WinApp.Cli.Services.Performance;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Tests;

/// <summary>
/// A WinUI Profiler that prints prepared answers. They have the shape and field names of real ones, for a small app
/// whose session starts 2 ms after the recording was ready.
/// </summary>
internal sealed class FakeProfiler : IProcessRunner
{
    public const int Pid = 4242;

    /// <summary>What follows <c>record</c> and the other commands, in the order winapp ran them.</summary>
    public List<string[]> Runs { get; } = [];

    /// <summary>The result of each command, which can depend on its arguments.</summary>
    public Dictionary<string, Func<string[], ProcessRunResult>> Answers { get; } = new()
    {
        ["record"] = _ => Json(Record()),
        ["launch"] = _ => Json(Launch),
        ["frames"] = _ => Json(Frames),
        ["interesting"] = _ => Json(Interesting),
        ["attribution"] = _ => Json(Attribution),
        ["objects"] = _ => Json(Objects),
        ["timeline"] = _ => Json(Timeline),
        ["events"] = _ => Json(Events),
        ["summary"] = _ => Json(Summary),
    };

    public IEnumerable<string> Commands => Runs.Select(run => run[0]);

    public static ProcessRunResult Json(string text) => new(0, text, "");

    public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = request.Arguments.ToArray();
        Runs.Add(arguments);
        if (arguments[0] == "record")
        {
            File.WriteAllText(Option(arguments, "--out")!, "a session");
        }
        return Task.FromResult(Answers[arguments[0]](arguments));
    }

    public static string? Option(string[] arguments, string name) =>
        Array.IndexOf(arguments, name) is >= 0 and var index ? arguments[index + 1] : null;

    /// <summary>Makes a folder that looks like a profiler build.</summary>
    public static string Install(DirectoryInfo parent, string name = "profiler-build")
    {
        var folder = parent.CreateSubdirectory(name).FullName;
        foreach (var file in new[] { ProfilerToolCache.Executable, "WinUIProfiler.Cli.dll", "WinUIProfiler.Core.dll" })
        {
            File.WriteAllText(Path.Join(folder, file), name);
        }
        return folder;
    }

    /// <summary>A finished recording from launch with one winapp frame, <c>c1</c>, which is the profiler's frame 1.</summary>
    public static DirectoryInfo CreateCapture(Action<PerfCaptureDocument>? configure = null) => PerfCommandTests.CreateCachedAnalysis(
        [new("c1", "Frame", "frames", 7, null, null, "v1", "v2", 12, 32, 20, 20, "complete")],
        configure: capture =>
        {
            capture.Mode = PerfProfileModes.Elevated;
            capture.StartupCoverage = "recorded from launch (elevated session)";
            capture.Runtime = new("test", null, null, null);
            configure?.Invoke(capture);
        });

    public static string Record(string dropped = "0", string completeFrom = "null", string startQpc = "2") => $$"""
        { "Path": "session.sqlite", "Events": 900, "LauncherEvents": 0, "Session": { "ProcessId": {{Pid}}, "ProcessName": "App",
          "StoredEvents": 900, "StartQpc": {{startQpc}}, "QpcFrequency": 1000, "CompleteFromQpc": {{completeFrom}}, "CompleteFromSeq": null,
          "LostByEtw": 0, "DroppedByProfiler": {{dropped}}, "ProcessStartMilliseconds": -1, "LauncherProcessId": 11,
          "HardFaultsRecorded": true } }
        """;

    private const string Launch = """
        { "Origin": "ProcessCreated", "OriginLabel": null, "Notes": "None",
          "Milestones": [
            { "Label": "Process created", "Definition": { "BuiltIn": "ProcessCreated", "From": "App" }, "Milliseconds": 0, "SincePreviousMilliseconds": null, "Count": 1, "ThreadId": null },
            { "Label": "XAML init", "Definition": { "BuiltIn": null, "From": "App" }, "Milliseconds": 4, "SincePreviousMilliseconds": 4, "Count": 1, "ThreadId": 7 },
            { "Label": "First layout done", "Definition": { "BuiltIn": null, "From": "App" }, "Milliseconds": 1430.26, "SincePreviousMilliseconds": 1426.26, "Count": 1, "ThreadId": 7 } ],
          "NotReached": [ { "Label": "User click", "From": "Launcher" }, { "Label": "UI responsive", "From": "App" } ] }
        """;

    private const string Frames = """
        [ { "FrameId": 1, "ThreadId": 7, "FrameNumber": 1, "Drawn": true, "StartMilliseconds": 10, "EndMilliseconds": 30, "Events": 800, "Slow": true, "TickMilliseconds": 20 },
          { "FrameId": 2, "ThreadId": 7, "FrameNumber": 2, "Drawn": null, "StartMilliseconds": 33, "EndMilliseconds": 35, "Events": 100, "Slow": false, "TickMilliseconds": 2 } ]
        """;

    private const string Interesting = """
        [ { "Type": "CreateGraphicsDevice", "Name": "Create graphics device", "ThreadId": 8, "StartMilliseconds": 1, "StopMilliseconds": 3, "RegionId": null, "TickId": null, "DurationMilliseconds": 2 },
          { "Type": "Region", "Name": "Region of Interest", "ThreadId": 7, "StartMilliseconds": 5, "StopMilliseconds": 30, "Trigger": "WXM::InitializeForCurrentThread", "RegionId": 262, "TickId": 1, "DurationMilliseconds": 25 },
          { "Type": "Operation", "Name": "WXM::InitializeForCurrentThread", "ThreadId": 7, "StartMilliseconds": 5, "StopMilliseconds": 8, "RegionId": 262, "TickId": null, "DurationMilliseconds": 3 },
          { "Type": "Frame", "Name": "Frame", "ThreadId": 7, "FrameNumber": 1, "StartMilliseconds": 10, "StopMilliseconds": 30, "RegionId": 262, "TickId": 1, "DurationMilliseconds": 20 } ]
        """;

    private const string Attribution = """
        { "path": "session.sqlite", "scope": "Tick", "id": 1, "threadId": 7, "trigger": null, "startMilliseconds": 10, "endMilliseconds": 30, "elapsedMilliseconds": 20,
          "cpu": { "availability": "Unavailable", "note": "The trace has no CPU samples.", "samples": null, "onCpuMilliseconds": null, "notObservedRunningMilliseconds": null, "exclusive": [], "inclusive": [] },
          "phases": [
            { "provider": "Microsoft-Windows-XAML", "name": "RenderWalk", "kind": "Work", "occurrences": 1, "clipped": 0, "unpaired": 0, "inclusiveMilliseconds": 5, "exclusiveMilliseconds": 5 },
            { "provider": "Microsoft-Windows-XAML-Diagnostics", "name": "MeasureOverride", "kind": "Work", "occurrences": 314, "clipped": 0, "unpaired": 2, "inclusiveMilliseconds": 14, "exclusiveMilliseconds": 12 } ],
          "unphased": { "milliseconds": 3 }, "runtimeWaitMilliseconds": 0, "notes": [], "captureWarnings": [] }
        """;

    private const string Objects = """
        [ { "ObjectId": 17, "Kind": "Element", "Address": 2398779274240, "Type": "Microsoft.UI.Xaml.Controls.Button", "Name": "RunScroll", "Events": 9, "FirstMilliseconds": 12, "LastMilliseconds": 25 },
          { "ObjectId": 21, "Kind": "Element", "Address": 2398779274496, "Type": "Microsoft.UI.Xaml.Controls.ListView", "Name": "Quotes", "Events": 52, "FirstMilliseconds": 11, "LastMilliseconds": 29 },
          { "ObjectId": 30, "Kind": "Visual", "Address": 2398779274752, "Type": null, "Name": null, "Events": 1, "FirstMilliseconds": 11, "LastMilliseconds": 11 } ]
        """;

    private const string Timeline = """
        [ { "Object": { "ObjectId": 17, "Kind": "Element", "Address": 2398779274240, "Type": "Microsoft.UI.Xaml.Controls.Button", "Name": "RunScroll", "Events": 9, "FirstMilliseconds": 12, "LastMilliseconds": 25 },
            "Offset": 0, "Total": 9, "Events": [
            { "Event": { "RelativeMilliseconds": 12, "ThreadId": 7, "ProviderName": "Microsoft-Windows-XAML", "Provider": "Xaml", "Name": "FrameworkElement_ApplyTemplate",
                "Fields": [ { "Name": "ObjectPointer", "Value": 2398779274240 }, { "Name": "Name", "Value": "RunScroll" } ] }, "Fields": [ "ObjectPointer" ], "FrameNumber": 1 } ] } ]
        """;

    private const string Events = """
        { "Offset": 0, "Returned": 1, "Total": 800, "NextOffset": 1, "Events": [
            { "Event": { "RelativeMilliseconds": 12, "ThreadId": 7, "ProviderName": "Microsoft-Windows-XAML", "Provider": "Xaml", "Name": "ParseXaml/Start",
                "Fields": [ { "Name": "Id", "Value": 1 }, { "Name": "Id", "Value": 2 } ] }, "Bucket": "Xaml",
              "Objects": [ { "ObjectId": 21, "Field": "Id", "Type": "Microsoft.UI.Xaml.Controls.ListView", "Name": "Quotes" } ] } ] }
        """;

    private const string Summary = """
        { "ProcessId": 4242, "Events": 900, "LauncherEvents": 3, "Counts": [
            { "Provider": "XAML", "Name": "ParseXaml/Start", "Fields": "Id", "Launcher": false, "Count": 40 },
            { "Provider": "XAML-Diag", "Name": "PropertyChanged", "Fields": "", "Launcher": false, "Count": 700 },
            { "Provider": "ShellExecute", "Name": "Start", "Fields": null, "Launcher": true, "Count": 3 } ] }
        """;
}
