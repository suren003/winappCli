// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Where the functions of a recording were looked up last.</summary>
internal sealed record SymbolSearch(string Path, DateTime FinishedUtc);

/// <summary>
/// Names a recording's functions from symbol files (PDBs). WinUI Profiler keeps the names in its session file, so later
/// questions have them too.
/// </summary>
internal static class ProfilerSymbols
{
    /// <summary>The module of code that is in no file, for example what .NET compiled while the app ran.</summary>
    public const string UnknownModule = "?";

    public const string HowToAdd = "Add --symbols to download those of Windows, WinUI and .NET, or --symbol-path <folder> for others.";

    private const string Server = "https://msdl.microsoft.com/download/symbols";
    private const string SearchFile = "symbols.json";

    // The first download of all symbol files takes minutes.
    private static readonly TimeSpan OtherSearchTimeout = TimeSpan.FromMinutes(30);

    // Asking the server again for the files it doesn't have takes about ten seconds.
    private static readonly TimeSpan SearchAgainAfter = TimeSpan.FromHours(1);

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Looks for names where the options say, unless that was done a short time ago. A C++ app built on this computer gets the
    /// names of its own functions without being asked.
    /// </summary>
    public static async Task AddAsync(ProfilerSession session, PerfQueryOptions options, bool json, CancellationToken token)
    {
        var asked = options.Symbols || options.SymbolPath is not null;
        // For waits, the profiler reads other functions from the trace and names them itself.
        if (options.View == "waits" || (!asked && options is not ({ View: "cpu" } or { View: "explain", Id: not null })))
        {
            return;
        }
        var app = await session.AppCodeAsync(token);
        if (!app.HasSamples || (!asked && !app.HasSymbolFile))
        {
            return;
        }
        var path = SearchPath(app.Executable, options.SymbolPath, options.Symbols);
        bool IsDone() => session.ReadKept(SearchFile, ProfilerAnswersContext.Default.SymbolSearch) is { } last &&
            (!asked || (last.Path == path && IsRecent(last.FinishedUtc)));
        if (IsDone())
        {
            return;
        }
        using var exclusive = session.StillRecording
            ? null
            : PerfAnalysisStore.AcquireLock(session.Capture.Directory, ".symbols.lock", OtherSearchTimeout, token);
        if (IsDone())
        {
            return;
        }
        session.Report(Progress(options.Symbols));
        var answer = await session.AskAsync("symbolize", ["--symbol-path", path], ProfilerAnswersContext.Default.SymbolizeAnswer, null, token,
            json ? null : ShowProgress());
        if (answer.Failed == 0)
        {
            session.Keep(SearchFile, JsonSerializer.Serialize(new SymbolSearch(path, DateTime.UtcNow), ProfilerAnswersContext.Default.SymbolSearch));
        }
    }

    /// <summary>Whether looking for the same symbol files again would only repeat an earlier search.</summary>
    internal static bool IsRecent(DateTime finishedUtc) => DateTime.UtcNow - finishedUtc < SearchAgainAfter;

    internal static string Progress(bool download) => download
        ? "Downloading symbols (first run may take a few minutes)..."
        : "Reading symbols...";

    /// <summary>The folders in which a build on this computer left the symbol files of the app.</summary>
    internal static List<string> BuildFolders(string? executable)
    {
        // A recording from someone else must not make Windows sign in to a server it names, so only a folder on a drive is used.
        if (Path.GetDirectoryName(executable) is not [_, ':', '\\', ..] folder || folder.AsSpan().IndexOfAny(';', '*') >= 0)
        {
            return [];
        }
        // A packaged app runs from an AppX folder inside the build output, which has the symbol files.
        return Path.GetFileName(folder).Equals("AppX", StringComparison.OrdinalIgnoreCase) ? [folder, Path.GetDirectoryName(folder)!] : [folder];
    }

    internal static string SearchPath(string? executable, string? more, bool download)
    {
        var path = BuildFolders(executable);
        if (more is not null)
        {
            path.Add(more.Trim().Trim(';'));
        }
        if (download)
        {
            path.Add($"srv*{CrashDumpService.SymbolCacheDirectory}*{Server}");
        }
        return string.Join(';', path);
    }

    /// <summary>Whether a result of <see cref="SearchPath"/> includes Microsoft's server.</summary>
    internal static bool HasServer(string? path) => path?.EndsWith(Server, StringComparison.Ordinal) == true;

    /// <summary>What a view says when some of its functions have no name.</summary>
    public static IEnumerable<string> Hints(PerfQueryOptions options, IEnumerable<(string Module, string? Function)> functions)
    {
        var unnamed = functions.Where(function => function.Function is null).Select(function => function.Module).ToHashSet();
        if (unnamed.Remove(UnknownModule))
        {
            yield return "Unknown code is outside of all DLLs. Windows, .NET, and graphics drivers create such code while they run.";
        }
        if (unnamed.Count > 0)
        {
            yield return options.Symbols
                ? "No symbol file was found for the functions without a name."
                : "Functions without a name need symbol files. " + HowToAdd;
        }
    }

    /// <summary>Shows how many files are done, but not each of them.</summary>
    private static Action<string> ShowProgress()
    {
        var shown = Stopwatch.GetTimestamp();
        return line =>
        {
            // [12/120] ntdll.dll: named 355 of 355 addresses from ...
            var end = line.StartsWith('[') ? line.IndexOf(']') : -1;
            if (end < 0)
            {
                Console.Error.WriteLine(line);
            }
            else if (Stopwatch.GetElapsedTime(shown) >= ProgressInterval)
            {
                shown = Stopwatch.GetTimestamp();
                Console.Error.WriteLine($"  {line[1..end].Replace("/", " of ", StringComparison.Ordinal)} files done");
            }
        };
    }
}