// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;

namespace WinApp.Cli.Services.Performance;

/// <summary>
/// The launch steps the <c>launch</c> view lists, and the event sources that report them. The file format is the
/// WinUI Profiler's marker configuration, version 1.
/// </summary>
internal static partial class PerfLaunchSteps
{
    /// <summary>The copy a capture keeps of the launch steps it was recorded with.</summary>
    public const string FileName = "markers.json";

    private static readonly Lazy<string> Default = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("launch-steps.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>winapp's own launch steps, including the comments that explain the format.</summary>
    public static string DefaultText => Default.Value;
}
