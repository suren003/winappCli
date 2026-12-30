// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace WinApp.Cli.Services.Performance;

/// <summary>Whose functions a recording shows on the CPU.</summary>
internal static class PerfStackModes
{
    public const string None = "none";
    /// <summary>C++ and C# functions of every thread, with DLL loads and hard page faults. Needs an elevated recording.</summary>
    public const string All = "all";
}

/// <summary>What a recording does beyond recording the app's own events.</summary>
/// <param name="Stacks">One of <see cref="PerfStackModes"/>.</param>
/// <param name="Waits">Also record where threads wait and what wakes them. Needs <see cref="PerfStackModes.All"/>.</param>
/// <param name="BindTimeoutSec">How long the worker waits for the recording to start before it gives up.</param>
internal sealed record PerfRecordingOptions(string Stacks = PerfStackModes.None, bool Waits = false, int BindTimeoutSec = 30)
{
    /// <summary>
    /// The text of the user's own launch steps file, if there is one. Needs an elevated recording. The worker reads it
    /// from the capture directory.
    /// </summary>
    [JsonIgnore]
    public string? LaunchSteps { get; init; }

    public bool IsValid(string mode) => BindTimeoutSec is >= 1 and <= 600 &&
        (mode == PerfProfileModes.Elevated || Stacks == PerfStackModes.None && LaunchSteps is null) &&
        (Stacks == PerfStackModes.All || Stacks == PerfStackModes.None && !Waits);
}
