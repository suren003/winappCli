// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance;

/// <summary>The processes whose events an event source records in an elevated recording.</summary>
internal enum PerfProviderScope
{
    /// <summary>The recorded app.</summary>
    App,
    /// <summary>The winapp process that starts the app.</summary>
    Launcher,
    /// <summary>Every process. Windows can't filter the events of a kernel source by process.</summary>
    AllProcesses,
}

internal static partial class PerfProviders
{
    /// <summary>
    /// The event sources of an elevated recording: those of every recording with all diagnostics events, window
    /// focus, and the sources of the launch steps.
    /// </summary>
    public static PerfProvider[] Elevated(IEnumerable<PerfProvider> launchSteps)
    {
        List<PerfProvider> providers =
        [
            .. All.Select(p => p.Id == Diagnostics ? p with { EventIds = null } : p),
            new(Win32k, "Microsoft-Windows-Win32k", "2000", 4, Optional: true) { Scope = PerfProviderScope.AllProcesses },
        ];
        foreach (var step in launchSteps)
        {
            var index = providers.FindIndex(p => p.Id == step.Id);
            if (index < 0)
            {
                providers.Add(step);
                continue;
            }
            // Turning on a source again replaces its settings, so ask once for the events of both.
            var provider = providers[index];
            providers[index] = provider with
            {
                Keywords = (Parse(provider.Keywords) | Parse(step.Keywords)).ToString("x", CultureInfo.InvariantCulture),
                Level = Math.Max(provider.Level, step.Level),
                EventIds = null,
            };
        }
        return [.. providers];

        static ulong Parse(string keywords) => ulong.Parse(keywords, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Selects the events the analysis reads from a recording of the given sources. When more events of a source
    /// were asked for than the analysis uses, only the ones it uses count, as if nothing else had been recorded.
    /// </summary>
    public static Func<Guid, ushort, bool> AnalyzedEvents(IEnumerable<PerfProvider> recorded)
    {
        var selected = new Dictionary<Guid, ushort[]?>();
        foreach (var provider in recorded)
        {
            if (Array.Find(Analyzed, p => p.Id == provider.Id) is { } analyzed)
            {
                selected[provider.Id] = analyzed.EventIds is { } ids && !ids.AsSpan().SequenceEqual(provider.EventIds)
                    ? ids : null;
            }
        }
        return (provider, id) => selected.TryGetValue(provider, out var ids) && (ids is null || ids.Contains(id));
    }
}
