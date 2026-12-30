// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The event source in which newer WinUI versions report composition objects, textures, and storyboards.</summary>
internal static class GraphicsEvents
{
    private const string Source = "Microsoft-Windows-XAML-Profiler";
    // How the profiler shortens the name where it counts events.
    private const string CountedAs = "XAML-Prof";

    /// <summary>Tells why the recording has nothing from this source; null when it has something.</summary>
    /// <param name="what">What the caller looked for, for example <c>storyboards</c>.</param>
    public static async Task<string?> WhyMissingAsync(ProfilerSession session, string what, CancellationToken token)
    {
        var summary = await session.AskAsync("summary", [], ProfilerAnswersContext.Default.SummaryAnswer, "summary", token);
        if (summary.Counts.Any(count => count.Provider == CountedAs))
        {
            return null;
        }
        return session.Capture.Providers.Any(provider => provider.Name.StartsWith(Source, StringComparison.Ordinal))
            ? $"The app's WinUI version doesn't report {what}. That needs a version newer than Windows App SDK 2.7.2."
            : $"This recording doesn't have WinUI's events about {what}. Record again with this version of winapp. " +
                "The app also needs a WinUI version newer than Windows App SDK 2.7.2.";
    }

    /// <summary>Turns a name such as <c>SurfaceChanged</c> into <c>surface changed</c>.</summary>
    public static string? Words(string? name) => name is null
        ? null
        : string.Concat(name.Select((letter, index) => char.IsUpper(letter) && index > 0 ? " " + char.ToLowerInvariant(letter) : letter.ToString().ToLowerInvariant()));
}
