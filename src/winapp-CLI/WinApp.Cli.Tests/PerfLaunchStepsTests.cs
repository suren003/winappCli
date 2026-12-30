// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Tests;

[TestClass]
public sealed class PerfLaunchStepsTests
{
    [TestMethod]
    public void DefaultFileListsItsSourcesAndWhoseEventsTheyRecord()
    {
        (string, string, string, PerfProviderScope)[] expected =
        [
            ("Win32kTraceLogging", "487d6e37-1b9d-46d3-a8fd-54ce8bdf8a53", "400000000000", PerfProviderScope.AllProcesses),
            ("Microsoft.Windows.AppLifeCycle", "ef00584a-2655-462c-bc24-e7de630e7fbf", "ffffffffffffffff", PerfProviderScope.App),
            ("Microsoft.Windows.AppLifeCycle.UI", "ee97cdc4-b095-5c70-6e37-a541eb74c2b5", "ffffffffffffffff", PerfProviderScope.Launcher),
            ("Microsoft.Windows.ApplicationModel.DesktopAppx", "5526aed1-f6e5-5896-cbf0-27d9f59b6be7", "ffffffffffffffff", PerfProviderScope.Launcher),
            ("Microsoft.Windows.ShellExecute", "382b5e24-181e-417f-a8d6-2155f749e724", "ffffffffffffffff", PerfProviderScope.Launcher),
        ];

        var sources = PerfLaunchSteps.Parse(PerfLaunchSteps.DefaultText, PerfLaunchSteps.FileName);

        Assert.AreSequenceEqual(expected.OrderBy(source => source.Item1, StringComparer.Ordinal),
            sources.Select(source => (source.Name, source.Id.ToString(), source.Keywords, source.Scope))
                .OrderBy(source => source.Name, StringComparer.Ordinal));
        Assert.IsTrue(sources.All(source => source is { Optional: true, EventIds: null, Level: 5 }));
    }

    [TestMethod]
    [DataRow("Microsoft.Windows.AppLifeCycle.UI", "ee97cdc4-b095-5c70-6e37-a541eb74c2b5")]
    [DataRow("Microsoft.Windows.ApplicationModel.DesktopAppx", "5526aed1-f6e5-5896-cbf0-27d9f59b6be7")]
    public void SourceWithoutGuidGetsTheIdOfItsName(string name, string id)
    {
        var source = PerfLaunchSteps.Parse(File([$$"""{ "name": "{{name}}" }"""]), "steps.json").Single();
        Assert.AreEqual(Guid.Parse(id), source.Id);
        Assert.AreEqual((byte)5, source.Level);
        Assert.AreEqual("ffffffffffffffff", source.Keywords);
    }

    [TestMethod]
    [DataRow("\"0x400000000000\"", "400000000000")]
    [DataRow("\"255\"", "ff")]
    [DataRow("255", "ff")]
    public void CommentsTrailingCommasAndEveryKeywordFormAreAccepted(string keywords, string expected)
    {
        var source = PerfLaunchSteps.Parse("// My app\n" + File(
            [$$"""{ "name": "My.App", "level": 4, "keywords": {{keywords}}, }, /* the last one */"""]), "steps.json").Single();
        Assert.AreEqual("My.App", source.Name);
        Assert.AreEqual((byte)4, source.Level);
        Assert.AreEqual(expected, source.Keywords);
    }

