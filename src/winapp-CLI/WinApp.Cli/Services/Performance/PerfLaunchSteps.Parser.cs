// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinApp.Cli.Services.Performance;

internal static partial class PerfLaunchSteps
{
    private const long MaximumBytes = 1024 * 1024;

    // The launch step sources that belong to the Windows kernel.
    private static readonly Guid Win32kTraceLogging = new("487d6e37-1b9d-46d3-a8fd-54ce8bdf8a53");
    private static readonly Guid KernelProcess = new("22fb2cd6-0e7b-422b-a0c7-2fad1fd0e716");

    /// <summary>Reads a launch steps file. An error says which file and why.</summary>
    public static string Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException($"There is no launch steps file '{path}'.");
        }
        try
        {
            if (new FileInfo(path).Length > MaximumBytes)
            {
                throw new ArgumentException($"The launch steps file '{path}' is larger than 1 MiB.");
            }
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException($"Could not read the launch steps file '{path}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Checks a launch steps file and returns the event sources it adds to a recording. An error names the file, the
    /// line and the problem.
    /// </summary>
    public static PerfProvider[] Parse(string text, string path) => new Parser(Encoding.UTF8.GetBytes(text), path).Parse();

    /// <summary>The ID that an EventSource or TraceLogging provider derives from its name.</summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "Providers derive their ID from their name with SHA-1. It protects nothing.")]
    internal static Guid SourceId(string name)
    {
        ReadOnlySpan<byte> prefix =
            [0x48, 0x2C, 0x2D, 0xB2, 0xC3, 0x90, 0x47, 0xC8, 0x87, 0xF8, 0x1A, 0x15, 0xBF, 0xC1, 0x30, 0xFB];
        var hash = SHA1.HashData([.. prefix, .. Encoding.BigEndianUnicode.GetBytes(name.ToUpperInvariant())]);
        hash[7] = (byte)(hash[7] & 0x0F | 0x50);
        return new(hash.AsSpan(0, 16));
    }

    private sealed class Parser(byte[] json, string path)
    {
        private sealed record Item(JsonElement Value, string Name, int Line);

        // Every recording has these sources. Steps name them without listing them.
        private static readonly Dictionary<string, Guid> Recorded = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Microsoft-Windows-XAML"] = PerfProviders.Xaml,
            ["Microsoft-Windows-XAML-Diagnostics"] = PerfProviders.Diagnostics,
            ["Microsoft-Windows-XAML-Profiler"] = PerfProviders.XamlProfiler,
            ["Microsoft.UI.Xaml"] = PerfProviders.Operational,
            ["Microsoft.UI.Xaml.Controls"] = PerfProviders.ControlsTelemetry,
            ["Microsoft-Windows-Direct3D11"] = PerfProviders.Direct3D11,
            ["Microsoft-Windows-DirectComposition"] = PerfProviders.DirectComposition,
            ["Microsoft-Windows-DxgKrnl"] = PerfProviders.DxgKrnl,
            ["Microsoft-Windows-Win32k"] = PerfProviders.Win32k,
        };

        private readonly List<PerfProvider> listed = [];
        private readonly HashSet<Guid> fromApp = [];
        private readonly HashSet<Guid> fromLauncher = [];

        public PerfProvider[] Parse()
        {
            var (providers, milestones) = ReadItems();
            foreach (var provider in providers)
            {
                listed.Add(ReadProvider(provider));
            }
            foreach (var milestone in milestones)
            {
                ReadMilestone(milestone);
            }
            return [.. listed.Select(p => p with { Scope = ScopeOf(p.Id) })];
        }

        private PerfProviderScope ScopeOf(Guid id) =>
            id == Win32kTraceLogging || id == KernelProcess || fromLauncher.Contains(id) && fromApp.Contains(id)
                ? PerfProviderScope.AllProcesses
                : fromLauncher.Contains(id) ? PerfProviderScope.Launcher : PerfProviderScope.App;

        private (List<Item> Providers, List<Item> Milestones) ReadItems()
        {
            var reader = new Utf8JsonReader(json, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var version = false;
            List<Item> providers = [];
            List<Item>? milestones = null;
            try
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw Error(LineOf(reader), "the file must be a JSON object");
                }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var property = reader.GetString();
                    var line = LineOf(reader);
                    reader.Read();
                    switch (property)
                    {
                        case "version":
                            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var number) || number != 1)
                            {
                                throw Error(line, "\"version\" must be 1");
                            }
                            version = true;
                            break;
                        case "providers":
                            providers = ReadArray(ref reader, property, line, "provider");
                            break;
                        case "milestones":
                            milestones = ReadArray(ref reader, property, line, "milestone");
                            break;
                        default:
                            throw Unknown(line, "the file", property!, "version", "providers", "milestones");
                    }
                }
                // Fails when anything but comments follows the object.
                reader.Read();
            }
            catch (JsonException ex)
            {
                throw Error((int)(ex.LineNumber ?? 0) + 1, "not valid JSON: " + ex.Message.Split(" LineNumber:")[0].TrimEnd('.'));
            }
            if (!version)
            {
                throw Error(1, "the file needs \"version\": 1");
            }
            return (providers, milestones ?? throw Error(1, "the file needs \"milestones\""));
        }

        private List<Item> ReadArray(ref Utf8JsonReader reader, string property, int line, string itemName)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw Error(line, $"\"{property}\" must be an array");
            }
            var items = new List<Item>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var name = $"{itemName} {items.Count + 1}";
                line = LineOf(reader);
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw Error(line, $"{name} must be an object");
                }
                items.Add(new(JsonElement.ParseValue(ref reader), name, line));
            }
            return items;
        }

        private PerfProvider ReadProvider(Item item)
        {
            Allow(item, "name", "guid", "level", "keywords");
            var name = Text(item, "name") ?? throw Error(item.Line, $"{item.Name} needs a \"name\"");
            var id = Guid.Empty;
            if (Text(item, "guid") is not { } guid)
            {
                id = SourceId(name);
            }
            else if (!Guid.TryParse(guid, out id))
            {
                throw Error(item.Line, $"the \"guid\" of {item.Name} is not a GUID: {guid}");
            }
            if (Recorded.ContainsKey(name) || Recorded.ContainsValue(id))
            {
                throw Error(item.Line, $"{name} is always recorded; use it in \"milestones\" without listing it here");
            }
            if (listed.Find(p => p.Id == id || p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } same)
            {
                throw Error(item.Line, same.Id == id && !same.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                    ? $"{name} has the same GUID as {same.Name}, {id}"
                    : $"{name} is listed twice");
            }
            byte level = 5;
            if (item.Value.TryGetProperty("level", out var value) &&
                (value.ValueKind != JsonValueKind.Number || !value.TryGetByte(out level) || level == 0))
            {
                throw Error(item.Line, $"the \"level\" of {item.Name} must be a number from 1 (critical) to 5 (verbose), or a higher level of the source");
            }
            var keywords = ulong.MaxValue;
            if (item.Value.TryGetProperty("keywords", out value) && !TryReadKeywords(value, out keywords))
            {
                throw Error(item.Line, $"the \"keywords\" of {item.Name} must be a number or a string such as \"0x400000000000\"");
            }
            return new(id, name, keywords.ToString("x", CultureInfo.InvariantCulture), level, Optional: true);
        }

        private void ReadMilestone(Item item)
        {
            Allow(item, "label", "builtin", "provider", "event", "labelFrom", "where", "process", "from", "repeats");
            var label = Text(item, "label");
            var labelFrom = Text(item, "labelFrom");
            var providerName = Text(item, "provider");
            var eventName = Text(item, "event");
            var from = Text(item, "from");
            Text(item, "process");
            var repeats = item.Value.TryGetProperty("repeats", out var value);
            if (repeats && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Error(item.Line, $"\"repeats\" of {item.Name} must be true or false");
            }
            CheckConditions(item);
            if (Text(item, "builtin") is { } builtin)
            {
                if (!builtin.Equals("ProcessCreated", StringComparison.OrdinalIgnoreCase) &&
                    !builtin.Equals("FirstFrameDrawn", StringComparison.OrdinalIgnoreCase))
                {
                    throw Error(item.Line, $"\"builtin\" of {item.Name} must be ProcessCreated or FirstFrameDrawn");
                }
                if (Array.Find(["provider", "event", "labelFrom", "where", "from", "repeats"],
                    name => item.Value.TryGetProperty(name, out _)) is { } extra)
                {
                    throw Error(item.Line, $"{item.Name} is a built-in step and can't have \"{extra}\"");
                }
                return;
            }
            if (providerName is null || eventName is null)
            {
                throw Error(item.Line, $"{item.Name} needs \"provider\" and \"event\", or \"builtin\"");
            }
            var always = Recorded.TryGetValue(providerName, out var id);
            if (!always)
            {
                id = listed.Find(p => p.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase))?.Id
                    ?? throw Error(item.Line, $"{item.Name} uses {providerName}, which is not in \"providers\"");
            }
            if (label is null == labelFrom is null)
            {
                throw Error(item.Line, $"{item.Name} needs either \"label\" or \"labelFrom\"");
            }
            var launcher = "launcher".Equals(from, StringComparison.OrdinalIgnoreCase);
            if (from is not null && !launcher && !from.Equals("app", StringComparison.OrdinalIgnoreCase))
            {
                throw Error(item.Line, $"\"from\" of {item.Name} must be app or launcher");
            }
            if (launcher && always)
            {
                throw Error(item.Line, $"{item.Name} can't be from the launcher, because {providerName} is only recorded for the app");
            }
            if (launcher && repeats)
            {
                throw Error(item.Line, $"{item.Name} is from the launcher and can't have \"repeats\"");
            }
            (launcher ? fromLauncher : fromApp).Add(id);
        }

        private void CheckConditions(Item item)
        {
            if (!item.Value.TryGetProperty("where", out var where))
            {
                return;
            }
            if (where.ValueKind != JsonValueKind.Object)
            {
                throw Error(item.Line, $"\"where\" of {item.Name} must be an object of field names and values, such as {{ \"Page\": \"Home\" }}");
            }
            foreach (var condition in where.EnumerateObject())
            {
                if (condition.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.True or JsonValueKind.False) &&
                    !(condition.Value.ValueKind == JsonValueKind.Number && condition.Value.TryGetDecimal(out _)))
                {
                    throw Error(item.Line, $"the value of \"{condition.Name}\" in \"where\" of {item.Name} must be a string, a number, true or false");
                }
            }
        }

        private void Allow(Item item, params string[] properties)
        {
            foreach (var property in item.Value.EnumerateObject())
            {
                if (!properties.Contains(property.Name))
                {
                    throw Unknown(item.Line, item.Name, property.Name, properties);
                }
            }
        }

        private string? Text(Item item, string property)
        {
            if (!item.Value.TryGetProperty(property, out var value))
            {
                return null;
            }
            return value.ValueKind == JsonValueKind.String && value.GetString()!.Trim() is { Length: > 0 } text
                ? text : throw Error(item.Line, $"\"{property}\" of {item.Name} must be a string that is not empty");
        }

        private static bool TryReadKeywords(JsonElement value, out ulong keywords)
        {
            keywords = 0;
            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.TryGetUInt64(out keywords);
            }
            var text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
            return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out keywords)
                : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out keywords);
        }

        private int LineOf(in Utf8JsonReader reader) => json.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n') + 1;

        private ArgumentException Unknown(int line, string where, string property, params string[] expected) =>
            Error(line, $"{where} has the unknown property \"{property}\"; expected {string.Join(", ", expected.Select(name => $"\"{name}\""))}");

        private ArgumentException Error(int line, string problem) => new($"{path}, line {line}: {problem}.");
    }
}
