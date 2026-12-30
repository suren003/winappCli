// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance;

/// <summary>The apps in a file that <c>winapp perf import</c> can make a capture of, most events first.</summary>
internal sealed record PerfImportList
{
    public int SchemaVersion { get; } = 1;
    public required string File { get; init; }
    public required double DurationMs { get; init; }
    public required long? EventsLost { get; init; }
    public required List<PerfImportProcess> Processes { get; init; }
    public required List<string> Warnings { get; init; }
}

/// <param name="Name">The name of its .exe file. Null when the file doesn't have it.</param>
/// <param name="Events">Its events that winapp can use.</param>
/// <param name="StartRecorded">Whether the file has the start of the process, and with it the launch.</param>
/// <param name="Framework"><c>winui3</c>, <c>winui2</c>, <c>windows-xaml</c>, or null when the file doesn't say.</param>
internal sealed record PerfImportProcess(int Pid, string? Name, long Events, bool StartRecorded, string? Framework, string? WinUIVersion);

/// <summary>The capture that <c>winapp perf import</c> made.</summary>
internal sealed record PerfImportResult
{
    public int SchemaVersion { get; } = 1;
    public required string CaptureId { get; init; }
    public required string Directory { get; init; }
    public required PerfImportProcess Process { get; init; }
    /// <summary>When the recording began. Null when the file doesn't say.</summary>
    public required DateTime? StartedUtc { get; init; }
    public required double DurationMs { get; init; }
    public required PerfImportCoverage Coverage { get; init; }
    /// <summary>What was copied, relative to <see cref="Directory"/>.</summary>
    public required List<string> Files { get; init; }
    /// <summary>The views of <c>winapp perf analyze</c> that have something to show.</summary>
    public required List<string> Views { get; init; }
    public required List<string> Warnings { get; init; }
}

/// <summary>What the views say about the recording as a whole. They add what they find missing while they read it.</summary>
/// <param name="NotRecorded">What the file has nothing about.</param>
internal sealed record PerfImportCoverage(bool Complete, string Startup, uint? EventsLost, uint? BuffersLost, List<string> Reasons,
    List<string> NotRecorded);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PerfImportList))]
[JsonSerializable(typeof(PerfImportResult))]
internal sealed partial class PerfImportJsonContext : JsonSerializerContext;
