// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>A failure to get or run WinUI Profiler, with the code that <c>--json</c> reports for it.</summary>
internal sealed class ProfilerException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>WinUI Profiler is turned off, missing, damaged, or can't run on this machine.</summary>
    public const string Unavailable = "profiler_unavailable";

    /// <summary>winapp may only get WinUI Profiler after the user agreed, and nobody can be asked.</summary>
    public const string ConsentRequired = "profiler_consent_required";

    /// <summary>WinUI Profiler ran and could not answer.</summary>
    public const string Failed = "performance_error";

    public string Code { get; } = code;
}
