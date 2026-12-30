// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

extern alias winappcli;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using WinApp.Cli.Services.Performance;
using EventDataDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DATA_DESCRIPTOR;
using EventDescriptor = winappcli::Windows.Win32.System.Diagnostics.Etw.EVENT_DESCRIPTOR;
using Native = winappcli::Windows.Win32.PInvoke;

namespace WinApp.Cli.Tests;

/// <summary>
/// Writes a small .etl file like the ones of other recorders. Windows records events that this process sends, and then each of
/// them gets the source, process ID, and time that the test chose.
/// </summary>
internal sealed unsafe class TestTrace
{
    private static readonly Guid Process = new("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
    private static readonly Guid Thread = new("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
    private static readonly Guid Image = new("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");
    private static readonly Guid ImageIdentity = new("b3e675d7-2554-4f18-830b-2762732560de");
    private static readonly Guid FileHeader = new("68fdd900-4a3e-11d1-84f4-0000f80464e3");

    // The first event of a file follows the 72 bytes about its buffer: 32 bytes of its own, then TRACE_LOGFILE_HEADER.
    private const int StartQpc = 72 + 16, EventsLost = 72 + 32 + 48, Clock = 72 + 32 + 272;

    private readonly List<(Guid Source, ushort Id, byte Opcode, byte Version, int Pid, double Ms, byte[] Data)> _events = [];

    /// <summary>A process that starts.</summary>
    public TestTrace Start(int pid, string name, double ms) => AddProcess(1, pid, name, ms);

    /// <summary>A process that ran when the recording began.</summary>
    public TestTrace Running(int pid, string name) => AddProcess(3, pid, name, 0);

    public TestTrace End(int pid, string name, double ms) => AddProcess(2, pid, name, ms);

    public TestTrace Frame(int pid, double fromMs, double toMs) =>
        Add(PerfProviders.Xaml, 63, 1, 0, pid, fromMs, []).Add(PerfProviders.Xaml, 65, 2, 0, pid, toMs, []);

    public TestTrace ContextSwitch(double ms) => Add(Thread, 0, 36, 4, 0, ms, new byte[24]);

    /// <summary>A DLL that a process loads, and what a recorder adds about its version at the end.</summary>
    public TestTrace Load(int pid, string path, string? version, double ms)
    {
        const uint Size = 0x1000, Stamp = 77;
        var image = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(8), Size);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(16), pid);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(24), Stamp);
        Add(Image, 0, 10, 3, pid, ms, [.. image, .. Text(path)]);
        if (version is not null)
        {
            var identity = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(identity.AsSpan(8), Size);
            BinaryPrimitives.WriteInt32LittleEndian(identity.AsSpan(16), pid);
            BinaryPrimitives.WriteUInt32LittleEndian(identity.AsSpan(20), Stamp);
            var file = Path.GetFileName(path);
            Add(ImageIdentity, 0, 0, 2, pid, ms, [.. identity, .. Text(file)]);
            var number = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(number, Size);
            BinaryPrimitives.WriteUInt32LittleEndian(number.AsSpan(4), Stamp);
            string[] texts = [file, "WinUI", $"{version} (a build)", version, "en-US", "WinUI", "Microsoft", version];
            Add(ImageIdentity, 0, 64, 0, pid, ms, [.. number, .. texts.SelectMany(Text)]);
        }
        return this;
    }

    /// <summary>
    /// What Windows adds for each session of a recording that was kept in memory: when the last event of each processor that a
    /// newer one replaced happened, or 0.
    /// </summary>
    /// <param name="ms">For all processors of this PC, because the test's events can be from any of them.</param>
    /// <param name="otherMs">For one more processor.</param>
    public TestTrace Replaced(double ms, double otherMs = 0)
    {
        double[] times = [.. Enumerable.Repeat(ms, Environment.ProcessorCount), otherMs];
        return Add(FileHeader, 0, 82, 2, 0, 0, [.. BitConverter.GetBytes((long)times.Length), .. times.SelectMany(time => BitConverter.GetBytes(Ticks(time)))]);
    }

    /// <param name="clock">1 is QPC, 2 the system time, 3 the CPU cycle counter.</param>
    public FileInfo Write(DirectoryInfo directory, string name = "app.etl", string session = "WPR_initiated_test", byte clock = 1, uint eventsLost = 0)
    {
        var work = directory.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var sender = Guid.NewGuid();
        Record(Path.Join(work.FullName, "trace.etl"), $"{session}_{sender:N}", sender);
        var recorded = work.GetFiles("trace.etl*").Single();
        var bytes = File.ReadAllBytes(recorded.FullName);
        var start = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(StartQpc));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(EventsLost), eventsLost);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(Clock), clock);
        var found = 0;
        for (var at = 72; at + 80 <= bytes.Length; at += 8)
        {
            // EVENT_HEADER: the process ID at 12, the time at 16, the source at 24, and the keyword at 48, which has the event's number.
            if (new Guid(bytes.AsSpan(at + 24, 16)) == sender)
            {
                var item = _events[(int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at + 48)) - 1];
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at + 12), item.Pid);
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + 16), start + Ticks(item.Ms));
                item.Source.TryWriteBytes(bytes.AsSpan(at + 24));
                // The data follows the 80 bytes of the header.
                for (var time = 8; item.Source == FileHeader && time < item.Data.Length; time += 8)
                {
                    if (BitConverter.ToInt64(item.Data, time) is not 0 and var ticks)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + 80 + time), start + ticks);
                    }
                }
                found++;
            }
        }
        Assert.AreEqual(_events.Count, found, "Windows writes .etl files differently than this helper expects.");
        var file = new FileInfo(Path.Join(directory.FullName, name));
        File.WriteAllBytes(file.FullName, bytes);
        work.Delete(recursive: true);
        return file;
    }

    private void Record(string path, string session, Guid sender)
    {
        Assert.AreEqual(0u, Native.EventRegister(in sender, null, null, out var registration));
        try
        {
            using var trace = new PrivateEtwSession(session, Guid.NewGuid(), Environment.ProcessId, path, 1);
            trace.Enable(sender, ulong.MaxValue);
            for (var i = 0; i < _events.Count; i++)
            {
                var item = _events[i];
                var descriptor = new EventDescriptor
                {
                    Id = item.Id, Opcode = item.Opcode, Version = item.Version, Level = 4, Keyword = (ulong)i + 1,
                };
                fixed (byte* bytes = item.Data)
                {
                    var data = new EventDataDescriptor { Ptr = (ulong)bytes, Size = (uint)item.Data.Length };
                    Assert.AreEqual(0u, Native.EventWrite(registration, &descriptor, item.Data.Length == 0 ? 0u : 1u, &data));
                }
            }
            trace.Stop();
        }
        finally
        {
            Assert.AreEqual(0u, Native.EventUnregister(registration));
        }
    }

    private TestTrace AddProcess(byte opcode, int pid, string name, double ms)
    {
        // Process_V4_TypeGroup1: the ID at 8, no user at 36, then the name.
        var data = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), pid);
        return Add(Process, 0, opcode, 4, pid, ms, [.. data, .. Encoding.ASCII.GetBytes(name), 0, .. Text($"{name} --command-line")]);
    }

    private TestTrace Add(Guid source, ushort id, byte opcode, byte version, int pid, double ms, byte[] data)
    {
        _events.Add((source, id, opcode, version, pid, ms, data));
        return this;
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    private static byte[] Text(string text) => Encoding.Unicode.GetBytes(text + "\0");
}
