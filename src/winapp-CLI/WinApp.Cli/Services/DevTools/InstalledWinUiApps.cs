// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Xml;
using WinApp.Cli.Helpers;
using Windows.Management.Deployment;

namespace WinApp.Cli.Services.DevTools;

/// <summary>Finds the packaged WinUI 3 apps that the current user can start from the Start menu.</summary>
internal static class InstalledWinUiApps
{
    /// <summary>
    /// An installed package. <paramref name="ExternalFolder"/> holds the app's files when they are outside the package.
    /// Reading the Start menu entries is slow, so only packages that use WinUI 3 are asked for them.
    /// </summary>
    internal sealed record InstalledPackage(
        string FullName, string Version, string Folder, string? ExternalFolder, Func<IReadOnlyList<StartMenuEntry>> ReadStartMenuEntries);

    internal sealed record StartMenuEntry(string Aumid, string Name);

    internal static DevToolsInstalledPayload Find(IEnumerable<InstalledPackage>? packages = null)
    {
        var apps = new List<DevToolsInstalledApp>();
        var skipped = new List<DevToolsSkippedPackage>();
        foreach (var package in packages ?? PackagesOfCurrentUser())
        {
            try
            {
                var winUiApplications = WinUiApplicationIds(package);
                if (winUiApplications.Count > 0)
                {
                    apps.AddRange(package.ReadStartMenuEntries()
                        .Where(entry => winUiApplications.Contains(entry.Aumid[(entry.Aumid.IndexOf('!') + 1)..]))
                        .Select(entry => new DevToolsInstalledApp(entry.Aumid, entry.Name, package.Version, package.FullName)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or COMException
                or ArgumentException or InvalidOperationException)
            {
                skipped.Add(new(package.FullName,
                    ex is XmlException ? $"Its AppxManifest.xml is not valid XML. {ex.Message}" : CliErrorText.Of(ex)));
            }
        }
        return new(
            [.. apps.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase).ThenBy(app => app.Aumid, StringComparer.OrdinalIgnoreCase)],
            [.. skipped.OrderBy(package => package.PackageFullName, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>An app gets WinUI 3 from the Windows App SDK's runtime package, which its manifest names, or brings its own copy.</summary>
    private static HashSet<string> WinUiApplicationIds(InstalledPackage package)
    {
        var ns = AppxManifestDocument.DefaultNs;
        var manifest = AppxManifestDocument.Load(Path.Combine(package.Folder, "AppxManifest.xml"));
        var usesRuntimePackage = manifest.GetDependenciesElement()?.Elements(ns + "PackageDependency").Any(dependency =>
            dependency.Attribute("Name")?.Value.StartsWith("Microsoft.WindowsAppRuntime.", StringComparison.OrdinalIgnoreCase) == true) == true;
        return (manifest.Document.Root?.Element(ns + "Applications")?.Elements(ns + "Application") ?? [])
            .Where(application => usesRuntimePackage || BringsWinUi(package, application.Attribute("Executable")?.Value))
            .Select(application => application.Attribute("Id")?.Value ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool BringsWinUi(InstalledPackage package, string? executable)
    {
        if (string.IsNullOrEmpty(executable))
        {
            return false;
        }
        var subfolder = Path.GetDirectoryName(executable) ?? string.Empty;
        string?[] roots = [package.Folder, package.ExternalFolder];
        return roots.OfType<string>().Where(root => root.Length > 0)
            .SelectMany(root => new[] { root, Path.Combine(root, subfolder) })
            .Any(folder => File.Exists(Path.Combine(folder, "Microsoft.UI.Xaml.dll")) &&
                DevToolsAttachTarget.WindowsAppSdkModules.Any(module => File.Exists(Path.Combine(folder, module))));
    }

    // An empty user ID means the current user, which needs no administrator rights.
    private static List<InstalledPackage> PackagesOfCurrentUser() =>
        [.. new PackageManager().FindPackagesForUserWithPackageTypes(string.Empty, PackageTypes.Main).Select(package =>
        {
            var version = package.Id.Version;
            return new InstalledPackage(
                package.Id.FullName, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}",
                package.InstalledPath, package.EffectiveExternalPath,
                () => [.. package.GetAppListEntries().Select(entry => new StartMenuEntry(
                    entry.AppUserModelId, entry.DisplayInfo.DisplayName is { Length: > 0 } name ? name : package.Id.Name))]);
        })];
}
