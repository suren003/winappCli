// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using WinApp.Cli.Services.DevTools;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>An app that WinUI Profiler can take snapshots of.</summary>
internal sealed record SnapshotTarget(PerfProcessIdentity Identity, string Name)
{
    private const string Xaml = "Microsoft.UI.Xaml.dll";
    private const string AppClosed = "The app has closed, so there is no element tree to save. Start it again and retry.";

    // How Windows answers while a process loads or unloads its modules: ERROR_PARTIAL_COPY.
    private const int ModulesChanging = 299;
    private const int AccessDenied = 5;

    /// <summary>
    /// Finds out why no snapshot is possible before anything is loaded into the app. WinUI Profiler would only say after
    /// 45 seconds that it got no connection.
    /// </summary>
    /// <param name="createdUtc">When the expected process started; null when the caller only knows its ID.</param>
    public static async Task<SnapshotTarget> OpenAsync(int pid, DateTime? createdUtc, CancellationToken token)
    {
        var name = "The app";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var process = createdUtc is { } created ? new PerfProcessIdentity(pid, created).Open() : Process.GetProcessById(pid);
                name = process.ProcessName;
                // The profiler needs all rights to the app. Reading its modules can succeed with fewer.
                _ = process.SafeHandle;
                var identity = PerfProcessIdentity.Read(process);
                var modules = process.Modules.Cast<ProcessModule>().Select(module => (Name: module.ModuleName, Path: module.FileName)).ToList();
                var xaml = modules.Find(module => module.Name.Equals(Xaml, StringComparison.OrdinalIgnoreCase)).Path;
                var problem = WhyNot(pid, name, process.MainModule?.FileName, [.. modules.Select(module => module.Name)],
                    xaml is null ? null : PeHelper.DetectPeArchitecture(xaml));
                return problem is null ? new(identity, name) : throw new SnapshotTargetException(problem);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ModulesChanging && attempt < 20)
            {
                await Task.Delay(50, token);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == AccessDenied)
            {
                throw new SnapshotTargetException(
                    $"{name} (PID {pid}) runs as administrator or as another user, so winapp can't connect to it. Run winapp as administrator, or start the app without administrator rights.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException and not SnapshotTargetException)
            {
                throw new SnapshotTargetException(AppClosed);
            }
        }
    }

    internal static string? WhyNot(int pid, string name, string? executablePath, string[] modules, string? architecture)
    {
        if (DevToolsAttachTarget.WhyNot(pid, name, executablePath, modules, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Snapshots work only for WinUI 3 apps with an open window.") is { } reason)
        {
            return reason;
        }
        return architecture is null or "x64" or "arm64"
            ? null
            : $"{name} (PID {pid}) is an {architecture} app. Snapshots work only for x64 and ARM64 apps. Build the app for one of them and retry.";
    }
}

internal sealed class SnapshotTargetException(string message) : InvalidOperationException(message);
