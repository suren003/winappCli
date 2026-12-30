// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
using Spectre.Console;
using WinApp.Cli.Services.Performance;

namespace WinApp.Cli.Commands;

internal sealed partial class PerfCommand
{
    private static readonly Option<bool> FollowOption = new("--follow", "-f")
    {
        Description = "Show live values once a second until the recording ends or Ctrl+C. Ctrl+C doesn't stop the recording. With --json, prints one JSON object per line.",
    };

    /// <summary>Shows live values until the recording ends. Returns the final capture, or null after Ctrl+C.</summary>
    private static async Task<PerfCaptureDocument?> FollowAsync(PerfCaptureService service, IAnsiConsole console,
        string id, bool json, CancellationToken cancellationToken)
    {
        PerfCaptureDocument? capture = null;
        try
        {
            capture = await service.ControlAsync(id, "status", null, cancellationToken);
            var worker = capture.Worker;
            var display = new LiveDisplay(console, json);
            while (!capture.Finalized && IsRunning(worker))
            {
                display.Show(capture);
                await Task.Delay(250, cancellationToken);
                try
                {
                    // The recorder answers one request at a time. Reading its file keeps it free for mark and stop.
                    capture = PerfCaptureDocument.Load(capture.Directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // The recorder is replacing the file. The next round reads the new one.
                }
            }
            return await service.ControlAsync(id, "status", null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!json && capture is not null)
            {
                console.WriteLine(capture.State == "stopping" ? StillStopping(id)
                    : $"The recording continues.\nStop: winapp perf stop {id}");
            }
            return null;
        }
    }

    private static bool IsRunning(PerfProcessIdentity? worker)
    {
        try
        {
            using var process = worker?.Open();
            return process?.HasExited == false;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Writes a line for every new sample of a running recording.</summary>
    private sealed class LiveDisplay(IAnsiConsole console, bool json)
    {
        private const string Columns = "{0,6:F1} {1,7:F1} {2,7:F1} {3,7:F1} {4,7:F1} {5,5:F1} {6,7} {7,7} {8,9:F1}";
        private PerfLiveStatus? shown;
        private int rows;
        private int closingRounds;

        public void Show(PerfCaptureDocument capture)
        {
            var status = PerfLiveStatus.Create(capture);
            var isNew = status.TimeMs is not null && status.TimeMs != shown?.TimeMs;
            if (json)
            {
                if (isNew || status.State != shown?.State)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(status, PerfJsonContext.Default.PerfLiveStatus));
                }
            }
            else
            {
                if (shown is null)
                {
                    console.WriteLine("Ctrl+C ends this display, not the recording.");
                }
                if (isNew)
                {
                    WriteRow(status);
                }
                // Closing usually takes less than a second and needs no message then.
                if (status.State == "stopping" && ++closingRounds == 4)
                {
                    console.WriteLine("The recording has ended. Windows is closing the trace, which can take until the app closes.");
                }
            }
            shown = status;
        }

        private void WriteRow(PerfLiveStatus status)
        {
            WriteReason("Private working set", status.PrivateWorkingSetUnavailable, shown?.PrivateWorkingSetUnavailable);
            WriteReason("GPU use", status.GpuUnavailable, shown?.GpuUnavailable);
            // A redirected display needs the header only once.
            if (rows == 0 || console.Profile.Out.IsTerminal && rows % 20 == 0)
            {
                console.WriteLine(TableRow(Columns, "", "", "", "Working", "Private", "", "", "", ""));
                console.WriteLine(TableRow(Columns, "", "", "Private", "set", "working", "", "", "", "Trace"));
                console.WriteLine(TableRow(Columns, "Time s", "CPU %", "MiB", "MiB", "set MiB", "GPU %", "Threads", "Handles", "MiB"));
            }
            rows++;
            var values = status.Values!;
            console.WriteLine(TableRow(Columns, status.TimeMs / 1000, status.CpuPercent, MiB(values.PrivateBytes),
                MiB(values.WorkingSetBytes), MiB(values.PrivateWorkingSetBytes), values.GpuPercent,
                values.ThreadCount, values.HandleCount, MiB(status.TraceBytes)));
        }

        private void WriteReason(string counter, string? reason, string? shownReason)
        {
            if (reason is not null && reason != shownReason)
            {
                console.WriteLine($"{counter}: not available. {reason}");
            }
        }
    }
}