    [TestMethod]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "Ready", "from": "launcher" }""", "Launcher")]
    [DataRow("""{ "provider": "my.app", "event": "Ready", "labelFrom": "Page" }""", "App")]
    [DataRow("""{ "provider": "My.App", "event": "Start", "label": "Start", "from": "launcher" }, { "provider": "My.App", "event": "Ready", "label": "Ready", "from": "app", "repeats": true, "where": { "Page": "Home", "Count": 2 } }""", "AllProcesses")]
    [DataRow("""{ "provider": "Microsoft-Windows-XAML", "event": "Frame", "label": "Frame" }""", "App")]
    public void SourceRecordsTheProcessesItsStepsAskFor(string steps, string scope)
    {
        var source = PerfLaunchSteps.Parse(File(["""{ "name": "My.App" }"""], steps), "steps.json").Single();
        Assert.AreEqual(Enum.Parse<PerfProviderScope>(scope), source.Scope);
    }

    [TestMethod]
    [DataRow("", 1, "not valid JSON")]
    [DataRow("[]", 1, "must be a JSON object")]
    [DataRow("{ \"version\": 1,\n  \"milestones\": [ { \"builtin\": \"ProcessCreated\" ] }", 2, "not valid JSON")]
    [DataRow("{ \"version\": 1, \"milestones\": [] }\n{ }", 2, "not valid JSON")]
    [DataRow("{\n  \"version\": 2, \"milestones\": [] }", 2, "\"version\" must be 1")]
    [DataRow("{ \"milestones\": [] }", 1, "needs \"version\": 1")]
    [DataRow("{ \"version\": 1 }", 1, "needs \"milestones\"")]
    [DataRow("{ \"version\": 1, \"milestones\": [],\n  \"Providers\": [] }", 2, "unknown property \"Providers\"; expected \"version\", \"providers\", \"milestones\"")]
    [DataRow("{ \"version\": 1,\n  \"milestones\": {} }", 2, "\"milestones\" must be an array")]
    [DataRow("{ \"version\": 1, \"milestones\": [\n  1 ] }", 2, "milestone 1 must be an object")]
    public void InvalidFileIsNamedWithLineAndProblem(string text, int line, string problem) => AssertError(text, line, problem);

    [TestMethod]
    [DataRow("""{ "guid": "382b5e24-181e-417f-a8d6-2155f749e724" }""", "provider 2 needs a \"name\"")]
    [DataRow("""{ "name": "" }""", "\"name\" of provider 2 must be a string that is not empty")]
    [DataRow("""{ "name": "My.App", "id": "1" }""", "provider 2 has the unknown property \"id\"")]
    [DataRow("""{ "name": "My.App", "guid": "1" }""", "\"guid\" of provider 2 is not a GUID: 1")]
    [DataRow("""{ "name": "My.App", "level": 0 }""", "\"level\" of provider 2 must be a number from 1")]
    [DataRow("""{ "name": "My.App", "keywords": "all" }""", "\"keywords\" of provider 2 must be a number")]
    [DataRow("""{ "name": "microsoft-windows-xaml" }""", "microsoft-windows-xaml is always recorded")]
    [DataRow("""{ "name": "My.App", "guid": "531A35AB-63CE-4BCF-AA98-F88C7A89E455" }""", "My.App is always recorded")]
    [DataRow("""{ "name": "FIRST" }""", "FIRST is listed twice")]
    [DataRow("""{ "name": "My.App", "guid": "11111111-1111-1111-1111-111111111111" }""", "My.App has the same GUID as First")]
    public void InvalidSourceIsNamedWithLineAndProblem(string source, string problem) => AssertError(
        File(["""{ "name": "First", "guid": "11111111-1111-1111-1111-111111111111" }""", source]), 4, problem);

    [TestMethod]
    [DataRow("""{ "provider": "My.App", "event": "Ready" }""", "needs either \"label\" or \"labelFrom\"")]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "a", "labelFrom": "b" }""", "needs either \"label\" or \"labelFrom\"")]
    [DataRow("""{ "provider": "My.App", "label": "Ready" }""", "needs \"provider\" and \"event\", or \"builtin\"")]
    [DataRow("""{ "provider": "Other", "event": "Ready", "label": "Ready" }""", "uses Other, which is not in \"providers\"")]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "Ready", "from": "shell" }""", "\"from\" of milestone 1 must be app or launcher")]
    [DataRow("""{ "provider": "Microsoft.UI.Xaml", "event": "Ready", "label": "Ready", "from": "launcher" }""", "is only recorded for the app")]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "Ready", "from": "launcher", "repeats": true }""", "can't have \"repeats\"")]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "Ready", "repeats": 1 }""", "\"repeats\" of milestone 1 must be true or false")]
    [DataRow("""{ "provider": "My.App", "event": "Ready", "label": "Ready", "where": { "Page": null } }""", "the value of \"Page\" in \"where\" of milestone 1")]
    [DataRow("""{ "builtin": "WindowShown" }""", "must be ProcessCreated or FirstFrameDrawn")]
    [DataRow("""{ "builtin": "ProcessCreated", "event": "Ready" }""", "is a built-in step and can't have \"event\"")]
    public void InvalidStepIsNamedWithLineAndProblem(string step, string problem) =>
        AssertError(File(["""{ "name": "My.App" }"""], step), 5, problem);

    [TestMethod]
    public void UnreadableFileIsNamed()
    {
        var path = Path.Join(AppContext.BaseDirectory, "no-such-launch-steps.json");
        Assert.Contains(path, Assert.Throws<ArgumentException>(() => PerfLaunchSteps.Read(path)).Message);
    }

    // The sources start in line 3, one per line, and the steps follow after the line that ends the sources.
    private static string File(string[] sources, string steps = """{ "builtin": "ProcessCreated" }""") =>
        "{ \"version\": 1,\n\"providers\": [\n" + string.Join(",\n", sources) + "\n], \"milestones\": [\n" + steps + "\n] }";

    private static void AssertError(string text, int line, string problem)
    {
        var error = Assert.Throws<ArgumentException>(() => PerfLaunchSteps.Parse(text, @"C:\my\steps.json"));
        Assert.StartsWith($@"C:\my\steps.json, line {line}: ", error.Message);
        Assert.Contains(problem, error.Message);
    }
}
