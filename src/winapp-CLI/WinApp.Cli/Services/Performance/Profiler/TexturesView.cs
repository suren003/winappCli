// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Windows.Win32.Graphics.Dxgi.Common;

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>
/// The textures of the app and the elements they hold, or how many surfaces each element got. For one element, texture, or
/// surface, the times in which they belonged together.
/// </summary>
internal static class TexturesView
{
    internal const string NoMemory = "Only recordings made as administrator tell how much memory a texture takes.";

    private const string Surfaces = "surfaces";
    private const string Shared = "shared";
    private const int MaximumElements = 10;

    public static void Validate(PerfQueryOptions options)
    {
        if (options.Family is not (null or "textures" or Surfaces or Shared))
        {
            throw new ArgumentException("--family for --view textures must be textures, surfaces or shared.");
        }
        if (options.Family == Shared && (options.Id ?? options.Element) is not null)
        {
            throw new ArgumentException("--family shared lists the textures that more than one element uses. Leave out --id and --element.");
        }
        if (options.Element is { } element && !ProfilerIds.Is(element, 'o') && ProfilerIds.ParseAddress(element) is null)
        {
            throw new ArgumentException("--element for --view textures must be an element's ID or address, such as o17 or 0x22E82A10B40.");
        }
        if (options.Id is { } id && !IsAddress(id) && (options.Family == Surfaces || !ProfilerIds.Is(id, 't')))
        {
            throw new ArgumentException(options.Family == Surfaces
                ? "--id for --family surfaces must be a surface's address, such as 0x1A6085EC260. List them with --element."
                : "--id must name a texture, such as t374. List them with --view textures.");
        }
    }

