// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.Diagnostics.Etw;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

/// <summary>A DLL that a process in a trace loaded.</summary>
/// <param name="Path">Its path as the kernel writes it, for example <c>\Device\HarddiskVolume3\App\Some.dll</c>.</param>
/// <param name="TimeDateStamp">0 when the trace doesn't have it, as for DLLs loaded before the recording began.</param>
internal sealed record PerfTraceModule(string Path, ulong BaseAddress, uint Size, uint CheckSum, uint TimeDateStamp)
{
    public string? FileVersion { get; init; }
    public string? ProductVersion { get; init; }
}

/// <summary>A process in a trace. When Windows used its ID again for another process, that one has an entry of its own.</summary>
internal sealed class PerfTraceProcess(int pid)
{
    public int Pid { get; } = pid;
    /// <summary>The name of its .exe file, or null when the trace doesn't have it.</summary>
    public string? Name { get; set; }
    /// <summary>When it started, or null when it was already running or the trace has no process starts.</summary>
    public long? StartQpc { get; set; }
    public long? EndQpc { get; set; }
    /// <summary>
    /// Its events of WinUI, or of the XAML in Windows, that winapp reads. 0 when all of them are from before
    /// <see cref="PerfTrace.CompleteFromQpc"/>.
    /// </summary>
    public long Events { get; set; }
    public long LastEventQpc { get; set; }
    /// <summary>The Microsoft.UI.Xaml.dll it loaded. WinUI 2 has a DLL of this name too, next to Windows.UI.Xaml.dll.</summary>
    public PerfTraceModule? XamlModule { get; set; }
    public bool LoadedWindowsXaml { get; set; }
    public bool Is32Bit { get; set; }
}

/// <summary>What an ETL file says about its recording and the processes in it.</summary>
internal sealed class PerfTrace
{
    public required long Frequency { get; init; }
    /// <summary>When the recording began.</summary>
    public required long StartQpc { get; init; }
    public required DateTime StartUtc { get; init; }
    public required long EndQpc { get; init; }
    /// <summary>False when the recorder never finished the file.</summary>
    public required bool Finished { get; init; }
    /// <summary>
    /// From when on the file has all events of WinUI, if the recorder kept only the newest ones. Some older events can still
    /// be there. Null when it kept them all.
    /// </summary>
    public required long? CompleteFromQpc { get; init; }
    /// <summary>The same for CPU samples and context switches, which a recorder keeps apart from other events.</summary>
    public required long? CpuCompleteFromQpc { get; init; }
    public required uint EventsLost { get; init; }
    public required uint BuffersLost { get; init; }
    public required string WindowsVersion { get; init; }
    public required string? SessionName { get; init; }
    /// <summary>The sources of <see cref="PerfProviders.All"/> with events that winapp reads, of any process.</summary>
    public required IReadOnlySet<Guid> Sources { get; init; }
    public required bool HasProcessEvents { get; init; }
    public required bool HasCpuStacks { get; init; }
    public required bool HasContextSwitches { get; init; }
    /// <summary>The first CPU sample or context switch, or null when there are none. Windows records them without a pause.</summary>
    public required long? FirstCpuQpc { get; init; }
    /// <summary>Whether it has the DLLs that were loaded meanwhile, and not only the ones that were there before.</summary>
    public required bool HasDllLoads { get; init; }
    public required IReadOnlyList<PerfTraceProcess> Processes { get; init; }
    /// <summary>The drives of the PC that recorded the trace, by their kernel names. Empty when the trace doesn't have them.</summary>
    public required IReadOnlyDictionary<string, string> Drives { get; init; }

    public DateTime ToUtc(long qpc) =>
        StartUtc + TimeSpan.FromTicks((long)((Int128)(qpc - StartQpc) * TimeSpan.TicksPerSecond / Frequency));
}

