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
    /// The event sources of an elevated recording: those of every recording, some of them with more events, window
    /// focus, GPU memory, and the sources of the launch steps. With <paramref name="functions"/>, .NET also reports
    /// where its functions are in memory, which names the C# functions of CPU samples. .NET leaves out the names
    /// below level 5.
    /// </summary>
    public static PerfProvider[] Elevated(IEnumerable<PerfProvider> launchSteps, bool functions = false)
    {
        List<PerfProvider> providers =
        [
            .. All.Select(WithMoreEvents),
            new(Win32k, "Microsoft-Windows-Win32k", "2000", 4, Optional: true) { Scope = PerfProviderScope.AllProcesses },
            // Memory that a process gets and returns, and how much it uses and may use.
            new(DxgKrnl, "Microsoft-Windows-DxgKrnl", "44", 5, [33, 34, 35, 36, 37, 38, 366, 367], Optional: true)
            {
                Scope = PerfProviderScope.AllProcesses,
            },
        ];
        if (functions)
        {
            // Lists the functions and assemblies that a running app has loaded already.
            providers.Add(new(ClrRundown, "Microsoft-Windows-DotNETRuntimeRundown", "78", 5, [143, 153], Optional: true));
        }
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
                Keywords = (provider.KeywordMask | step.KeywordMask).ToString("x", CultureInfo.InvariantCulture),
                Level = Math.Max(provider.Level, step.Level),
                EventIds = null,
            };
        }
        return [.. providers];

        PerfProvider WithMoreEvents(PerfProvider provider)
        {
            if (provider.Id == Diagnostics)
            {
                return provider with { EventIds = null };
            }
            if (provider.Id == DirectComposition)
            {
                // 1: created object, 30: released object.
                return provider with { EventIds = [1, .. provider.EventIds!, 30] };
            }
            // 143: compiled function, 152: loaded assembly, 159: function that was compiled when the app was built.
            return functions && provider.Id == Clr
                ? provider with { Keywords = "2000000019", Level = 5, EventIds = [.. provider.EventIds!, 143, 152, 159] }
                : provider;
        }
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
