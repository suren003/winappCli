// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>The IDs the views give to what they list, a letter and the profiler's own number, and the addresses users can give instead.</summary>
internal static class ProfilerIds
{
    public static bool Is(string text, char letter) => text.StartsWith(letter) &&
        ulong.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>Reads an address in hex with 0x or as a decimal number; null when the text is neither.</summary>
    public static long? ParseAddress(string text)
    {
        var isHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return long.TryParse(isHex ? text[2..] : text, isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var address) && address > 0 ? address : null;
    }

    public static string Address(long address) => string.Create(CultureInfo.InvariantCulture, $"0x{address:X}");
}
