// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

/// <summary>An app that winapp starts to record its launch.</summary>
/// <param name="Name">The file name of its .exe, or its app ID (AUMID).</param>
/// <param name="Scope">Limits an elevated recording to this app.</param>
/// <param name="Executable">The full path of its .exe. Null when Windows starts it by its app ID.</param>
internal sealed record PerfLaunchTarget(string Name, PerfEtwScope Scope, string? Executable, string? Arguments, string? WorkingDirectory)
{
    private const string Expected = "Give the path of the app's .exe, or the app ID of an installed app.";
    private const string AppIdHint = "'winapp devtools list --installed' shows the app IDs of installed WinUI apps.";

    /// <summary>Checks what the user asked for, so that mistakes are found before the recorder or the app starts.</summary>
    public static PerfLaunchTarget Find(string app, string? arguments, string? workingDirectory, IAppLauncherService launcher)
    {
        if (!Path.Exists(app))
        {
            return FindInstalled(app, arguments, workingDirectory, launcher);
        }
        var path = Path.GetFullPath(app);
        if (!File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{app}' isn't an .exe. {Expected} To record a project, use 'winapp run --profile'.");
        }
        // The app behind an alias has an .exe with another name, so the recording would miss it.
        if (ExecutionAliasResolver.TryReadAliasTarget(path) is { } alias)
        {
            throw new ArgumentException($"'{app}' is an app execution alias. " +
                (alias.ApplicationUserModelId is { } appId ? $"Use the app ID instead: {appId}" : $"Use the app ID instead. {AppIdHint}"));
        }
        if (workingDirectory is not null && !Directory.Exists(workingDirectory))
        {
            throw new ArgumentException($"The working directory '{workingDirectory}' doesn't exist.");
        }
        var name = Path.GetFileName(path);
        return new(name, new(ExecutableName: name), path, arguments,
            workingDirectory is null ? null : Path.GetFullPath(workingDirectory));
    }

    private static PerfLaunchTarget FindInstalled(string appId, string? arguments, string? workingDirectory, IAppLauncherService launcher)
    {
        if (appId.Split('!') is not [{ Length: > 0 } package, { Length: > 0 } application] || appId.AsSpan().ContainsAny('\\', '/', ':'))
        {
            throw new ArgumentException($"There is no file '{appId}'. {Expected} {AppIdHint}");
        }
        if (workingDirectory is not null)
        {
            throw new ArgumentException("--working-directory needs the path of an .exe. For an app ID, Windows chooses the folder.");
        }
        var registered = launcher.GetRegisteredPackageOrThrow(package) ??
            throw new ArgumentException($"The package '{package}' isn't installed for your user account. {AppIdHint}");
        var appIds = AppIds(package, registered.InstallLocation);
        if (appIds.Length > 0 && !appIds.Contains(appId, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The package '{package}' has no app '{application}'. Use {string.Join(" or ", appIds)}.");
        }
        return new(appId, new(PackageFullName: registered.FullName), null, arguments, null);
    }

    /// <summary>
    /// The app IDs in the manifest of an installed package. Windows can need half a minute to refuse a wrong one.
    /// Empty when the manifest can't be read; then only Windows checks the app ID.
    /// </summary>
    private static string[] AppIds(string package, string? installLocation)
    {
        if (string.IsNullOrEmpty(installLocation))
        {
            return [];
        }
        try
        {
            return [.. AppxManifestDocument.Load(Path.Join(installLocation, "AppxManifest.xml")).Document
                .Descendants(AppxManifestDocument.DefaultNs + "Application")
                .Select(app => $"{package}!{app.Attribute("Id")?.Value}")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return [];
        }
    }

    /// <summary>Starts the app. Disposing the result doesn't close the app.</summary>
    public ILaunchedProcess Start(IAppLauncherService launcher)
    {
        uint pid;
        try
        {
            if (Executable is not null)
            {
                // The app keeps running after winapp has returned, so it doesn't get winapp's console.
                return launcher.LaunchExecutable(Executable, Arguments, WorkingDirectory, LaunchStdioMode.Suppress);
            }
            pid = launcher.LaunchByAumid(Name, Arguments);
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            var code = ex is Win32Exception native ? native.NativeErrorCode : ex.HResult;
            var reason = Marshal.GetPInvokeErrorMessage(code).Replace("%1", Name, StringComparison.Ordinal);
            var nextStep = code switch
            {
                5 => " If it is an installed app, use its app ID.",
                740 => " Run winapp from an elevated terminal.",
                _ => null,
            };
            throw new InvalidOperationException($"Windows can't start {Name}: {reason}{nextStep}", ex);
        }
        try
        {
            return new LaunchedProcess(Process.GetProcessById(checked((int)pid)));
        }
        catch (ArgumentException)
        {
            throw Exited();
        }
    }

    /// <summary>The error for an app that closed before the recording was bound to its process.</summary>
    public InvalidOperationException Exited(int? exitCode = null) => new(
        $"{Name} exited right after launch{(exitCode is null ? null : $" (exit code {exitCode})")}, so the recording ended. " +
        "Check that it starts without winapp. If only one copy of it can run, close the other one first.");
}
