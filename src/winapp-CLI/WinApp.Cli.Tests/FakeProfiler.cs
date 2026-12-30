// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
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
        ["launch"] = _ => Json(Launch()),
        ["frames"] = _ => Json(Frames),
        ["interesting"] = _ => Json(Interesting),
        ["attribution"] = _ => Json(Attribution(NoCpu)),
        ["cpu"] = _ => Json(Cpu("", samples: 0)),
        ["dlls"] = _ => Json("""{ "Recorded": false, "Note": "The trace has no image events.", "Total": 0, "Dlls": [] }"""),
        ["symbolize"] = _ => Json(Symbolize(failed: 0)),
        ["latency"] = _ => new(3, "", ""),
        ["objects"] = _ => Json(Objects),
        ["timeline"] = _ => Json(Timeline),
        ["events"] = _ => Json(Events),
        ["summary"] = _ => Json(Summary),
        ["composition"] = _ => Json("""{ "Total": 0, "Rows": [] }"""),
        ["gpu"] = _ => Json("""{ "Total": 0, "Rows": [] }"""),
        ["animations"] = _ => Json("""{ "Storyboards": 0, "DestroyedWhileActive": 0, "Active": [] }"""),
        ["snapshot list"] = FakeSnapshots.List,
        ["snapshot tree"] = args => Json(FakeSnapshots.Tree(Option(args, "--tree")!)),
        ["snapshot resources"] = _ => Json(FakeSnapshots.NoCounts),
    };

    /// <summary>Stands in for <c>snapshot capture</c>, which prints a line for each finished file while it works.</summary>
    public Func<string[], Action<string>, CancellationToken, Task<ProcessRunResult>>? Capture { get; set; }

    public IEnumerable<string> Commands => Runs.Select(run => run[0]);

    /// <summary>
    /// Makes the recording one with CPU samples, of a C# app that spends most of a frame in the C function <c>sin</c>.
    /// </summary>
    public void AddCpuSamples()
    {
        Answers["attribution"] = _ => Json(Attribution(FrameCpu));
        Answers["cpu"] = arguments => Json(Cpu(arguments.Contains("--functions") ? $", \"Functions\": {Functions}"
            : arguments.Contains("--tree") ? $", \"Tree\": {Tree}"
            : arguments.Contains("--function") ? $", \"Function\": {Callers}"
            : ""));
        Answers["dlls"] = _ => Json(Dlls);
    }

    /// <summary>Makes the recording one with thread waits too. The UI thread waited for 12 of the 20 ms of frame 1.</summary>
    public void AddWaits()
    {
        AddCpuSamples();
        Answers["attribution"] = _ => Json(Attribution(FrameCpu, """{ "availability": "Available", "note": null }"""));
        Answers["latency"] = _ => Json(Latency);
    }

    /// <summary>Makes the recording one of an app whose WinUI reports composition objects, textures, and storyboards.</summary>
    public void AddGraphics()
    {
        Answers["summary"] = _ => Json(Summary.Replace("\"Provider\": \"XAML-Diag\"", "\"Provider\": \"XAML-Prof\"", StringComparison.Ordinal));
        Answers["composition"] = arguments => Json(Option(arguments, "--view") == "winui" ? WinUIObjects : NativeObjects);
        Answers["gpu"] = arguments => Json(Option(arguments, "--view") switch
        {
            "TextureElements" => Textures,
            "ElementSurfaces" => Surfaces,
            _ => TextureUses,
        });
        Answers["animations"] = arguments => Option(arguments, "--storyboard") switch
        {
            null => Json($$"""{ "EndMs": 5030, "Storyboards": 3, "DestroyedWhileActive": 1, "Active": [ {{Pulse}} ] }"""),
            "10" => Json(PulseHistory),
            var id => new(3, "", $"Could not query 'session.sqlite': No bookkeeping record names storyboard {id}."),
        };
    }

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
        if (arguments is ["snapshot", "capture", ..])
        {
            return Capture!(arguments, onOutputLine!, cancellationToken);
        }
        var command = arguments[0] is "snapshot" or "private-runtime" ? $"{arguments[0]} {arguments[1]}" : arguments[0];
        return Task.FromResult(Answers[command](arguments));
    }

    public static string? Option(string[] arguments, string name) =>
        Array.IndexOf(arguments, name) is >= 0 and var index ? arguments[index + 1] : null;

    /// <summary>Makes a folder that looks like a profiler build.</summary>
    /// <param name="full">With the parts that connect to an app.</param>
    public static string Install(DirectoryInfo parent, string name = "profiler-build", bool full = false)
    {
        var folder = parent.CreateSubdirectory(name).FullName;
        if (full)
        {
            File.WriteAllText(Path.Join(Directory.CreateDirectory(Path.Join(folder, "ConnectionPayloads")).FullName, "manifest.json"), "{}");
        }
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

    /// <param name="layoutMs">When the app reached "First layout done".</param>
    public static string Launch(double layoutMs = 1430.26) => string.Create(CultureInfo.InvariantCulture, $$"""
        { "Origin": "ProcessCreated", "OriginLabel": null, "Notes": "None",
          "Milestones": [
            { "Label": "Process created", "Definition": { "BuiltIn": "ProcessCreated", "From": "App" }, "Milliseconds": 0, "SincePreviousMilliseconds": null, "Count": 1, "ThreadId": null },
            { "Label": "XAML init", "Definition": { "BuiltIn": null, "From": "App" }, "Milliseconds": 4, "SincePreviousMilliseconds": 4, "Count": 1, "ThreadId": 7 },
            { "Label": "First layout done", "Definition": { "BuiltIn": null, "From": "App" }, "Milliseconds": {{layoutMs}}, "SincePreviousMilliseconds": {{layoutMs - 4}}, "Count": 1, "ThreadId": 7 } ],
          "NotReached": [ { "Label": "User click", "From": "Launcher" }, { "Label": "UI responsive", "From": "App" } ] }
        """);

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

    public const string NoCpu = """
        { "availability": "Unavailable", "note": "The session has no CPU samples.", "samples": null, "onCpuMilliseconds": null, "notObservedRunningMilliseconds": null, "exclusive": [], "inclusive": [] }
        """;

    /// <summary>What the profiler says when it has CPU samples, but none of this time.</summary>
    public const string IdleCpu = """
        { "availability": "Available", "note": null, "sampleIntervalMilliseconds": 1, "samples": 0, "onCpuMilliseconds": 0, "notObservedRunningMilliseconds": 20, "exclusive": [], "inclusive": [] }
        """;

    private const string FrameCpu = """
        { "availability": "Available", "note": "Function times come from samples.", "sampleIntervalMilliseconds": 1, "samples": 18, "onCpuMilliseconds": 18, "notObservedRunningMilliseconds": 2,
          "exclusive": [
            { "module": "ucrtbase.dll", "frame": "ucrtbase.dll!sin", "samples": 12, "ms": 12 },
            { "module": "App.dll", "frame": "App.dll!App.Chart.MeasureOverride", "samples": 3, "ms": 3 },
            { "module": "?", "frame": null, "samples": 2, "ms": 2 },
            { "module": "DWrite.dll", "frame": null, "samples": 1, "ms": 1 } ],
          "inclusive": [
            { "module": "App.dll", "frame": "App.dll!App.Program.Main", "samples": 18, "ms": 18, "enclosing": true },
            { "module": "App.exe", "frame": "App.exe!wmain", "samples": 18, "ms": 18, "enclosing": false },
            { "module": "Microsoft.UI.Xaml.dll", "frame": "Microsoft.UI.Xaml.dll!CUIElement::Measure", "samples": 17, "ms": 17, "enclosing": false },
            { "module": "App.dll", "frame": "App.dll!App.Chart.MeasureOverride", "samples": 15, "ms": 15, "enclosing": false },
            { "module": "App.dll", "frame": "App.dll!App.App_XamlTypeInfo.XamlTypeInfoProvider.GetXamlTypeByName", "samples": 2, "ms": 2, "enclosing": false },
            { "module": "App.Data.dll", "frame": "App.Data.dll!App.Data.Prices.Load", "samples": 1, "ms": 1, "enclosing": false } ] }
        """;

    public static string Cpu(string more, int samples = 40, string executable = @"C:\\app\\App.exe") => $$"""
        { "Sampling": { "IntervalMs": 1, "Samples": {{samples}}, "Dropped": 0, "SymbolizedUtc": null, "Note": null }, "Samples": {{samples}},
          "Threads": [ { "ThreadId": 7, "Samples": 30, "Ms": 30, "UiThread": true }, { "ThreadId": 8, "Samples": 10, "Ms": 10, "UiThread": false } ],
          "Exclusive": [], "Inclusive": [],
          "Modules": [ { "Name": "ntoskrnl.exe", "FilePath": "C:\\Windows\\System32\\ntoskrnl.exe" }, { "Name": "App.exe", "FilePath": "{{executable}}" },
            { "Name": "App.dll", "FilePath": null } ]{{more}} }
        """;

    private const string Functions = """
        { "Sort": "self", "Offset": 0, "Returned": 4, "Total": 9, "NextOffset": 4, "Rows": [
            { "Module": "ucrtbase.dll", "Frame": "sin", "Named": true, "SelfSamples": 20, "SelfMs": 20, "InclusiveSamples": 22, "InclusiveMs": 22 },
            { "Module": "App.dll", "Frame": "App.Chart.MeasureOverride", "Named": true, "SelfSamples": 8, "SelfMs": 8, "InclusiveSamples": 30, "InclusiveMs": 30 },
            { "Module": "?", "Frame": null, "Named": false, "SelfSamples": 6, "SelfMs": 6, "InclusiveSamples": 6, "InclusiveMs": 6 },
            { "Module": "DWrite.dll", "Frame": null, "Named": false, "SelfSamples": 4, "SelfMs": 4, "InclusiveSamples": 5, "InclusiveMs": 5 } ] }
        """;

    private const string Tree = """
        [ { "Module": "App.exe", "Frame": "wmain", "Samples": 40, "Ms": 40, "SelfSamples": 0, "SelfMs": 0, "Truncated": false, "Children": [
            { "Module": "App.dll", "Frame": "App.Program.Main", "Samples": 40, "Ms": 40, "SelfSamples": 0, "SelfMs": 0, "Truncated": true, "Children": [
              { "Module": "Microsoft.UI.Xaml.dll", "Frame": "CUIElement::Measure", "Samples": 30, "Ms": 30, "SelfSamples": 0, "SelfMs": 0, "Truncated": false, "Children": [
                { "Module": "App.dll", "Frame": "App.Chart.MeasureOverride", "Samples": 30, "Ms": 30, "SelfSamples": 8, "SelfMs": 8, "Truncated": true, "Children": [
                  { "Module": "App.dll", "Frame": "App.Chart.Points", "Samples": 22, "Ms": 22, "SelfSamples": 0, "SelfMs": 0, "Truncated": false, "Children": [
                    { "Module": "ucrtbase.dll", "Frame": "sin", "Samples": 22, "Ms": 22, "SelfSamples": 20, "SelfMs": 20, "Truncated": true, "Children": [] } ] } ] } ] },
              { "Module": "DWrite.dll", "Frame": null, "Samples": 5, "Ms": 5, "SelfSamples": 4, "SelfMs": 4, "Truncated": false, "Children": [] } ] } ] } ]
        """;

    private const string Callers = """
        { "Text": "sin", "Matches": [ { "Module": "ucrtbase.dll", "Frame": "sin", "SelfSamples": 20, "SelfMs": 20, "InclusiveSamples": 22, "InclusiveMs": 22 } ],
          "Selected": { "Module": "ucrtbase.dll", "Frame": "sin", "SelfSamples": 20, "SelfMs": 20, "InclusiveSamples": 22, "InclusiveMs": 22 },
          "Callers": [ { "Module": "App.dll", "Frame": "App.Chart.Points", "Samples": 22, "Ms": 22, "SelfSamples": 0, "SelfMs": 0, "Truncated": true, "Children": [] } ],
          "Callees": [ { "Module": "ucrtbase.dll", "Frame": "__remainder", "Samples": 2, "Ms": 2, "SelfSamples": 2, "SelfMs": 2, "Truncated": false, "Children": [] } ] }
        """;

    private const string Dlls = """
        { "Recorded": true, "HardFaultsRecorded": true, "Note": null, "Offset": 0, "Returned": 2, "Total": 3, "NextOffset": 2, "Dlls": [
            { "Path": "C:\\Windows\\System32\\ntdll.dll", "LoadMilliseconds": 1.5, "HardFaults": 3 },
            { "Path": "C:\\app\\App.dll", "LoadMilliseconds": 4, "HardFaults": null } ] }
        """;

    public static string Symbolize(int failed) =>
        $$"""{ "SymbolPath": "", "Modules": 3, "Resolved": 1, "NotFound": 2, "Failed": {{failed}}, "Named": 10, "Addresses": 12 }""";

    /// <summary>The thread waited in <c>App.Chart.Load</c> twice, then slept, opened a file, and changed a window.</summary>
    private const string Latency = """
        { "ProcessId": 4242, "CpuPrecise": { "Availability": "Available", "Note": null, "RunningMilliseconds": 7, "ReadyMilliseconds": 1,
            "WaitingMilliseconds": 12, "UnknownMilliseconds": 0, "Segments": [
              { "State": "Running", "StartMilliseconds": 0, "DurationMilliseconds": 1, "WaitReason": null, "ReadyingProcessId": null, "ReadyingThreadId": null,
                "SwitchInStack": [], "ReadyingStack": [] },
              { "State": "Waiting", "StartMilliseconds": 1, "DurationMilliseconds": 2, "WaitReason": "UserRequest", "ReadyingProcessId": 4242, "ReadyingThreadId": 8,
                "ReadyingProcessName": "App.exe", "ReadyingByInterrupt": false,
                "SwitchInStack": [ "ntoskrnl.exe!KeWaitForSingleObject", "ntdll.dll!NtWaitForSingleObject", "App.dll!App.Chart.Load" ], "ReadyingStack": [] },
              { "State": "Waiting", "StartMilliseconds": 4, "DurationMilliseconds": 5, "WaitReason": "UserRequest", "ReadyingProcessId": 4242, "ReadyingThreadId": 9,
                "ReadyingProcessName": "App.exe", "ReadyingByInterrupt": false,
                "SwitchInStack": [ "ntoskrnl.exe!KeWaitForSingleObject", "ntoskrnl.exe!0x00000000006CD625", "ntdll.dll!NtWaitForSingleObject", "coreclr.dll!0x0000000000060353",
                  "coreclr.dll!0x000000000005E1C3", "System.Private.CoreLib.dll!System.Threading.WaitHandle.WaitOne", "App.dll!App.Chart.Load",
                  "App.dll!App.MainPage.OnNavigatedTo", "Microsoft.UI.Xaml.dll!0x00000000000DDE25", "App.dll!App.Program.Main" ],
                "ReadyingStack": [ "ntoskrnl.exe!KeSetEvent", "ntdll.dll!NtSetEvent", "System.Private.CoreLib.dll!System.Threading.EventWaitHandle.Set", "App.dll!App.Prices.Refresh" ] },
              { "State": "Waiting", "StartMilliseconds": 10, "DurationMilliseconds": 3, "WaitReason": "DelayExecution", "ReadyingProcessId": 0, "ReadyingThreadId": 0,
                "SwitchInStack": [ "ntoskrnl.exe!KeDelayExecutionThread", "App.dll!App.Retry.Wait" ], "ReadyingStack": [] },
              { "State": "Waiting", "StartMilliseconds": 14, "DurationMilliseconds": 1.6, "WaitReason": "Executive", "ReadyingProcessId": 900, "ReadyingThreadId": 1000,
                "ReadyingProcessName": "MsMpEng.exe", "ReadyingByInterrupt": false,
                "SwitchInStack": [ "WdFilter.sys!0x0000000000001000", "ntdll.dll!NtCreateFile", "Microsoft.UI.Xaml.dll!0x00000000000DDE25", "App.dll!App.Program.Main" ],
                "ReadyingStack": [ "MpSvc.dll!0x0000000000001000" ] },
              { "State": "Waiting", "StartMilliseconds": 17, "DurationMilliseconds": 0.4, "WaitReason": "WrResource", "ReadyingProcessId": 700, "ReadyingThreadId": 710,
                "ReadyingProcessName": "dwm.exe", "ReadyingByInterrupt": false,
                "SwitchInStack": [ "ntoskrnl.exe!ExAcquireResourceExclusiveLite", "win32kbase.sys!EnterCrit", "win32u.dll!NtUserSetWindowPos", "Microsoft.UI.Input.dll!0x0000000000001000" ],
                "ReadyingStack": [] } ] },
          "CriticalPath": { "Availability": "Unavailable", "Note": "Critical Path Analysis requires the internal CPA module.", "Nodes": [] } }
        """;

    public static string Attribution(string cpu, string scheduling = "null") => $$"""
        { "path": "session.sqlite", "scope": "Tick", "id": 1, "threadId": 7, "trigger": null, "startMilliseconds": 10, "endMilliseconds": 30, "elapsedMilliseconds": 20,
          "cpu": {{cpu}}, "scheduling": {{scheduling}},
          "phases": [
            { "provider": "Microsoft-Windows-XAML", "name": "RenderWalk", "kind": "Work", "occurrences": 1, "clipped": 0, "unpaired": 0, "inclusiveMilliseconds": 5, "exclusiveMilliseconds": 5,
              "scheduling": { "waitingMilliseconds": 0 } },
            { "provider": "Microsoft-Windows-XAML-Diagnostics", "name": "MeasureOverride", "kind": "Work", "occurrences": 314, "clipped": 0, "unpaired": 2, "inclusiveMilliseconds": 14, "exclusiveMilliseconds": 12,
              "scheduling": { "waitingMilliseconds": 10.6 } } ],
          "unphased": { "milliseconds": 3, "scheduling": { "waitingMilliseconds": 1.4 } }, "runtimeWaitMilliseconds": 0, "notes": [], "captureWarnings": [] }
        """;

    /// <param name="measureMs">How long MeasureOverride took. The whole frame takes 8 ms more.</param>
    public static string Attribution(double measureMs = 12) => string.Create(CultureInfo.InvariantCulture, $$"""
        { "path": "session.sqlite", "scope": "Tick", "id": 1, "threadId": 7, "trigger": null, "startMilliseconds": 10, "endMilliseconds": {{measureMs + 18}}, "elapsedMilliseconds": {{measureMs + 8}},
          "cpu": { "availability": "Unavailable", "note": "The trace has no CPU samples.", "samples": null, "onCpuMilliseconds": null, "notObservedRunningMilliseconds": null, "exclusive": [], "inclusive": [] },
          "phases": [
            { "provider": "Microsoft-Windows-XAML", "name": "RenderWalk", "kind": "Work", "occurrences": 1, "clipped": 0, "unpaired": 0, "inclusiveMilliseconds": 5, "exclusiveMilliseconds": 5 },
            { "provider": "Microsoft-Windows-XAML-Diagnostics", "name": "MeasureOverride", "kind": "Work", "occurrences": 314, "clipped": 0, "unpaired": 2, "inclusiveMilliseconds": {{measureMs + 2}}, "exclusiveMilliseconds": {{measureMs}} } ],
          "unphased": { "milliseconds": 3 }, "runtimeWaitMilliseconds": 0, "notes": [], "captureWarnings": [] }
        """);

    /// <summary>What <c>compare-runs</c> says about the frames or regions of each side: how many there are, and how long they took.</summary>
    public static string CompareRuns((int Count, double Min, double Median, double P95, double Max) before,
        (int Count, double Min, double Median, double P95, double Max) after)
    {
        return $$"""{ "scope": "Tick", "warnings": [], "before": {{Side(before)}}, "after": {{Side(after)}} }""";

        static string Side((int Count, double Min, double Median, double P95, double Max) ms) => string.Create(CultureInfo.InvariantCulture, $$"""
            { "elapsedRunMedians": { "count": {{ms.Count}}, "minimum": {{ms.Min}}, "median": {{ms.Median}}, "p95": {{ms.P95}}, "maximum": {{ms.Max}} },
              "eventCountRunMedians": { "count": {{ms.Count}}, "minimum": 800, "median": 800, "p95": 800, "maximum": 800 } }
            """);
    }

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

    private const string WinUIObjects = """
        { "View": "winui", "Offset": 0, "Returned": 8, "Total": 8, "NextOffset": null, "Rows": [
            { "ThreadId": 7, "ResourceName": "Composition.ContainerVisual", "WinUIMilliseconds": 10.5, "NativeResourceId": 34, "ResourceType": 180, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.ContainerVisual", "WinUIMilliseconds": 11, "NativeResourceId": 35, "ResourceType": 180, "ReleaseMilliseconds": 28 },
            { "ThreadId": 7, "ResourceName": "Composition.SpriteVisual", "WinUIMilliseconds": 12, "NativeResourceId": 36, "ResourceType": 164, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.InsetClip", "WinUIMilliseconds": 13, "NativeResourceId": 37, "ResourceType": 73, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.ColorBrush", "WinUIMilliseconds": 14, "NativeResourceId": 38, "ResourceType": 73, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.Surface", "WinUIMilliseconds": 15, "NativeResourceId": null, "ResourceType": null, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.Surface", "WinUIMilliseconds": 16, "NativeResourceId": null, "ResourceType": null, "ReleaseMilliseconds": null },
            { "ThreadId": 7, "ResourceName": "Composition.Surface", "WinUIMilliseconds": 17, "NativeResourceId": null, "ResourceType": null, "ReleaseMilliseconds": null } ] }
        """;

    /// <summary>The app created the last object before the recording began.</summary>
    private const string NativeObjects = """
        { "View": "native", "Offset": 0, "Returned": 6, "Total": 6, "NextOffset": null, "Rows": [
            { "NativeResourceId": 34, "ResourceType": 180, "CreationMilliseconds": 10.4, "ReleaseMilliseconds": null },
            { "NativeResourceId": 35, "ResourceType": 180, "CreationMilliseconds": 10.9, "ReleaseMilliseconds": 28 },
            { "NativeResourceId": 36, "ResourceType": 164, "CreationMilliseconds": 11.9, "ReleaseMilliseconds": null },
            { "NativeResourceId": 37, "ResourceType": 73, "CreationMilliseconds": 12.9, "ReleaseMilliseconds": null },
            { "NativeResourceId": 38, "ResourceType": 73, "CreationMilliseconds": 13.9, "ReleaseMilliseconds": null },
            { "NativeResourceId": 39, "ResourceType": null, "CreationMilliseconds": null, "ReleaseMilliseconds": 29 } ] }
        """;

    private const string Textures = """
        { "View": "TextureElements", "Offset": 0, "Returned": 3, "Total": 3, "NextOffset": null, "Rows": [
            { "TextureHandle": "0x000001a609cdaaa0", "TextureGraphicsObjectId": null, "Width": 64, "Height": 64, "Format": 65, "ElementCount": 1, "SurfaceCount": 1,
              "FirstObservationMs": 12, "LastObservationMs": 12, "AllocationBytes": null, "Elements": [
                { "ElementId": "0x000001a608856fff", "ElementType": null, "ElementName": null, "ElementObjectId": null, "Bindings": 1 } ] },
            { "TextureHandle": "0x000001a609cdbbb0", "TextureGraphicsObjectId": 121, "Width": 704, "Height": 704, "Format": 65, "ElementCount": 1, "SurfaceCount": 40,
              "FirstObservationMs": 11, "LastObservationMs": 29, "AllocationBytes": 495616, "Elements": [
                { "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button", "ElementName": "RunScroll", "ElementObjectId": 17, "Bindings": 40 } ] },
            { "TextureHandle": "0x000001a609cdcee0", "TextureGraphicsObjectId": 374, "Width": 1024, "Height": 1024, "Format": 87, "ElementCount": 12, "SurfaceCount": 3,
              "FirstObservationMs": 20, "LastObservationMs": 20.1, "AllocationBytes": 4194304, "Elements": [
                { "ElementId": "0x0000022e8262f500", "ElementType": "Microsoft.UI.Xaml.Controls.Image", "ElementName": "Thumbnail", "ElementObjectId": 56, "Bindings": 1 },
                { "ElementId": "0x0000022e8262f600", "ElementType": "Microsoft.UI.Xaml.Controls.Image", "ElementName": "Image", "ElementObjectId": 60, "Bindings": 5 },
                { "ElementId": "0x0000022e8262f700", "ElementType": "Microsoft.UI.Xaml.Controls.Image", "ElementName": "Thumbnail", "ElementObjectId": 58, "Bindings": 1 },
                { "ElementId": "0x0000022e8262f800", "ElementType": "Microsoft.UI.Xaml.Controls.Image", "ElementName": "Thumbnail", "ElementObjectId": 64, "Bindings": 1 } ] } ] }
        """;

    private const string Surfaces = """
        { "View": "ElementSurfaces", "Offset": 0, "Returned": 4, "Total": 4, "NextOffset": null, "Rows": [
            { "StartMs": 10, "EndMs": 20, "EndReason": "SurfaceChanged", "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button",
              "ElementName": "RunScroll", "Role": "Mask", "SurfaceId": "0x000001a6085eaeb0", "SurfaceWidth": 77, "SurfaceHeight": 13, "SurfaceFormat": 65 },
            { "StartMs": 11, "EndMs": null, "EndReason": null, "ElementObjectId": 21, "ElementId": "0x0000022e8262f500", "ElementType": "Microsoft.UI.Xaml.Controls.ListView",
              "ElementName": "Quotes", "Role": "Brush", "SurfaceId": "0x000001a6085eaec0", "SurfaceWidth": 1600, "SurfaceHeight": 400, "SurfaceFormat": 87 },
            { "StartMs": 20, "EndMs": 30, "EndReason": "SurfaceChanged", "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button",
              "ElementName": "RunScroll", "Role": "Mask", "SurfaceId": "0x000001a6085eaed0", "SurfaceWidth": 80, "SurfaceHeight": 13, "SurfaceFormat": 65 },
            { "StartMs": 30, "EndMs": null, "EndReason": null, "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button",
              "ElementName": "RunScroll", "Role": "Mask", "SurfaceId": "0x000001a6085eaee0", "SurfaceWidth": 82, "SurfaceHeight": 13, "SurfaceFormat": 65 } ] }
        """;

    /// <summary>Two uses. The first surface was drawn twice while the element had it, which gives two rows.</summary>
    private const string TextureUses = """
        { "View": "ElementTextures", "Offset": 0, "Returned": 3, "Total": 3, "NextOffset": null, "Rows": [
            { "BindingSeq": 501, "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button", "ElementName": "RunScroll", "Role": "Mask",
              "SurfaceId": "0x000001a6085eaeb0", "BindingStartMs": 10, "BindingEndMs": 20, "BindingEndReason": "ElementUnlinked", "TextureHandle": "0x000001a609cdbbb0",
              "TextureGraphicsObjectId": 121, "Width": 704, "Height": 704, "Format": 65, "AllocationBytes": 495616 },
            { "BindingSeq": 501, "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button", "ElementName": "RunScroll", "Role": "Mask",
              "SurfaceId": "0x000001a6085eaeb0", "BindingStartMs": 10, "BindingEndMs": 20, "BindingEndReason": "ElementUnlinked", "TextureHandle": "0x000001a609cdbbb0",
              "TextureGraphicsObjectId": 121, "Width": 704, "Height": 704, "Format": 65, "AllocationBytes": 495616 },
            { "BindingSeq": 502, "ElementObjectId": 17, "ElementId": "0x0000022e8262f400", "ElementType": "Microsoft.UI.Xaml.Controls.Button", "ElementName": "RunScroll", "Role": "Mask",
              "SurfaceId": "0x000001a6085eaed0", "BindingStartMs": 20, "BindingEndMs": null, "BindingEndReason": null, "TextureHandle": "0x000001a609cdaaa0",
              "TextureGraphicsObjectId": null, "Width": 64, "Height": 64, "Format": 65, "AllocationBytes": null } ] }
        """;

    private const string Pulse = """
        { "StoryboardId": 10, "Name": "LoadingPulse", "Run": 1, "State": "Active", "HasIndependentAnimation": true, "ChildCount": 2,
          "ActiveSinceMs": 30, "ActiveForMs": 5000, "LastObservedMs": 1030, "Unconfirmed": true }
        """;

    /// <summary>WinUI wrote each record in both of its events, and an animation of an earlier run is still known.</summary>
    private const string PulseHistory = $$"""
        { "Storyboard": {{Pulse}}, "Timelines": [
            { "TimelineId": 11, "ParentTimelineId": 10, "RootTimelineId": 10, "Name": null, "TargetName": "LoadingDot", "PropertyPath": "Opacity", "AnimationKind": "Timeline", "InCurrentRun": true },
            { "TimelineId": 12, "ParentTimelineId": 10, "RootTimelineId": 10, "Name": "Grow", "TargetName": null, "PropertyPath": "Width", "AnimationKind": "Timeline", "InCurrentRun": true },
            { "TimelineId": 9, "ParentTimelineId": 10, "RootTimelineId": 10, "Name": "Old", "TargetName": null, "PropertyPath": null, "AnimationKind": "Timeline", "InCurrentRun": false } ],
          "Records": [
            { "Milliseconds": 29, "Source": "AnimationActivity", "TimelineId": 10, "Operation": "Begin", "State": null, "Name": "LoadingPulse" },
            { "Milliseconds": 29, "Source": "StoryboardActivity", "TimelineId": 10, "Operation": "Begin", "State": "NotStarted", "Name": "LoadingPulse" },
            { "Milliseconds": 30, "Source": "AnimationActivity", "TimelineId": 10, "Operation": "ObservedActive", "State": null, "Name": "LoadingPulse" },
            { "Milliseconds": 30, "Source": "StoryboardActivity", "TimelineId": 10, "Operation": "Observed", "State": "Active", "Name": "LoadingPulse" } ] }
        """;
}