/// <summary>
/// Reads what an ETL file from any recorder contains, in one pass and without keeping its events.
/// </summary>
internal static unsafe class PerfTraceFile
{
    // Windows' own event classes. The first three and the image identities aren't recorded events: a recorder writes
    // them at the start of the file, or when it merges the files of its sessions.
    private static readonly Guid Header = new("68fdd900-4a3e-11d1-84f4-0000f80464e3");
    private static readonly Guid SystemConfiguration = new("9b79ee91-b5fd-41c0-a243-4248e266e9d0");
    private static readonly Guid EventMetadata = new("bbccf6c1-6cd1-48c4-80ff-839482e37671");
    private static readonly Guid ImageIdentity = new("b3e675d7-2554-4f18-830b-2762732560de");
    private static readonly Guid Process = new("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
    private static readonly Guid Thread = new("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
    private static readonly Guid Image = new("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");
    private static readonly Guid CpuSample = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");
    private static readonly Guid Stack = new("def2fe46-7bd6-4b80-bd94-f57fe20d0ce3");

    private const string XamlFileName = "Microsoft.UI.Xaml.dll";
    private const ushort Header32Bit = 0x20, HeaderProcessorIndex = 0x200;

    /// <param name="progress">Gets the percentage of the file that was read.</param>
    public static PerfTrace Read(string path, Action<int>? progress, CancellationToken token)
    {
        var reading = new Reading(progress, token);
        var root = GCHandle.Alloc(reading);
        try
        {
            fixed (char* fileName = path)
            {
                var file = new EVENT_TRACE_LOGFILEW
                {
                    LogFileName = fileName,
                    Context = (void*)GCHandle.ToIntPtr(root),
                    BufferCallback = &OnBuffer,
                };
                file.Anonymous1.ProcessTraceMode = 0x10000000 | 0x1000;
                file.Anonymous2.EventRecordCallback = &OnEvent;
                var trace = PInvoke.OpenTrace(&file);
                if (trace.Value == ulong.MaxValue)
                {
                    throw Unreadable(path, Marshal.GetLastPInvokeError());
                }
                uint result;
                try
                {
                    if ((file.LogfileHeader.ReservedFlags & 3) != 1 || file.LogfileHeader.PerfFreq <= 0)
                    {
                        throw new InvalidDataException(
                            "The trace was recorded with another clock than the performance counter (QPC), so its times can't be compared " +
                            "with WinUI's. Record it again with QPC: wpr uses it, logman does with -ct perf.");
                    }
                    result = (uint)PInvoke.ProcessTrace(&trace, 1, null, null);
                }
                finally
                {
                    PrivateEtwSession.Check(PInvoke.CloseTrace(trace), "CloseTrace");
                }
                if (reading.Failure is { } failure)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
                token.ThrowIfCancellationRequested();
                return result == 0 ? reading.Finish(file.LogfileHeader) : throw Unreadable(path, (int)result);
            }
        }
        finally
        {
            root.Free();
        }
    }

    private static InvalidDataException Unreadable(string path, int error) =>
        new($"Windows can't read '{path}' as an event trace (.etl file): {new Win32Exception(error).Message}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnBuffer(EVENT_TRACE_LOGFILEW* file)
    {
        var reading = (Reading)GCHandle.FromIntPtr((nint)file->Context).Target!;
        return reading.Continue(file->BuffersRead, file->LogfileHeader.BuffersWritten) ? 1u : 0u;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEvent(EVENT_RECORD* record) =>
        ((Reading)GCHandle.FromIntPtr((nint)record->UserContext).Target!).Accept(record);

    private sealed class Reading(Action<int>? progress, CancellationToken token)
    {
        // The IDs of the events that winapp reads of each source, or null for all, and whether they are WinUI's.
        private readonly Dictionary<Guid, (ushort[]? Ids, bool WinUI)> _sources = PerfProviders.All.ToDictionary(source => source.Id,
            source => (source.EventIds, source.Id != PerfProviders.Clr && source.Id != PerfProviders.DirectComposition &&
                PerfProviders.Analyzed.Contains(source)));
        private readonly HashSet<Guid> _found = [];
        private readonly List<PerfTraceProcess> _processes = [];
        // The process that has an ID at the moment, because Windows uses the ID of a closed process again.
        private readonly Dictionary<uint, PerfTraceProcess> _current = [];
        private readonly Dictionary<string, string> _drives = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(uint Pid, ulong Base, uint Size, uint TimeDateStamp)> _imageIdentities = [];
        private readonly Dictionary<(uint Size, uint TimeDateStamp), (string File, string Product)> _versions = [];
        // The oldest event of each processor.
        private readonly Dictionary<int, long> _oldestWinUI = [];
        private readonly Dictionary<int, long> _oldestCpu = [];
        // For each session in the file, when the last event of each processor that a newer one replaced happened.
        private readonly List<long[]> _replaced = [];
        private long? _headerQpc;
        private long? _firstEventQpc;
        private long _lastEventQpc;
        private string? _sessionName;
        private bool _processEvents;
        private bool _cpuSamples;
        private bool _stacks;
        private bool _contextSwitches;
        private bool _dllLoads;
        private int _percent;

        public Exception? Failure { get; private set; }

        public bool Continue(uint buffersRead, uint buffers)
        {
            try
            {
                var percent = buffers == 0 ? 0 : (int)Math.Min(100, 100L * buffersRead / buffers);
                if (percent > _percent)
                {
                    _percent = percent;
                    progress?.Invoke(percent);
                }
            }
            catch (Exception ex)
            {
                Failure ??= ex;
            }
            return Failure is null && !token.IsCancellationRequested;
        }

        public void Accept(EVENT_RECORD* record)
        {
            if (Failure is not null)
            {
                return;
            }
            try
            {
                Read(record);
            }
            catch (Exception ex)
            {
                // Exceptions must never unwind across the unmanaged ProcessTrace callback.
                Failure = ex;
            }
        }

        private void Read(EVENT_RECORD* record)
        {
            var header = &record->EventHeader;
            var provider = header->ProviderId;
            var opcode = header->EventDescriptor.Opcode;
            var data = new Payload(record);
            if (_sources.TryGetValue(provider, out var source))
            {
                if (source.Ids is null || source.Ids.Contains(header->EventDescriptor.Id))
                {
                    _found.Add(provider);
                    if (source.WinUI)
                    {
                        var process = Current(header->ProcessId);
                        process.Events++;
                        process.LastEventQpc = header->TimeStamp;
                        process.Is32Bit = (header->Flags & Header32Bit) != 0;
                        _oldestWinUI.TryAdd(Processor(record), header->TimeStamp);
                    }
                }
            }
            else if (provider == Thread)
            {
                if (opcode == 36)
                {
                    _contextSwitches = true;
                    _oldestCpu.TryAdd(Processor(record), header->TimeStamp);
                }
            }
            else if (provider == CpuSample)
            {
                if (opcode == 46)
                {
                    _cpuSamples = true;
                    _oldestCpu.TryAdd(Processor(record), header->TimeStamp);
                }
            }
            else if (provider == Stack)
            {
                _stacks = true;
            }
            else if (provider == Process)
            {
                ReadProcess(data, opcode, header->EventDescriptor.Version, header->TimeStamp);
            }
            else if (provider == Image)
            {
                _dllLoads |= opcode == 10;
                if (opcode is 3 or 4 or 10 && header->EventDescriptor.Version >= 2)
                {
                    ReadImage(data);
                }
            }
            else if (provider == Header)
            {
                if (opcode == 0 && _headerQpc is null)
                {
                    _headerQpc = header->TimeStamp;
                    _sessionName = data.Text(data.Pointer == 8 ? 280 : 272);
                }
                else if (opcode == 82)
                {
                    ReadReplaced(data);
                }
                return;
            }
            else if (provider == ImageIdentity)
            {
                ReadImageIdentity(data, opcode);
                return;
            }
            else if (provider == SystemConfiguration)
            {
                // Only drive letters, so that a trace from someone else can't make winapp open a file on a server.
                if (opcode == 35 && data.Text(0) is { } device && data.Text((device.Length + 1) * sizeof(char)) is [_, ':', '\\', ..] drive)
                {
                    _drives[device] = drive;
                }
                return;
            }
            else if (provider == EventMetadata)
            {
                return;
            }
            _firstEventQpc ??= header->TimeStamp;
            _lastEventQpc = Math.Max(_lastEventQpc, header->TimeStamp);
        }

        private static int Processor(EVENT_RECORD* record) => (record->EventHeader.Flags & HeaderProcessorIndex) != 0
            ? record->BufferContext.Anonymous.ProcessorIndex
            : record->BufferContext.Anonymous.Anonymous.ProcessorNumber;

        private PerfTraceProcess Current(uint pid)
        {
            if (!_current.TryGetValue(pid, out var process))
            {
                _current.Add(pid, process = Add(pid));
            }
            return process;
        }

        private PerfTraceProcess Add(uint pid)
        {
            var process = new PerfTraceProcess((int)pid);
            _processes.Add(process);
            return process;
        }

        /// <summary>Process_TypeGroup1: a start, an end, or a process that ran when the recording began or ended.</summary>
        private void ReadProcess(Payload data, byte opcode, byte version, long qpc)
        {
            const byte Start = 1, End = 2, RunningAtEnd = 4;
            if (opcode is < Start or > RunningAtEnd || version == 0 || data.UInt32(data.Pointer) is not { } pid)
            {
                return;
            }
            _processEvents = true;
            var process = opcode == Start ? _current[pid] = Add(pid) : Current(pid);
            process.Name ??= ProcessName(data, version);
            if (opcode == Start)
            {
                process.StartQpc = qpc;
            }
            else if (opcode == End)
            {
                process.EndQpc = qpc;
                _current.Remove(pid);
            }
        }

        private static string? ProcessName(Payload data, byte version)
        {
            // Pointers in front of the user's security ID, which has a variable size: 4 bytes when there is none, or two
            // pointers and the ID itself.
            var user = version switch
            {
                >= 4 => 28 + 2 * (data.Pointer - 4),
                3 => 24 + 2 * (data.Pointer - 4),
                _ => 20 + (data.Pointer - 4),
            };
            if (data.UInt32(user) is not { } token)
            {
                return null;
            }
            var size = token == 0 ? 4 : data.Byte(user + 2 * data.Pointer + 1) is { } parts ? 2 * data.Pointer + 8 + 4 * parts : 0;
            // A trace from someone else can have any text as the name.
            return size != 0 && data.AnsiText(user + size) is { } name ? TerminalText.Sanitize(name) : null;
        }

        /// <summary>Image_Load: a DLL that was loaded, or was there when the recording began or ended.</summary>
        private void ReadImage(Payload data)
        {
            var wide = data.Pointer == 8;
            var name = wide ? 56 : 44;
            var windowsXaml = data.EndsWith(name, @"\Windows.UI.Xaml.dll");
            if (!windowsXaml && !data.EndsWith(name, @"\" + XamlFileName))
            {
                return;
            }
            var id = 2 * data.Pointer;
            if (data.UInt32(id) is not { } pid)
            {
                return;
            }
            var process = Current(pid);
            if (windowsXaml)
            {
                process.LoadedWindowsXaml = true;
                return;
            }
            var module = new PerfTraceModule(data.Text(name)!, data.Address(0) ?? 0, data.UInt32(data.Pointer) ?? 0,
                data.UInt32(id + 4) ?? 0, data.UInt32(id + 8) ?? 0);
            // Only the event of a load has the time stamp.
            if (process.XamlModule is null || module.TimeDateStamp != 0)
            {
                process.XamlModule = module;
            }
        }

        /// <summary>
        /// What Windows adds to a recording that was kept in memory, once for each session: the number of processors in the
        /// first 8 bytes, then for each one the time of its last event that a newer one replaced, or 0.
        /// </summary>
        private void ReadReplaced(Payload data)
        {
            List<long> times = [];
            while (data.Int64(8 + 8 * times.Count) is { } time)
            {
                times.Add(time);
            }
            if (times.Count > 0)
            {
                _replaced.Add([.. times]);
            }
        }

        /// <summary>What a recorder that merges files adds about each DLL: its time stamp and its version.</summary>
        private void ReadImageIdentity(Payload data, byte opcode)
        {
            if (opcode == 0)
            {
                var id = 2 * data.Pointer;
                if (string.Equals(data.Text(id + 8), XamlFileName, StringComparison.OrdinalIgnoreCase))
                {
                    _imageIdentities.Add((data.UInt32(id) ?? 0, data.Address(0) ?? 0, data.UInt32(data.Pointer) ?? 0, data.UInt32(id + 4) ?? 0));
                }
            }
            else if (opcode == 64 && data.Text(8) is { } file && file.Equals(XamlFileName, StringComparison.OrdinalIgnoreCase))
            {
                // Original name, description, file version, file version as a number, language, product, company, product version.
                var texts = new string[8];
                var offset = 8;
                for (var i = 0; i < texts.Length; i++)
                {
                    if (data.Text(offset) is not { } text)
                    {
                        return;
                    }
                    texts[i] = text;
                    offset += (text.Length + 1) * sizeof(char);
                }
                _versions[(data.UInt32(0) ?? 0, data.UInt32(4) ?? 0)] = (texts[2], texts[7]);
            }
        }

        public PerfTrace Finish(in TRACE_LOGFILE_HEADER header)
        {
            if (_headerQpc is not { } start)
            {
                throw new InvalidDataException("The trace doesn't say when it was started, so its times can't be used.");
            }
            // Context switches and CPU samples never pause, so the first and the last one mark the part that was kept. Without
            // them an app that did nothing looks the same as missing events, and the times in the header count.
            var continuous = _oldestCpu.Count > 0;
            var last = Math.Max(_lastEventQpc, start);
            var finished = header.EndTime > 0;
            if (finished && !continuous)
            {
                last = Math.Max(last, start + (long)((Int128)(header.EndTime - header.StartTime) * header.PerfFreq / TimeSpan.TicksPerSecond));
            }
            var completeFrom = CompleteFrom(_oldestWinUI, header.PerfFreq);
            var cpuCompleteFrom = CompleteFrom(_oldestCpu, header.PerfFreq);
            long? firstCpu = continuous ? _oldestCpu.Values.Min() : null;
            // Files of a fixed size, and those of older Windows versions, don't say what was replaced. A recorder that only took
            // a while to start begins within seconds.
            if (_replaced.Count == 0 && continuous && _firstEventQpc is { } first && first - start > 10 * header.PerfFreq)
            {
                (completeFrom, cpuCompleteFrom) = (first, firstCpu);
            }
            foreach (var process in _processes)
            {
                process.XamlModule = process.XamlModule is { } module ? WithVersion(process, module) : null;
                if (process.LastEventQpc < completeFrom)
                {
                    process.Events = 0;
                }
            }
            var version = header.Anonymous1.VersionDetail;
            return new()
            {
                Frequency = header.PerfFreq,
                StartQpc = start,
                StartUtc = DateTime.FromFileTimeUtc(header.StartTime),
                EndQpc = last,
                Finished = finished,
                CompleteFromQpc = completeFrom,
                CpuCompleteFromQpc = cpuCompleteFrom,
                EventsLost = header.Anonymous2.Anonymous.EventsLost,
                BuffersLost = header.BuffersLost,
                WindowsVersion = $"Microsoft Windows NT {version.MajorVersion}.{version.MinorVersion}.{header.ProviderVersion}.0",
                SessionName = _sessionName,
                Sources = _found,
                HasProcessEvents = _processEvents,
                HasCpuStacks = _cpuSamples && _stacks,
                HasContextSwitches = _contextSwitches,
                FirstCpuQpc = firstCpu,
                HasDllLoads = _dllLoads,
                Processes = _processes,
                Drives = _drives,
            };
        }

        /// <summary>
        /// From when on the file has all events of a kind, or null when none of them was replaced. The file has such times for
        /// each of its sessions, without saying for which one. A session that has an older event than they allow is another one.
        /// </summary>
        /// <param name="oldest">The oldest event of the kind on each processor.</param>
        private long? CompleteFrom(Dictionary<int, long> oldest, long frequency)
        {
            if (oldest.Count == 0)
            {
                return null;
            }
            var from = _replaced
                .Where(times => oldest.All(first => first.Key >= times.Length || first.Value >= times[first.Key] - frequency / 100))
                .Select(times => times.Max()).DefaultIfEmpty().Max();
            return from > 0 ? from : null;
        }

        private PerfTraceModule WithVersion(PerfTraceProcess process, PerfTraceModule module)
        {
            foreach (var identity in _imageIdentities)
            {
                if (identity.Pid == process.Pid && identity.Base == module.BaseAddress && identity.Size == module.Size &&
                    _versions.TryGetValue((identity.Size, identity.TimeDateStamp), out var version))
                {
                    return module with { TimeDateStamp = identity.TimeDateStamp, FileVersion = version.File, ProductVersion = version.Product };
                }
            }
            return module;
        }
    }

    /// <summary>Reads fields of an event of Windows' own classes. A field outside the event is null.</summary>
    private readonly ref struct Payload(EVENT_RECORD* record)
    {
        private readonly ReadOnlySpan<byte> _bytes = new(record->UserData, record->UserDataLength);

        /// <summary>The size of a pointer in the event.</summary>
        public int Pointer { get; } = (record->EventHeader.Flags & Header32Bit) != 0 ? 4 : 8;

        public byte? Byte(int offset) => offset < _bytes.Length ? _bytes[offset] : null;

        public uint? UInt32(int offset) => offset + sizeof(uint) <= _bytes.Length ? MemoryMarshal.Read<uint>(_bytes[offset..]) : null;

        public long? Int64(int offset) => offset + sizeof(long) <= _bytes.Length ? MemoryMarshal.Read<long>(_bytes[offset..]) : null;

        public ulong? Address(int offset) => offset + Pointer > _bytes.Length ? null :
            Pointer == 8 ? MemoryMarshal.Read<ulong>(_bytes[offset..]) : MemoryMarshal.Read<uint>(_bytes[offset..]);

        /// <summary>UTF-16 text up to its terminating zero.</summary>
        public string? Text(int offset) => Characters(offset) is { Length: > 0 } text && text.IndexOf('\0') is >= 0 and var end
            ? new(text[..end]) : null;

        public string? AnsiText(int offset)
        {
            if (offset >= _bytes.Length || _bytes[offset..].IndexOf((byte)0) is not (>= 0 and var length))
            {
                return null;
            }
            fixed (byte* text = _bytes[offset..])
            {
                return length == 0 ? null : Marshal.PtrToStringAnsi((nint)text, length);
            }
        }

        /// <summary>Whether the UTF-16 text that fills the rest of the event ends with <paramref name="end"/>.</summary>
        public bool EndsWith(int offset, string end) =>
            Characters(offset).TrimEnd('\0').EndsWith(end, StringComparison.OrdinalIgnoreCase);

        private ReadOnlySpan<char> Characters(int offset) =>
            offset < _bytes.Length ? MemoryMarshal.Cast<byte, char>(_bytes[offset..]) : default;
    }
}
