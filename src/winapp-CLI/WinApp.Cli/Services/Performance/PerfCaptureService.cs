// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

internal sealed class PerfCaptureService(IWinappDirectoryService directories, IAppLauncherService launcher)
{
    // Longer than a recorder needs to end a recording.
    private static readonly TimeSpan SnapshotNoteTimeout = TimeSpan.FromSeconds(45);

    private string RegistryRoot => Path.Join(directories.GetGlobalWinappDirectory().FullName, "perf-control");

    /// <summary>Starts a worker as administrator. Tests replace it, because it can ask for approval.</summary>
    internal Action<string, string> StartElevatedWorker { get; init; } = LaunchElevatedWorker;

    public async Task<PerfControlRegistration> PrepareAsync(string directory, int durationSec, int maxSizeMiB,
        string mode, CancellationToken token, PerfRecordingOptions? options = null)
    {
        options ??= new();
        if (durationSec is < 1 or > 300 || maxSizeMiB is < 1 or > 1024)
        {
            throw new ArgumentException("Capture duration must be 1-300 seconds and maximum size 1-1024 MiB.");
        }
        if (mode is not (PerfProfileModes.Attach or PerfProfileModes.Elevated))
        {
            throw new ArgumentException($"Unknown profile mode '{mode}'.");
        }
        if (!options.IsValid(mode))
        {
            throw new ArgumentException($"These recording options can't be used with profile mode '{mode}'.");
        }
        var output = new DirectoryInfo(Path.GetFullPath(directory));
        output.Create();
        if (output.EnumerateFileSystemInfos().Any())
        {
            throw new IOException("The capture output directory must be empty.");
        }
        using var outputLease = mode == PerfProfileModes.Elevated
            ? PerfCaptureDirectoryLease.Open(output.FullName) : null;
        // CreateNew claims the directory before publishing any mutable capture state.
        using (new FileStream(Path.Join(output.FullName, ".capture-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }
        var launchSteps = mode == PerfProfileModes.Elevated ? options.LaunchSteps ?? PerfLaunchSteps.DefaultText : null;
        if (launchSteps is not null)
        {
            AtomicFile.WriteAllText(Path.Join(output.FullName, PerfLaunchSteps.FileName), launchSteps);
        }
        var id = Guid.NewGuid().ToString("N");
        var registry = new DirectoryInfo(Path.Join(RegistryRoot, id));
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(identity.User!);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        registry.Create(acl);
        using var registryLease = mode == PerfProfileModes.Elevated
            ? PerfCaptureDirectoryLease.Open(registry.FullName) : null;
        var registration = new PerfControlRegistration(id, output.FullName,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid(), durationSec, maxSizeMiB, Mode: mode,
            Options: options, LaunchStepsHash: launchSteps is null ? null : Hash(launchSteps));
        var registrationPath = Path.Join(registry.FullName, "control.json");
        var registrationText = JsonSerializer.Serialize(registration, PerfJsonContext.Default.PerfControlRegistration);
        AtomicFile.WriteAllText(registrationPath, registrationText);
        var capture = new PerfCaptureDocument
        {
            Id = id,
            Directory = output.FullName,
            SessionId = registration.SessionId,
            SessionName = "WinApp-Perf-" + id,
            DurationSec = durationSec,
            MaxSizeMiB = maxSizeMiB,
            Mode = mode,
        };
        capture.Save();
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot identify the current winapp executable.");
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add(Path.Join(AppContext.BaseDirectory, Assembly.GetEntryAssembly()!.GetName().Name + ".dll"));
        }
        arguments.Add(PerfCaptureWorker.InternalVerb);
        arguments.Add(registrationPath);
        if (mode == PerfProfileModes.Elevated)
        {
            // While Windows asks for approval, another program could change what is then recorded as administrator.
            arguments.Add(Hash(registrationText));
        }
        try
        {
            var commandLine = string.Join(' ', arguments.Select(WindowsCommandLine.EscapeArgument));
            if (mode == PerfProfileModes.Elevated)
            {
                StartElevatedWorker(executable, commandLine);
            }
            else
            {
                using var worker = launcher.LaunchExecutable(executable, commandLine, stdioMode: LaunchStdioMode.Suppress);
            }
            await PerfControlChannel.SendAsync(registration, new(registration.Credential, "status"), token);
            return registration;
        }
        catch (Exception ex)
        {
            capture.State = "failed";
            capture.StopReason = "readiness-failed";
            // A declined UAC prompt starts no worker, so there is nothing to shut down.
            capture.Error = ex is ElevationDeclinedException
                ? ex.Message
                : $"Performance worker readiness failed: {ex.Message.TrimEnd('.')}. Any unbound worker has a {options.BindTimeoutSec}-second shutdown deadline.";
            capture.Save();
            throw new InvalidOperationException($"{capture.Error} Capture details: {output.FullName}", ex);
        }
    }

    /// <summary>
    /// Launches the worker through a UAC prompt. Only the worker is elevated: it can start a system ETW session
    /// before the app exists, while winapp and the app keep running at the user's normal integrity level.
    /// </summary>
    private static void LaunchElevatedWorker(string executable, string arguments)
    {
        try
        {
            using var worker = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            }) ?? throw new InvalidOperationException("The elevated performance worker did not start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new ElevationDeclinedException(ex);
        }
    }

    private sealed class ElevationDeclinedException(Exception inner) : InvalidOperationException(
        "Administrator approval was declined. Accept the prompt, or record without it: " +
        "use --profile-mode attach with run, or --mode attach with perf start.", inner);

    /// <summary>
    /// Starts an elevated capture's recording before launch, scoped to the app that is about to start. The launcher is
    /// the process that will start it; without one, the launch steps before the app's process are not recorded.
    /// </summary>
    public static Task<PerfCaptureDocument> ArmAsync(PerfControlRegistration registration, PerfEtwScope scope,
        CancellationToken token, PerfProcessIdentity? launcher = null, PerfPrivateWinUI? privateWinUI = null) =>
        PerfControlChannel.SendAsync(registration, new(registration.Credential, "arm", Scope: scope, Launcher: launcher,
            PrivateWinUI: privateWinUI), token);

    internal const string EndedBeforeStart =
        "The recording ended before the app had started. Try again, with a longer duration if you set a short one.";

    /// <summary>Connects a capture to its app. Pass the launcher only if it started this app.</summary>
    public static Task<PerfCaptureDocument> BindAsync(PerfControlRegistration registration, PerfProcessIdentity target,
        string startupCoverage, bool debugger, CancellationToken token, PerfProcessIdentity? launcher = null,
        PerfPrivateWinUI? privateWinUI = null) =>
        ReadFinalCapture(registration, "status") is not null
            ? throw new InvalidOperationException(EndedBeforeStart)
            : PerfControlChannel.SendAsync(registration, new(registration.Credential, "bind", target,
                StartupCoverage: startupCoverage, DebuggerAttached: debugger, Launcher: launcher, PrivateWinUI: privateWinUI), token);

    public async Task<PerfCaptureDocument> ControlAsync(string id, string operation, string? name, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "N", out _))
        {
            throw new ArgumentException("A capture ID must be the 32-character ID returned by perf start.");
        }
        PerfControlRegistration registration;
        try
        {
            registration = ReadRegistration(Path.Join(RegistryRoot, id, "control.json"));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException(
                $"No capture with ID '{id}' was found. Run 'winapp perf start' to create one.", ex);
        }
        var capture = PerfCaptureDocument.Load(registration.Directory);
        ValidateOwnership(registration, capture);
        capture.Worker = registration.Worker;
        capture.Target = registration.Target;
        ThrowIfEnded(capture, operation);
        if (capture.Finalized && (operation == "status" ||
            (operation == "stop" && (capture.StopQpc is not null || registration.Worker is null))))
        {
            return capture;
        }
        if (capture.Worker is not null)
        {
            try
            {
                using var worker = capture.Worker.Open();
                if (worker.HasExited)
                {
                    throw new InvalidOperationException("The capture worker has exited.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                if (ReadFinalCapture(registration, operation) is { } finalized)
                {
                    return finalized;
                }
                capture.State = "failed";
                capture.Error = "Worker unavailable; ETW finalization and loss are unknown. " + ex.Message;
                capture.EventsLost = null;
                capture.BuffersLost = null;
                var elevated = capture.Mode == PerfProfileModes.Elevated;
                if (operation == "stop" && (elevated || capture.Target is not null))
                {
                    var stopped = false;
                    try
                    {
                        int? targetId = null;
                        if (!elevated)
                        {
                            using var target = capture.Target!.Open();
                            targetId = target.Id;
                        }
                        stopped = PrivateEtwSession.StopOwned(capture.SessionName, capture.SessionId, targetId,
                            Path.Join(capture.Directory, "trace.etl"));
                    }
                    catch (Exception recoveryError) when (recoveryError is ArgumentException or InvalidOperationException or Win32Exception)
                    {
                        capture.Error += " Orphan recovery failed: " + recoveryError.Message;
                        if (elevated)
                        {
                            capture.Error += $" The next elevated capture stops it, or run 'logman stop {capture.SessionName} -ets' as administrator.";
                        }
                    }
                    capture.StopQpc = Stopwatch.GetTimestamp();
                    capture.StoppedUtc = DateTime.UtcNow;
                    capture.StopReason = stopped ? "orphan-recovered" : "session-unavailable";
                    capture.TraceFiles = Directory.GetFiles(capture.Directory, "trace.etl*")
                        .Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();
                }
                capture.Save();
                return operation == "flush" ? throw new InvalidOperationException(capture.Error, ex) : capture;
            }
        }
        try
        {
            return await PerfControlChannel.SendAsync(registration, new(registration.Credential, operation, Name: name), token);
        }
        catch (Exception ex) when ((ex is IOException or OperationCanceledException) && !token.IsCancellationRequested)
        {
            // Finalization can close the pipe between the initial state read and the control reply.
            if (ReadFinalCapture(registration, operation) is { } finalized)
            {
                return finalized;
            }
            throw;
        }
    }

    /// <summary>
    /// Notes a snapshot in <c>capture.json</c>. The recorder writes that file from its memory, so it takes the note as
    /// long as it runs; after that nothing writes the file any more and winapp adds the note itself.
    /// </summary>
    public async Task<PerfCaptureDocument> NoteSnapshotAsync(string id, PerfSnapshotNote note)
    {
        var registration = ReadRegistration(Path.Join(RegistryRoot, id, "control.json"));
        var started = Stopwatch.GetTimestamp();
        while (registration.Worker is { } worker && IsRunning(worker))
        {
            using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                return await PerfControlChannel.SendAsync(registration, new(registration.Credential, "snapshot", Snapshot: note),
                    attempt.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && Stopwatch.GetElapsedTime(started) < SnapshotNoteTimeout)
            {
                // The recorder doesn't answer while it writes the end of the trace.
                await Task.Delay(100);
            }
        }
        var capture = PerfCaptureDocument.Load(registration.Directory);
        ValidateOwnership(registration, capture);
        capture.AddSnapshot(note);
        capture.Save();
        return capture;
    }

    internal static bool IsRunning(PerfProcessIdentity identity)
    {
        try
        {
            using var process = identity.Open();
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static PerfCaptureDocument? ReadFinalCapture(PerfControlRegistration registration, string operation)
    {
        if (operation is not ("status" or "stop" or "mark" or "flush"))
        {
            return null;
        }
        var latest = PerfCaptureDocument.Load(registration.Directory);
        ValidateOwnership(registration, latest);
        latest.Worker = registration.Worker;
        latest.Target = registration.Target;
        ThrowIfEnded(latest, operation);
        return latest.Finalized && latest.StopQpc is not null ? latest : null;
    }

    private static void ThrowIfEnded(PerfCaptureDocument capture, string operation)
    {
        if (capture.Finalized && operation is "mark" or "flush")
        {
            throw new InvalidOperationException((operation == "mark" ? "Markers require an active capture. " : "") +
                "This recording has already ended.");
        }
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <param name="hash">The hash that the text must have, if winapp gave one.</param>
    internal static PerfControlRegistration ReadRegistration(string path, string? hash = null)
    {
        if (new FileInfo(path).Length > 16384)
        {
            throw new InvalidDataException("Performance control registration exceeds its size limit.");
        }
        var text = AtomicFile.ReadAllText(path);
        if (hash is not null && hash != Hash(text))
        {
            throw new InvalidDataException("The performance control registration was changed after winapp wrote it.");
        }
        var registration = JsonSerializer.Deserialize(text, PerfJsonContext.Default.PerfControlRegistration)
            ?? throw new InvalidDataException("Empty performance control registration.");
        if (!Guid.TryParseExact(registration.Id, "N", out _) || registration.Credential.Length != 64 ||
            registration.SessionId == Guid.Empty || registration.DurationSec is < 1 or > 300 ||
            registration.MaxSizeMiB is < 1 or > 1024 ||
            registration.Mode is not (PerfProfileModes.Attach or PerfProfileModes.Elevated) ||
            registration.Options?.IsValid(registration.Mode) == false)
        {
            throw new InvalidDataException("Invalid performance control registration.");
        }
        return registration;
    }

    internal static void ValidateOwnership(PerfControlRegistration registration, PerfCaptureDocument capture)
    {
        if (capture.Id != registration.Id || capture.SessionId != registration.SessionId ||
            capture.SessionName != "WinApp-Perf-" + registration.Id || capture.Mode != registration.Mode ||
            !string.Equals(capture.Directory, registration.Directory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Capture ownership does not match the private control registry. No ETW session was changed.");
        }
    }
}
