// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Which parts of WinUI Profiler a command needs.</summary>
internal enum ProfilerParts
{
    /// <summary>Reads traces and session files. Builds with the .NET SDK alone.</summary>
    Reader,

    /// <summary>Also connects to running apps. Its native parts need Visual Studio's C++ tools.</summary>
    Full,

    /// <summary>The desktop app, which shows a recording in a window. Building it needs the same tools as <see cref="Full"/>.</summary>
    App,
}

/// <param name="Stage">An empty folder for the source code.</param>
/// <param name="Output">The folder that receives the built files.</param>
/// <param name="Platform"><c>x64</c> or <c>ARM64</c>.</param>
/// <param name="Log">Receives each line the build prints. Without it, a failure's message ends with the last lines.</param>
internal sealed record ProfilerBuildRequest(string Stage, string Output, string Platform, ProfilerParts Parts, Action<string>? Log);

/// <summary>Builds the WinUI Profiler version this winapp works with from the public WinUI repository.</summary>
internal static class ProfilerSourceBuild
{
    internal const string Revision = "d6f1de538c8ffe549dc1e2ca75e8398d97e9e1de";
    private const string Repository = "https://github.com/microsoft/microsoft-ui-xaml.git";
    private const int ErrorLines = 15;

    // The XAML compiler, which only the desktop app needs, can't open files with longer paths, whatever Windows allows.
    // The longest one it opens is in a NuGet package below the checkout. Check that number when the revision changes.
    private const int LongestPath = 259;
    private const int LongestPathInCheckout = 181;

    /// <summary>What a message to the user calls it.</summary>
    internal static string Name(ProfilerParts parts) => parts switch
    {
        ProfilerParts.Reader => "WinUI Profiler",
        ProfilerParts.Full => "WinUI Profiler with its native parts",
        _ => "WinUI Profiler's desktop app",
    };

    internal static string Requirements(ProfilerParts parts) => $"Building {Name(parts)} needs Git, " + (parts == ProfilerParts.Reader
        ? "the .NET SDK 10.0.403 or a later 10.0 version, and a connection to github.com."
        : "PowerShell, the .NET SDK 10.0.403 or a later 10.0 version, " +
          "Visual Studio 2022 or 2026 (or its Build Tools) with the x64 and ARM64 C++ tools, the Windows SDK 10.0.26100.0, " +
          "and a connection to github.com.");

    internal static async Task BuildAsync(ProfilerBuildRequest request, CancellationToken token)
    {
        var checkout = Directory.CreateDirectory(Path.Join(request.Stage, "src")).FullName;
        if (request.Parts == ProfilerParts.App && checkout.Length + LongestPathInCheckout - LongestPath is > 0 and var excess)
        {
            throw new PathTooLongException($"The path of {Path.GetDirectoryName(request.Stage)} is {excess} characters too long to build the desktop app there. " +
                "Set WINAPP_CLI_CACHE_DIRECTORY to a folder with a shorter path, and retry.");
        }
        var requirements = Requirements(request.Parts);
        var git = FindTool("git.exe") ?? throw new FileNotFoundException($"Git was not found on PATH. {requirements}");
        var dotnet = FindTool("dotnet.exe") ?? throw new FileNotFoundException($"The .NET SDK was not found on PATH. {requirements}");

        Task<string> Git(params string[] args) =>
            RunAsync(git, checkout, ["-c", "core.hooksPath=NUL", .. args], request, capture: args[0] == "rev-parse", token);
        await Git("init", "--quiet", "--template=");
        await Git("remote", "add", "origin", Repository);
        await Git("sparse-checkout", "set", "--no-cone", "/tools/WinUIProfiler/", "/LICENSE", "/NOTICE.md");
        await Git("fetch", "--no-tags", "--no-recurse-submodules", "--depth=1", "--filter=blob:none", "origin", Revision);
        await Git("checkout", "--quiet", "--detach", Revision);
        if ((await Git("rev-parse", "HEAD")).Trim() != Revision)
        {
            throw new InvalidDataException("Git fetched a different WinUI commit than the one this winapp version works with. Check the Git configuration and retry.");
        }

        // The profiler's global.json selects the SDK, so each build starts in this folder.
        var root = Path.Join(checkout, "tools", "WinUIProfiler");
        Task Script(string name, params string[] args) => RunAsync(
            FindTool("pwsh.exe") ?? Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), root,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Join(root, "scripts", name),
                "-Configuration", "Release", "-Platform", request.Platform, .. args],
            request, capture: false, token);
        switch (request.Parts)
        {
            case ProfilerParts.Reader:
                await RunAsync(dotnet, root,
                    ["build", Path.Join("WinUIProfiler.Cli", "WinUIProfiler.Cli.csproj"), "-c", "Release",
                        "-r", "win-" + request.Platform.ToLowerInvariant(), "--self-contained", "false",
                        "-p:PlatformTarget=" + request.Platform, "-o", request.Output, "-nologo", "-v", "minimal"],
                    request, capture: false, token);
                break;
            case ProfilerParts.Full:
                await Script("Build-Cli.ps1", "-Publish", "-OutputDirectory", request.Output);
                break;
            case ProfilerParts.App:
                await Script("Build-App.ps1");
                // This script chooses the output folder itself and leaves its path in a file.
                var built = await File.ReadAllTextAsync(
                    Path.Join(root, "WinUIProfiler.App", "obj", $"ProfilerAppOutput.{request.Platform}.Release.txt"), token);
                Directory.Delete(request.Output);
                AtomicFile.MoveDirectory(Path.TrimEndingDirectorySeparator(built.Trim()), request.Output, token);
                break;
        }
        foreach (var notice in new[] { "LICENSE", "NOTICE.md" })
        {
            File.Copy(Path.Join(checkout, notice), Path.Join(request.Output, notice), overwrite: true);
        }
    }

    // Only absolute PATH entries count: a tool in the current folder, which can be a downloaded project, must not run.
    internal static string? FindTool(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(directory => directory.Trim('"')).Where(Path.IsPathFullyQualified)
        .Select(directory => Path.Join(directory, name)).FirstOrDefault(File.Exists);

    private static async Task<string> RunAsync(string executable, string workingDirectory, string[] arguments,
        ProfilerBuildRequest request, bool capture, CancellationToken token)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        // Git exports the repository it works on to its hooks, and winapp can be started from one.
        foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            info.Environment.Remove(key);
        }
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // A build server would outlive the build and keep the staging folder open.
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        token.ThrowIfCancellationRequested();
        var name = Path.GetFileName(executable);
        using var process = Process.Start(info) ?? throw new IOException($"Could not start {name}. {Requirements(request.Parts)}");
        process.StandardInput.Close();
        var last = new Queue<string>();
        var output = capture ? process.StandardOutput.ReadToEndAsync(CancellationToken.None) : Task.FromResult("");
        var drains = Task.WhenAll(Drain(process.StandardError), capture ? output : Drain(process.StandardOutput));
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It ended by itself in the meantime.
            }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            await drains;
        }
        if (process.ExitCode != 0)
        {
            throw new IOException(string.Join(Environment.NewLine,
                [$"{name} ended with exit code {process.ExitCode} while building WinUI Profiler. {Requirements(request.Parts)}",
                    .. request.Log is null ? last : Enumerable.Empty<string>()]));
        }
        return await output;

        async Task Drain(StreamReader reader)
        {
            while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
            {
                lock (last)
                {
                    request.Log?.Invoke(line);
                    last.Enqueue(line);
                    if (last.Count > ErrorLines)
                    {
                        last.Dequeue();
                    }
                }
            }
        }
    }
}
