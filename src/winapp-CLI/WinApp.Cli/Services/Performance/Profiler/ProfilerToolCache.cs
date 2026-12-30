// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// Keeps the WinUI Profiler builds of this user, one folder for each profiler version, processor architecture and set
/// of parts. A folder counts only when every file in it still matches the list written when it was built.
/// </summary>
internal sealed class ProfilerToolCache(IWinappDirectoryService directories)
{
    internal const string Executable = "WinUIProfiler.Cli.exe";
    internal const string AppExecutable = "WinUIProfiler.App.exe";
    private const string Receipt = ".winapp-complete";

    /// <summary>The apps the native parts can connect to. They are built for all of them.</summary>
    private static readonly string[] Platforms = ["x64", "ARM64"];

    internal Func<ProfilerBuildRequest, CancellationToken, Task> Build { get; init; } = ProfilerSourceBuild.BuildAsync;

    /// <summary>The folder of a complete build that has <paramref name="parts"/>, or null when it must be built first.</summary>
    internal string? Find(ProfilerParts parts)
    {
        // The build with the native parts reads recordings too.
        if (parts == ProfilerParts.Reader && Find(ProfilerParts.Full) is { } full)
        {
            return full;
        }
        var entry = Entry(parts);
        return IsComplete(entry, parts) ? entry : null;
    }

    /// <summary>The folder of a complete build that has <paramref name="parts"/>, built now when there is none.</summary>
    internal async Task<string> GetAsync(ProfilerParts parts, Action<string>? log, CancellationToken token)
    {
        if (Find(parts) is { } existing)
        {
            return existing;
        }
        if (parts != ProfilerParts.Reader && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            throw new PlatformNotSupportedException($"Building {ProfilerSourceBuild.Name(parts)} needs Windows 11.");
        }
        var entry = Entry(parts);
        var root = Directory.CreateDirectory(Path.GetDirectoryName(entry)!).FullName;
        using var lease = await AcquireAsync(entry + ".lock", token);
        // Another winapp can have built it while this one waited.
        if (Find(parts) is { } built)
        {
            return built;
        }

        var stage = Directory.CreateDirectory(Path.Join(root, Path.GetRandomFileName())).FullName;
        try
        {
            var output = Directory.CreateDirectory(Path.Join(stage, "out")).FullName;
            await Build(new(stage, output, Platform, parts, log), token);
            var files = Inventory(output);
            if (!HasRequiredFiles(files, parts))
            {
                throw new InvalidDataException("The build ended without some of WinUI Profiler's files.");
            }
            File.WriteAllLines(Path.Join(output, Receipt), Describe(Key(parts), files));
            token.ThrowIfCancellationRequested();
            // A damaged folder is moved aside only once its replacement is complete, and never deleted: it can hold
            // files that didn't come from a build.
            AtomicFile.ReplaceDirectory(output, entry, $"{entry}.invalid-{Guid.NewGuid():N}", token);
            return entry;
        }
        finally
        {
            DeleteStage(stage, log);
        }
    }

    internal static string Platform => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "ARM64",
        _ => throw new PlatformNotSupportedException("WinUI Profiler runs on x64 and ARM64 only. Use the x64 or ARM64 version of winapp."),
    };

    private string Entry(ProfilerParts parts) =>
        Path.Join(directories.GetGlobalWinappDirectory().FullName, "tools", "WinUIProfiler", Key(parts));

    private static string Key(ProfilerParts parts) => $"{ProfilerSourceBuild.Revision}-{Platform}" + parts switch
    {
        ProfilerParts.Reader => "-reader",
        ProfilerParts.App => "-app",
        _ => "",
    };

    private static async Task<FileStream> AcquireAsync(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private static bool IsComplete(string directory, ProfilerParts parts)
    {
        var receipt = Path.Join(directory, Receipt);
        if (!File.Exists(receipt))
        {
            return false;
        }
        try
        {
            var files = Inventory(directory);
            return HasRequiredFiles(files, parts) && File.ReadLines(receipt).SequenceEqual(Describe(Key(parts), files));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static Dictionary<string, long> Inventory(string directory) => new DirectoryInfo(directory)
        .EnumerateFiles("*", SearchOption.AllDirectories)
        .Where(file => file.FullName != Path.Join(directory, Receipt))
        .ToDictionary(file => Path.GetRelativePath(directory, file.FullName).Replace('\\', '/'), file => file.Length,
            StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Describe(string key, Dictionary<string, long> files) => files
        .OrderBy(file => file.Key, StringComparer.Ordinal)
        .Select(file => FormattableString.Invariant($"{file.Value}\t{file.Key}"))
        .Prepend(key);

    private static bool HasRequiredFiles(Dictionary<string, long> files, ProfilerParts parts) =>
        RequiredFiles(parts).All(file => files.GetValueOrDefault(file) > 0);

    internal static IEnumerable<string> RequiredFiles(ProfilerParts parts)
    {
        var program = Path.GetFileNameWithoutExtension(parts == ProfilerParts.App ? AppExecutable : Executable);
        string[] common = [program + ".exe", program + ".dll", program + ".deps.json", program + ".runtimeconfig.json",
            "WinUIProfiler.Core.dll", "LICENSE", "NOTICE.md"];
        if (parts == ProfilerParts.Reader)
        {
            return common;
        }
        if (parts == ProfilerParts.App)
        {
            common = [.. common, program + ".pri", "Microsoft.UI.Xaml.dll"];
        }
        return
        [
            .. common, "coreclr.dll", "hostpolicy.dll", "WinUIProfiler.Native.dll", "ConnectionPayloads/manifest.json",
            "NativeLauncher/manifest.json",
            .. Platforms.SelectMany(platform => new[]
            {
                $"ConnectionPayloads/{platform}/WinUIProfiler.Injector.exe",
                $"ConnectionPayloads/{platform}/WinUIProfiler.Tap.dll",
                $"NativeLauncher/{platform}/ProfilerLauncher.exe",
                $"NativeLauncher/{platform}/ProfilerRedirect.dll",
                $"NativeLauncher/{platform}/DETOURS-LICENSE.md",
            }),
        ];
    }

    private static void DeleteStage(string stage, Action<string>? log)
    {
        try
        {
            // Git writes its object files read-only.
            foreach (var file in Directory.EnumerateFiles(stage, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            }))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
            Directory.Delete(stage, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Could not delete the temporary build folder {stage}: {ex.Message}");
        }
    }
}