    public static async Task<ProfilerFindings> ReadAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var surfaces = options.Family == Surfaces;
        var findings = options is { Id: null, Element: null }
            ? surfaces ? await CountSurfacesAsync(session, token) : await ListTexturesAsync(session, options.Family == Shared, token)
            : surfaces ? await ListSurfaceUsesAsync(session, options, token) : await ListTextureUsesAsync(session, options, token);
        if (findings.Rows.Count > 0 || findings.Total > 0)
        {
            return findings;
        }
        if (await GraphicsEvents.WhyMissingAsync(session, "textures and surfaces", token) is { } missing)
        {
            return new() { Rows = [], Unavailable = missing };
        }
        return options is { Id: { } id, Element: null }
            ? throw new ArgumentException(surfaces
                ? $"No recorded surface is {id}. List the surfaces of an element with --family surfaces --element."
                : $"The recording doesn't say which elements use texture {id}. --view textures lists the textures whose elements are known.")
            : new() { Rows = [] };
    }

    private static async Task<ProfilerFindings> ListTexturesAsync(ProfilerSession session, bool sharedOnly, CancellationToken token)
    {
        var textures = await AskAsync(session, "TextureElements", ["--count", "0"], ProfilerAnswersContext.Default.RowsAnswerTextureAnswer, token);
        return new()
        {
            Rows = [.. textures.Rows
                .Where(texture => !sharedOnly || texture.ElementCount > 1)
                .OrderByDescending(texture => texture.AllocationBytes)
                .ThenByDescending(texture => (long?)texture.Width * texture.Height)
                .ThenBy(texture => texture.FirstObservationMs)
                .Select(texture => new TextureRow(Id(texture.TextureGraphicsObjectId, texture.TextureHandle), texture.Width, texture.Height,
                    Format(texture.Format), texture.AllocationBytes, session.ToCapture(texture.FirstObservationMs),
                    session.ToCapture(texture.LastObservationMs), texture.SurfaceCount, texture.ElementCount,
                    [.. (texture.Elements ?? []).OrderByDescending(element => element.Bindings).ThenBy(element => element.ElementObjectId)
                        .Select(element => Element(element.ElementObjectId, element.ElementId, element.ElementType, element.ElementName, element.Bindings))
                        .OfType<ElementReference>().Take(MaximumElements)]))],
            Limitations =
            [
                "The app didn't necessarily have all of them at the same time, so their sum isn't its texture memory.",
                .. MissingMemory(textures.Rows.Select(texture => texture.AllocationBytes)),
            ],
        };
    }

    private static async Task<ProfilerFindings> CountSurfacesAsync(ProfilerSession session, CancellationToken token)
    {
        var surfaces = await AskAsync(session, "ElementSurfaces", ["--count", "0"], ProfilerAnswersContext.Default.RowsAnswerElementSurface, token);
        return new()
        {
            Rows = [.. surfaces.Rows
                .GroupBy(surface => (surface.ElementObjectId, surface.ElementId, surface.Role))
                .Select(own =>
                {
                    var last = own.Last();
                    return new SurfaceCountRow(Element(last.ElementObjectId, last.ElementId, last.ElementType, last.ElementName),
                        last.Role.ToLowerInvariant(), own.Count(), last.SurfaceWidth, last.SurfaceHeight, Format(last.SurfaceFormat),
                        session.ToCapture(own.First().StartMs), session.ToCapture(last.StartMs));
                })
                .OrderByDescending(row => row.Surfaces)
                .ThenBy(row => row.FirstMs)],
            Limitations = ["WinUI usually gives an element a new surface when it has to draw it again. Many surfaces mean that something keeps changing it."],
        };
    }

    private static async Task<ProfilerFindings> ListTextureUsesAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var uses = await AskAsync(session, "ElementTextures", ["--count", "0", .. Selected(options, "--texture")],
            ProfilerAnswersContext.Default.RowsAnswerElementTexture, token);
        return new()
        {
            // The profiler has a row for each time that something was drawn to the surface.
            Rows = [.. uses.Rows.GroupBy(use => (use.BindingSeq, use.TextureGraphicsObjectId, use.TextureHandle)).Select(drawn =>
            {
                var use = drawn.Last();
                return new TextureUseRow(Id(use.TextureGraphicsObjectId, use.TextureHandle), "texture",
                    Element(use.ElementObjectId, use.ElementId, use.ElementType, use.ElementName), use.Role.ToLowerInvariant(),
                    session.ToCapture(use.BindingStartMs), session.ToCapture(use.BindingEndMs), GraphicsEvents.Words(use.BindingEndReason),
                    use.Width, use.Height, Format(use.Format), drawn.Max(row => row.AllocationBytes), Address(use.SurfaceId));
            })],
            Limitations =
            [
                "A texture can hold several elements, so don't add up the memory of these rows.",
                .. MissingMemory(uses.Rows.Select(use => use.AllocationBytes)),
            ],
        };
    }

    private static async Task<ProfilerFindings> ListSurfaceUsesAsync(ProfilerSession session, PerfQueryOptions options, CancellationToken token)
    {
        var uses = await AskAsync(session, "ElementSurfaces",
            ["--offset", Number(options.Offset), "--count", Number(options.Limit), .. Selected(options, "--surface")],
            ProfilerAnswersContext.Default.RowsAnswerElementSurface, token);
        return new()
        {
            Rows = [.. uses.Rows.Select(use => new TextureUseRow(Address(use.SurfaceId), "surface",
                Element(use.ElementObjectId, use.ElementId, use.ElementType, use.ElementName), use.Role.ToLowerInvariant(),
                session.ToCapture(use.StartMs), session.ToCapture(use.EndMs), GraphicsEvents.Words(use.EndReason),
                use.SurfaceWidth, use.SurfaceHeight, Format(use.SurfaceFormat)))],
            Total = uses.Total,
        };
    }

    /// <summary>Limits the answer to one element and to one texture or surface.</summary>
    /// <param name="byAddress">The profiler's option for the address in <c>--id</c>.</param>
    private static List<string> Selected(PerfQueryOptions options, string byAddress)
    {
        List<string> selected = [];
        if (options.Element is { } element)
        {
            selected.AddRange(ProfilerIds.Is(element, 'o') ? ["--object", element[1..]] : ["--element", element]);
        }
        if (options.Id is { } id)
        {
            selected.AddRange(IsAddress(id) ? [byAddress, id] : ["--texture-object", id[1..]]);
        }
        return selected;
    }

    private static Task<RowsAnswer<T>> AskAsync<T>(ProfilerSession session, string view, IEnumerable<string> options,
        JsonTypeInfo<RowsAnswer<T>> type, CancellationToken token) =>
        session.AskAsync("gpu", ["--view", view, .. options], type, null, token);

    private static string[] MissingMemory(IEnumerable<long?> sizes) => sizes.All(size => size is null) ? [NoMemory] : [];

    /// <summary>The element, with the ID that <c>--view objects</c> has for it; null when WinUI didn't tell which one it was.</summary>
    private static ElementReference? Element(long? objectId, string? address, string? type, string? name, int? surfaces = null) =>
        (objectId is { } id ? ObjectsView.Id(id) : address is null ? null : Address(address)) is { } known ? new(known, type, name, surfaces) : null;

    /// <summary>The texture's ID or, when several had the same address and the recording can't tell which one it was, that address.</summary>
    private static string Id(long? texture, string address) => texture is { } id ? "t" + Number(id) : Address(address);

    private static bool IsAddress(string id) => id.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ProfilerIds.ParseAddress(id) is not null;

    private static string Address(string text) => ProfilerIds.ParseAddress(text) is { } address ? ProfilerIds.Address(address) : text;

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Format(int? number)
    {
        const string Prefix = "DXGI_FORMAT_";
        var name = number is { } format ? ((DXGI_FORMAT)format).ToString() : null;
        return name?.StartsWith(Prefix, StringComparison.Ordinal) == true ? name[Prefix.Length..] : name;
    }
}
