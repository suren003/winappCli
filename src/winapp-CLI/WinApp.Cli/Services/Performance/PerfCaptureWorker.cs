// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Windows.Win32.System.Diagnostics.Etw;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services.Performance.Profiler;

namespace WinApp.Cli.Services.Performance;

internal sealed class PerfCaptureWorker : IDisposable
{
    public const string InternalVerb = "__perf-worker";
    private readonly PerfCaptureDocument capture;
    private readonly PerfRecordingOptions options;
    private PerfControlRegistration registration;
    private readonly string registrationPath;
    private readonly IPrivateEtwApi? etwApi;
    private PrivateEtwSession? session;
    private Process? target;
    private readonly PerfWindowMonitor windowMonitor;
    // The trace's size at the last ten checks, which are about a second.
    private readonly Queue<long> traceSizes = new();
    private long deadline;
    // Closes the trace. It fails when Windows refused twice; a new attempt replaces it.
    private Task stopping = Task.CompletedTask;
    private long? targetExitedAt;
    private long lastProbe;
    private long lastResourceProbe;
    private long lastWindowProbe;
    private readonly PerfGpuCounters gpuCounters = new();

    private PerfCaptureWorker(
        PerfControlRegistration registration,
        string registrationPath,
        IPrivateEtwApi? etwApi,
        IPerfWindowSnapshotSource? windowSource)
    {
        this.registration = registration;
        options = registration.Options ?? new();
        this.registrationPath = registrationPath;
        this.etwApi = etwApi;
        capture = PerfCaptureDocument.Load(registration.Directory);
        PerfCaptureService.ValidateOwnership(registration, capture);
        if (registration.Worker is not null || capture.Worker is not null || capture.Target is not null || capture.State != "starting")
        {
            throw new InvalidDataException("The worker cannot take ownership of an existing capture.");
        }
        capture.Worker = PerfProcessIdentity.Read(Process.GetCurrentProcess());
        capture.DurationSec = registration.DurationSec;
        capture.MaxSizeMiB = registration.MaxSizeMiB;
        capture.Providers = PerfProviders.All;
        capture.ProviderStates = [];
        capture.Frequency = Stopwatch.Frequency;
        windowMonitor = new(
            windowSource ?? new PerfWindowSnapshotSource(
                new PerfWindowResponseProbe(new PerfWindowMessageNative())),
            capture.WindowEvidence);
        this.registration = registration with { Worker = capture.Worker };
        SaveRegistration();
        deadline = Stopwatch.GetTimestamp() + options.BindTimeoutSec * Stopwatch.Frequency;
    }

    public static async Task<int> RunAsync(
        string[] args,
        IPrivateEtwApi? etwApi = null,
        IPerfWindowSnapshotSource? windowSource = null)
    {
        if (args.Length is not (2 or 3))
        {
            Console.Error.WriteLine("Performance worker requires a private control registration.");
            return 1;
        }
        try
        {
            var registration = PerfCaptureService.ReadRegistration(args[1], args.ElementAtOrDefault(2));
            using var identity = WindowsIdentity.GetCurrent();
            var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            using var directories = elevated || registration.Mode == PerfProfileModes.Elevated
                ? PerfCaptureDirectoryLease.Open(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, registration.Directory)
                : null;
            using var worker = new PerfCaptureWorker(
                registration,
                args[1],
                etwApi,
                windowSource);
            return await worker.RunAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Performance worker failed: {ex.Message}");
            return 1;
        }
    }

