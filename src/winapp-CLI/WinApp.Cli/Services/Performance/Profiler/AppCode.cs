// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Services.Performance.Profiler;

/// <summary>Tells the app's own functions from those of Windows, WinUI and .NET, also when those came with the app.</summary>
internal sealed class AppCode
{
    // Files of .NET, the Windows App SDK and the C++ runtime that a self-contained app has next to its own.
    private static readonly HashSet<string> FrameworkFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "mscorlib", "netstandard", "WindowsBase", "coreclr", "clrjit", "clrgc", "clrgcexp", "clretwrc", "hostfxr", "hostpolicy",
        "mscordaccore", "mscordbi", "mscorrc", "msquic", "CoreMessagingXP", "D3DCompiler_47", "dcompi", "DirectML", "DWriteCore", "dwmcorei",
        "marshal", "MRM", "onnxruntime", "onnxruntime_providers_shared", "PushNotificationsLongRunningTask.ProxyStub", "ucrtbase",
        "WebView2Loader", "WinUIEdit", "wuceffectsi",
    };

    private static readonly string[] FrameworkPrefixes =
        ["System.", "Microsoft.", "Windows.", "WinRT.", "api-ms-win-", "concrt140", "msvcp140", "vccorlib140", "vcruntime140"];

    // What the XAML compiler, C#/WinRT, C++/WinRT and the C++ runtime add to an app.
    private static readonly string[] GeneratedParts =
    [
        "XamlTypeInfo", "XamlMetaDataProvider", ".InitializeComponent", "::InitializeComponent", ".GetBindingConnector", "::GetBindingConnector",
        "_Bindings.", "_Bindings::", "VtableClasses.", "GenericHelpers.",
    ];

    private static readonly string[] GeneratedPrefixes =
        ["ABI.", "WinRT.", "winrt::impl::", "winrt::Microsoft::", "winrt::Windows::", "winrt::hstring", "winrt::com_ptr", "std::", "invoke_main"];

    private readonly string? _name;
    private readonly string? _folder;
    // The exe of a C# app only starts .NET. The app's code is in the DLL of the same name.
    private readonly bool _isHost;
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);

    internal AppCode(string? processName, IReadOnlyCollection<CpuModule> modules, IEnumerable<string> dlls)
    {
        Executable = modules.FirstOrDefault(module => processName is null
            ? module.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !module.Name.Equals("ntoskrnl.exe", StringComparison.OrdinalIgnoreCase)
            : module.Name.Equals(processName + ".exe", StringComparison.OrdinalIgnoreCase))?.FilePath;
        _name = processName ?? Path.GetFileNameWithoutExtension(Executable);
        _folder = InstallFolder(Path.GetDirectoryName(Executable));
        foreach (var path in modules.Select(module => module.FilePath).OfType<string>().Concat(dlls))
        {
            _paths[Path.GetFileName(path)] = path;
        }
        _isHost = _paths.ContainsKey(_name + ".dll");
    }

    /// <summary>The app's exe file, when the recording has its path.</summary>
    public string? Executable { get; }

    public bool HasSamples { get; private init; }

    /// <summary>Whether the symbol file of a C++ app is still where the build put it. C# code doesn't need one.</summary>
    public bool HasSymbolFile => !_isHost &&
        ProfilerSymbols.BuildFolders(Executable).Any(folder => File.Exists(Path.Join(folder, _name + ".pdb")));

    public static async Task<AppCode> ReadAsync(ProfilerSession session, CancellationToken token)
    {
        var cpu = session.AskOptionalAsync("cpu", ["--top", "1"], ProfilerAnswersContext.Default.CpuAnswer, "modules", token);
        var dlls = session.AskAsync("dlls", ["--count", "0"], ProfilerAnswersContext.Default.DllsAnswer, "dlls", token);
        await Task.WhenAll(cpu, dlls);
        return new(session.Info.ProcessName, (await cpu)?.Modules ?? [], (await dlls).Dlls.Select(dll => dll.Path))
        {
            HasSamples = (await cpu)?.Sampling.Samples > 0,
        };
    }

    /// <summary>
    /// The app's own functions, without <c>Main</c> and others that ran around the whole time. When none has a name, its files
    /// without names, so that the user sees which symbol files are missing.
    /// </summary>
    public IEnumerable<SampledFunction> Own(IEnumerable<SampledFunction> functions)
    {
        var own = functions.Where(function => IsOwn(function.Module)).ToList();
        var named = own.Where(function => function.Enclosing != true && IsOwnFunction(function.Module, function.Function)).ToList();
        return named.Count > 0 ? named : own.Where(function => function.Function is null);
    }

    /// <summary>Whether it is code that someone wrote for this app, and not only where the app starts.</summary>
    internal bool IsOwnFunction(string module, string? function) =>
        function is not null && IsOwn(module) && !IsGenerated(function) && !IsEntryPoint(function);

    private static bool IsEntryPoint(string function) => function[(function.LastIndexOfAny(['.', ':']) + 1)..] is
        "Main" or "<Main>" or "<Main>$" or "main" or "wmain" or "WinMain" or "wWinMain";

    internal static bool IsGenerated(string function)
    {
        // A C++ lambda's name starts with its function, as in `Prices::Load'::`2'::<lambda_1>::operator().
        var name = function.TrimStart('`');
        return GeneratedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ||
            GeneratedParts.Any(part => name.Contains(part, StringComparison.Ordinal)) ||
            IsCppRuntime(name);
    }

    /// <summary>Whether it's one of the global functions that the C++ runtime's headers and libraries put into an app.</summary>
    private static bool IsCppRuntime(string function) => !function.Contains('.') && !function.Contains("::", StringComparison.Ordinal) &&
        (function.StartsWith('_') || function.EndsWith("CRTStartup", StringComparison.Ordinal) ||
            function.Contains("printf", StringComparison.Ordinal) || function.Contains("scanf", StringComparison.Ordinal) ||
            function.StartsWith("operator new", StringComparison.Ordinal) || function.StartsWith("operator delete", StringComparison.Ordinal));

    internal bool IsOwn(string module)
    {
        var name = Path.GetFileNameWithoutExtension(module);
        if (_name is not null && name.Equals(_name, StringComparison.OrdinalIgnoreCase))
        {
            return !_isHost || !module.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }
        // An app called Microsoft.Tool has its own Microsoft.Tool.Core.dll.
        if (_name is not null && name.StartsWith(_name + ".", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (module == ProfilerSymbols.UnknownModule || module.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (FrameworkFiles.Contains(name) || FrameworkPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        // The recording has no path for a DLL inside a single-file app, nor for one of Windows that has no CPU samples.
        return _paths.TryGetValue(module, out var path)
            ? _folder is not null && path.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            : !File.Exists(Path.Join(Environment.SystemDirectory, module));
    }

    /// <summary>The folder of the whole app. An installed package can have its exe in a folder inside it.</summary>
    private static string? InstallFolder(string? folder)
    {
        for (var parent = folder; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (Path.GetFileName(Path.GetDirectoryName(parent)) is { } above && above.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                return parent;
            }
        }
        return folder;
    }
}