    private async Task<int> RunAsync()
    {
        try
        {
            using var pipe = CreatePipe(capture.Id);
            capture.Save();
            if (capture.Mode == PerfProfileModes.Elevated)
            {
                // Windows can take long to answer on a busy PC, and the controller is already waiting.
                await Task.WhenAny(Task.Run(StopStaleElevatedSessions), Task.Delay(TimeSpan.FromSeconds(3)));
            }
            using var lifetime = new CancellationTokenSource();
            var connection = pipe.WaitForConnectionAsync(lifetime.Token);
            while (!capture.Finalized)
            {
                await Task.WhenAny(connection, Task.Delay(100));
                Advance();
                if (capture.Finalized)
                {
                    break;
                }
                if (capture.State != "stopping")
                {
                    ProbeRuntime();
                    ProbeResources();
                    ProbeWindows();
                }
                if (!connection.IsCompleted)
                {
                    continue;
                }
                await connection;
                using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    var request = await PerfControlChannel.ReadAsync(pipe, PerfJsonContext.Default.PerfControlRequest,
                        4096, requestTimeout.Token);
                    PerfControlResponse response;
                    try
                    {
                        response = await HandleAsync(request);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                    {
                        if (request.Operation is "arm" or "bind" && capture.ReadyQpc is null)
                        {
                            capture.Error = ex.Message;
                            await StopAsync("binding-failed", TimeSpan.FromSeconds(5));
                        }
                        response = new(capture, ex.Message);
                    }
                    using var responseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await PerfControlChannel.WriteAsync(pipe, response, PerfJsonContext.Default.PerfControlResponse,
                        responseTimeout.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidDataException)
                {
                    // A disconnected or malformed controller must not extend the capture deadline.
                    capture.LastControlError = "Control request failed: " + ex.Message;
                    capture.Save();
                }
                if (pipe.IsConnected)
                {
                    pipe.Disconnect();
                }
                connection = pipe.WaitForConnectionAsync(lifetime.Token);
            }
            lifetime.Cancel();
            try
            {
                await connection;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The worker owns this pending accept and cancels it before disposing the pipe.
            }
            return capture.State == "completed" ? 0 : 1;
        }
        catch (Exception ex)
        {
            capture.Error = ex.Message;
            try
            {
                await StopAsync("worker-error", TimeSpan.FromSeconds(10));
                if (!capture.Finalized)
                {
                    throw new TimeoutException("Windows did not close the trace in time.");
                }
            }
            catch (Exception stopError)
            {
                capture.State = "failed";
                capture.Error += "; stop failed: " + stopError.Message;
                capture.Save();
            }
            return 1;
        }
    }

    private async Task<PerfControlResponse> HandleAsync(PerfControlRequest request)
    {
        if (request.Credential is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Credential),
            Encoding.UTF8.GetBytes(registration.Credential)))
        {
            return new(null, "The capture control credential is invalid.");
        }
        switch (request.Operation)
        {
            case "status":
                return new(capture);
            case "arm":
                // An elevated capture starts recording before launch, scoped to the app that is about to start.
                if (capture.Mode != PerfProfileModes.Elevated || session is not null ||
                    request.Scope is not { ProcessId: null })
                {
                    throw new InvalidOperationException("Only an elevated capture can start recording before launch.");
                }
                if (request.PrivateWinUI is null)
                {
                    BeginRecording(request.Scope, null, request.Launcher is { } launcher ? new(ProcessId: launcher.Pid) : null);
                }
                else
                {
                    BeginRecording(request.Scope, null, request.Scope.PackageFullName is null ? null
                        : new(ExecutableName: PrivateWinUI.PackagedAppLauncher));
                    // Starting the app can take longer than the whole recording, so the duration only counts once it is there.
                    deadline = Math.Max(deadline, capture.ReadyQpc!.Value + options.BindTimeoutSec * Stopwatch.Frequency);
                }
                capture.Save();
                return new(capture);
            case "bind":
                if (capture.Target is not null || request.Target is null)
                {
                    throw new InvalidOperationException("A capture can bind to exactly one target process.");
                }
                if (capture.State == "stopping")
                {
                    throw new InvalidOperationException(PerfCaptureService.EndedBeforeStart);
                }
                target = request.Target.Open();
                capture.Target = request.Target;
                capture.ProcessName = target.ProcessName;
                registration = registration with { Target = request.Target };
                SaveRegistration();
                capture.Launcher = request.Launcher;
                capture.WinUIFolder = request.PrivateWinUI?.Folder;
                capture.WinUILauncherPid = request.PrivateWinUI?.LauncherPid;
                capture.StartupCoverage = request.StartupCoverage ?? capture.StartupCoverage;
                capture.DebuggerAttached = request.DebuggerAttached;
                if (session is null)
                {
                    if (capture.Mode == PerfProfileModes.Attach)
                    {
                        AllowAppContainerTrace(ProcessTrust.AppContainerSid(target), capture.Directory);
                    }
                    BeginRecording(new(ProcessId: target.Id), target);
                }
                else if (request.PrivateWinUI is not null)
                {
                    deadline = Stopwatch.GetTimestamp() + capture.DurationSec * Stopwatch.Frequency;
                }
                if (request.Target.CreationUtc < capture.ReadyUtc)
                {
                    RecordExistingGraphics();
                }
                capture.ProcessResources = new();
                ProbeResources(force: true);
                capture.Save();
                return new(capture);
            case "mark":
                if (capture.State != "recording")
                {
                    throw new InvalidOperationException("Markers require an active capture.");
                }
                if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 ||
                    capture.Markers.Any(m => m.Name == request.Name) || capture.Markers.Count >= 256)
                {
                    throw new ArgumentException("Markers require unique nonempty names of at most 128 characters; maximum 256 markers.");
                }
                capture.Markers.Add(new(request.Name, Stopwatch.GetTimestamp()));
                capture.Save();
                return new(capture);
            case "flush":
                if (capture.State != "recording")
                {
                    throw new InvalidOperationException("Only a running recording can write its events to the trace.");
                }
                // The session of an app that was attached to writes its events every second.
                if (capture.Mode == PerfProfileModes.Elevated)
                {
                    session!.Flush();
                }
                return new(capture);
            case "snapshot":
                // A snapshot that was being taken when the recording ended still belongs to it.
                if (request.Snapshot is not { } snapshot || capture.State is not ("recording" or "stopping"))
                {
                    throw new InvalidOperationException("Snapshots require an active capture.");
                }
                capture.AddSnapshot(snapshot);
                capture.Save();
                return new(capture);
            case "stop":
                if (capture.State != "stopping")
                {
                    capture.TargetExited = target?.HasExited == true;
                }
                await StopAsync(capture.TargetExited ? "target-exited" : "requested", TimeSpan.FromSeconds(5));
                return new(capture, stopping.IsFaulted && !capture.Finalized
                    ? $"Windows refused to end the recording: {stopping.Exception.InnerException!.Message} " +
                        "The capture is complete when the app closes. Stop the capture again to retry."
                    : null);
            default:
                throw new ArgumentException("Unknown performance control operation.");
        }
    }

    private void ProbeRuntime()
    {
        if (target is null || target.HasExited ||
            Stopwatch.GetTimestamp() - lastProbe < Stopwatch.Frequency)
        {
            return;
        }

        lastProbe = Stopwatch.GetTimestamp();
        try
        {
            target.Refresh();
            foreach (ProcessModule module in target.Modules)
            {
                if (capture.Runtime is null &&
                    string.Equals(module.ModuleName, "Microsoft.UI.Xaml.dll", StringComparison.OrdinalIgnoreCase))
                {
                    var architecture = PeHelper.DetectPeArchitecture(module.FileName);
                    capture.Runtime = new(module.FileName, module.FileVersionInfo.FileVersion, module.FileVersionInfo.ProductVersion, architecture);
                    capture.RuntimeProbeError = architecture is null ? "The loaded WinUI module architecture could not be identified." : null;
                    capture.Save();
                }
                if ((module.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
                    module.ModuleName.Equals("clr.dll", StringComparison.OrdinalIgnoreCase)) &&
                    !capture.ManagedRuntimes.Any(r => r.Path.Equals(module.FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    capture.ManagedRuntimes.Add(new(module.FileName, module.FileVersionInfo.FileVersion,
                        module.FileVersionInfo.ProductVersion, PeHelper.DetectPeArchitecture(module.FileName)));
                    capture.Save();
                }
            }
            if (capture.Runtime is null)
            {
                capture.RuntimeProbeError = "Microsoft.UI.Xaml.dll has not been observed in the target process.";
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            capture.RuntimeProbeError = ex.Message;
        }
    }

    private void ProbeResources(bool force = false)
    {
        if (target is null || capture.ProcessResources is not { } resources ||
            !force && Stopwatch.GetTimestamp() - lastResourceProbe < Stopwatch.Frequency)
        {
            return;
        }
        lastResourceProbe = Stopwatch.GetTimestamp();
        try
        {
            if (resources.Samples.Count >= PerfProcessResources.MaximumSamples)
            {
                throw new InvalidOperationException("Process resource sample limit reached.");
            }
            resources.Add(target, gpuCounters);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            resources.FailedSamples++;
            resources.LastError = ex.Message.Length > 512 ? ex.Message[..512] : ex.Message;
        }
        capture.Save();
    }

    private void ProbeWindows()
    {
        if (target is null || target.HasExited ||
            Stopwatch.GetTimestamp() - lastWindowProbe <
                PerfWindowEvidence.CadenceMs * Stopwatch.Frequency / 1000)
        {
            return;
        }
        lastWindowProbe = Stopwatch.GetTimestamp();
        if (windowMonitor.Observe(target.Id, lastWindowProbe))
        {
            if (capture.WindowEvidence.Truncated &&
                !capture.Warnings.Contains("Window experience events reached their capture limit."))
            {
                capture.Warnings.Add("Window experience events reached their capture limit.");
            }
            capture.Save();
        }
    }

    internal static string? UnfilteredProvidersWarning(PerfCaptureDocument capture)
    {
        // Private ETW sessions accept only scope filters, so Windows can reject event-ID filtering
        // and the provider records all of its events.
        var names = capture.ProviderStates
            .Where(s => s is { State: "enabled", EventIdFilterApplied: false })
            .Select(s => capture.Providers.FirstOrDefault(p => p.Id == s.Id)?.Name ?? s.Id.ToString())
            .ToArray();
        return names.Length == 0 ? null :
            $"Windows did not apply event filtering for {string.Join(", ", names)}, so unused events are also recorded. " +
            "UI-heavy scenarios can reach the size limit quickly; if recording stops with size-limit, " +
            "raise --max-size-mib (or --profile-max-size-mib) or shorten the scenario.";
    }

    /// <param name="launcher">The process that starts the app, for the sources that record it.</param>
    internal static PerfProviderState EnableProvider(PrivateEtwSession session, PerfProvider provider, PerfEtwScope? launcher = null)
    {
        try
        {
            var filtered = session.Enable(provider.Id, provider.KeywordMask,
                provider.Level, provider.EventIds, provider.Scope switch
                {
                    PerfProviderScope.Launcher => launcher,
                    PerfProviderScope.AllProcesses => PerfEtwScope.AllProcesses,
                    _ => null,
                });
            return new(provider.Id, "enabled", provider.EventIds is null ? null : filtered);
        }
        catch (Win32Exception ex) when (provider.Optional)
        {
            return new(provider.Id, "unavailable", null, ex.Message);
        }
    }

    private void BeginRecording(PerfEtwScope scope, Process? process, PerfEtwScope? launcher = null)
    {
        var functions = options.Stacks == PerfStackModes.All;
        if (capture.Mode == PerfProfileModes.Elevated)
        {
            var path = Path.Join(capture.Directory, PerfLaunchSteps.FileName);
            var launchSteps = File.Exists(path) ? PerfLaunchSteps.Read(path) : "";
            if (registration.LaunchStepsHash is { } hash && hash != PerfCaptureService.Hash(launchSteps))
            {
                throw new InvalidOperationException($"'{path}' was changed after winapp wrote it, so nothing was recorded.");
            }
            capture.Providers = [.. PerfProviders.Elevated(launchSteps == "" ? [] : PerfLaunchSteps.Parse(launchSteps, path), functions)
                .Where(p => launcher is not null || p.Scope != PerfProviderScope.Launcher)];
        }
        var activeSession = StartSession(scope, process, options.Waits ? PerfKernelEvents.FunctionsAndWaits
            : functions ? PerfKernelEvents.Functions : default);
        capture.Stacks = functions ? options.Stacks : null;
        capture.Waits = options.Waits ? true : null;
        foreach (var provider in capture.Providers)
        {
            capture.ProviderStates.Add(EnableProvider(activeSession, provider, launcher));
        }
        if (UnfilteredProvidersWarning(capture) is { } unfiltered)
        {
            capture.Warnings.Add(unfiltered);
        }
        capture.ReadyQpc = Stopwatch.GetTimestamp();
        capture.ReadyUtc = DateTime.UtcNow;
        deadline = capture.ReadyQpc.Value + capture.DurationSec * Stopwatch.Frequency;
        capture.State = "recording";
    }

    /// <summary>
    /// Records the Direct3D objects and the GPU memory that a running app has already. On their own, the event
    /// sources report only what changes.
    /// </summary>
    private void RecordExistingGraphics()
    {
        foreach (var provider in capture.Providers.Where(p => p.Id == PerfProviders.Direct3D11 || p.Id == PerfProviders.DxgKrnl))
        {
            if (!capture.ProviderStates.Any(state => state.Id == provider.Id && state.State == "enabled"))
            {
                continue;
            }
            try
            {
                session!.RequestState(provider.Id, provider.KeywordMask, provider.Level);
            }
            catch (Win32Exception ex)
            {
                capture.Warnings.Add($"{provider.Name} didn't report what existed before the recording started: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// A private session's ETL file is written by the target process itself. An AppContainer app, such as
    /// Calculator, can't create files in the user's folders, so StartTrace fails with access denied. Create the
    /// trace file and let only that app's AppContainer write it.
    /// </summary>
    internal static void AllowAppContainerTrace(SecurityIdentifier? appContainer, string directory)
    {
        if (appContainer is null)
        {
            return;
        }
        var trace = new FileInfo(Path.Join(directory, "trace.etl"));
        try
        {
            using (trace.Open(FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
            var acl = trace.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(appContainer,
                FileSystemRights.Write | FileSystemRights.Read | FileSystemRights.Synchronize, AccessControlType.Allow));
            trace.SetAccessControl(acl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The app runs in an AppContainer and can't write its trace to '{directory}': {ex.Message} " +
                "Choose an output directory on a local NTFS drive.", ex);
        }
    }

    private PrivateEtwSession StartSession(PerfEtwScope scope, Process? process, EVENT_TRACE_FLAG kernelEvents)
    {
        var until = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
        while (true)
        {
            session = new(capture.SessionName, capture.SessionId, scope,
                Path.Join(capture.Directory, "trace.etl"), capture.MaxSizeMiB, etwApi,
                elevated: capture.Mode == PerfProfileModes.Elevated, kernelEvents);
            if (session.CanEnable)
            {
                return session;
            }
            // StartTrace may succeed without a usable handle during early process
            // initialization. Finalize that request before retrying the same PID scope.
            session.Dispose();
            session = null;
            if (process is null || process.HasExited || Stopwatch.GetTimestamp() >= until)
            {
                throw new PerfEtwTargetNotReadyException();
            }
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// Creates the control pipe so only the current user can open it. The owner is set explicitly because an
    /// elevated worker would otherwise create a pipe owned by Administrators, which a non-elevated controller rejects.
    /// </summary>
    private static NamedPipeServerStream CreatePipe(string id)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(identity.User!);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PerfControlChannel.PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    /// <summary>
    /// An elevated session is owned by the system, so it keeps recording if its worker is killed. Stop sessions
    /// left behind by earlier elevated workers that are no longer running; only an elevated caller can.
    /// </summary>
    private void StopStaleElevatedSessions()
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(registrationPath));
        if (root is null || !Directory.Exists(root))
        {
            return;
        }
        foreach (var path in Directory.EnumerateFiles(root, "control.json", SearchOption.AllDirectories))
        {
            try
            {
                var other = PerfCaptureService.ReadRegistration(path);
                if (other.Id == registration.Id || other.Mode != PerfProfileModes.Elevated || other.Worker is null ||
                    IsRunning(other.Worker))
                {
                    continue;
                }
                PrivateEtwSession.StopOwned("WinApp-Perf-" + other.Id, other.SessionId, null,
                    Path.Join(other.Directory, "trace.etl"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or InvalidOperationException or Win32Exception)
            {
                // A session that cannot be verified as this capture's is left alone.
            }
        }

        static bool IsRunning(PerfProcessIdentity worker)
        {
            try
            {
                using var process = worker.Open();
                return !process.HasExited;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The trace size at which a recording ends. Windows drops what doesn't fit into the maximum size, so this leaves
    /// room for the events that are still in memory, about two buffers per processor, and for what arrives while
    /// Windows closes the trace, which takes up to a second. At the end of a recording of functions, Windows also
    /// lists all running programs, threads, and DLLs.
    /// </summary>
    /// <param name="growth">What the trace grew by in the last second.</param>
    internal static long SizeLimit(int maxSizeMiB, string mode, PerfRecordingOptions options, long growth)
    {
        const long MiB = 1024 * 1024;
        var buffers = mode == PerfProfileModes.Elevated
            ? 2L * Environment.ProcessorCount * PrivateEtwSession.SystemBufferKiB * 1024 : 0;
        var lists = options.Stacks == PerfStackModes.All ? 16 * MiB : 0;
        return maxSizeMiB * MiB - Math.Min(maxSizeMiB * MiB / 2, buffers + lists + growth + 4 * MiB);
    }

    private bool IsNearMaximumSize()
    {
        var size = Directory.EnumerateFiles(capture.Directory, "trace.etl*").Sum(p => new FileInfo(p).Length);
        traceSizes.Enqueue(size);
        if (traceSizes.Count > 10)
        {
            traceSizes.Dequeue();
        }
        return size >= SizeLimit(capture.MaxSizeMiB, capture.Mode, options, size - traceSizes.Peek());
    }

    /// <summary>Ends the recording when it's time to, and completes the capture when its trace is closed.</summary>
    private void Advance()
    {
        if (capture.State != "stopping")
        {
            if (target?.HasExited == true)
            {
                capture.TargetExited = true;
                BeginStop("target-exited");
            }
            else if (Stopwatch.GetTimestamp() >= deadline)
            {
                BeginStop(session is null ? "binding-timeout" : "duration");
            }
            else if (session is not null && IsNearMaximumSize())
            {
                BeginStop("size-limit");
            }
            return;
        }
        if (target?.HasExited == true)
        {
            targetExitedAt ??= Stopwatch.GetTimestamp();
        }
        if (stopping.IsCompletedSuccessfully)
        {
            Complete();
        }
        else if (stopping.IsFaulted && (capture.Mode == PerfProfileModes.Elevated || capture.Error is not null))
        {
            capture.Error = (capture.Error is null ? "" : capture.Error + "; ") +
                "stop failed: " + stopping.Exception.InnerException!.Message;
            if (capture.Mode == PerfProfileModes.Elevated)
            {
                capture.Error += $" The next elevated capture stops it, or run 'logman stop {capture.SessionName} -ets' as administrator.";
            }
            Complete();
        }
        // The session of an app that was attached to ends with the app. A crashed app can stay frozen for error
        // reporting before that. A stop that still waits then has a moment to report lost events.
        else if (targetExitedAt is { } exited &&
            (stopping.IsFaulted || Stopwatch.GetElapsedTime(exited) > TimeSpan.FromSeconds(10)))
        {
            Complete();
        }
    }

    /// <summary>Ends the recording, or tries again if Windows refused before, and waits a limited time for the trace.</summary>
    private async Task StopAsync(string reason, TimeSpan timeout)
    {
        if (capture.State != "stopping")
        {
            BeginStop(reason);
        }
        else if (stopping.IsFaulted)
        {
            StopSession();
        }
        await Task.WhenAny(stopping, Task.Delay(timeout));
        Advance();
    }

    private void BeginStop(string reason)
    {
        if (target?.HasExited == false)
        {
            ProbeResources(force: true);
        }
        ProbeRuntime();
        ProbeWindows();
        capture.State = "stopping";
        capture.StopReason = reason;
        capture.Save();
        StopSession();
    }

    // Windows can take long to close a trace, so the worker answers requests meanwhile.
    private void StopSession() => stopping = session is not { } active ? Task.CompletedTask : Task.Run(async () =>
    {
        try
        {
            active.Stop();
        }
        catch (Win32Exception)
        {
            await Task.Delay(500);
            active.Stop();
        }
    });

    private void Complete()
    {
        if (session is { Stopped: false } && target?.HasExited == true && capture.Mode == PerfProfileModes.Attach &&
            capture.Error is null)
        {
            capture.TargetExited = true;
            capture.StopReason = "target-exited";
        }
        capture.StopQpc = Stopwatch.GetTimestamp();
        capture.StoppedUtc = DateTime.UtcNow;
        capture.EventsLost = session?.EventsLost;
        capture.BuffersLost = session?.BuffersLost;
        capture.TraceFiles = Directory.GetFiles(capture.Directory, "trace.etl*")
            .Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();
        SetFinalState(capture, session?.Stopped == true);
        capture.Save();
    }

    internal static void SetFinalState(PerfCaptureDocument capture, bool sessionStopped)
    {
        var appClosed = capture.StopReason == "target-exited" && capture.TargetExited && capture.ReadyQpc is not null;
        var normalStop = sessionStopped && capture.StopReason is "duration" or "requested" &&
            capture.Runtime is not null && capture.EventsLost == 0 && capture.BuffersLost == 0;
        capture.State = capture.Error is null && (appClosed || normalStop) ? "completed" : "failed";
        if (appClosed && capture.State == "completed")
        {
            capture.Warnings.Add("Recording ended when the app exited. Its final buffered events and loss statistics may be unavailable; retained events can still be analyzed.");
        }
        if (capture.State == "failed")
        {
            capture.Error ??= $"Capture stopped with {capture.StopReason}; runtime or final ETW statistics may be unavailable.";
        }
    }

    public void Dispose()
    {
        gpuCounters.Dispose();
        target?.Dispose();
        // A stop that never returned still uses the session's memory.
        if (stopping.IsCompleted)
        {
            session?.Dispose();
        }
    }

    private void SaveRegistration() => Helpers.AtomicFile.WriteAllText(registrationPath,
        JsonSerializer.Serialize(registration, PerfJsonContext.Default.PerfControlRegistration));
}
