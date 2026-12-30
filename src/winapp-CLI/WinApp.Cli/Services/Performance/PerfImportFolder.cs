// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Services.Performance;

/// <summary>
/// The folder of a capture while it is being made from another file. Unless <see cref="Complete"/> is called, disposing it
/// removes everything that was written, and the folders that didn't exist before.
/// </summary>
internal sealed unsafe class PerfImportFolder : IDisposable
{
    private const int DiskFull = 112;

    // Deepest first.
    private readonly List<string> _folders = [];
    private readonly List<string> _files = [];
    private readonly FileStream _claim;
    private bool _completed;

    public string Path { get; }

    /// <summary>The files that were written so far.</summary>
    public IReadOnlyList<string> Files => _files;

    public PerfImportFolder(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        if (File.Exists(Path) || Directory.Exists(Path) && Directory.EnumerateFileSystemEntries(Path).Any())
        {
            throw new ArgumentException($"The --output directory must be new or empty: {Path}");
        }
        for (var folder = new DirectoryInfo(Path); folder is { Exists: false }; folder = folder.Parent)
        {
            _folders.Add(folder.FullName);
        }
        try
        {
            Directory.CreateDirectory(Path);
            // perf start claims its folder with a file of the same name, so no two commands use one folder.
            _claim = new(System.IO.Path.Join(Path, ".capture-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                FileOptions.DeleteOnClose);
        }
        catch
        {
            RemoveWritten();
            throw;
        }
    }

    /// <summary>Returns the path of a file that the caller writes.</summary>
    public string Add(string name)
    {
        var file = System.IO.Path.Join(Path, name);
        if (File.Exists(file))
        {
            throw new IOException($"Another program created '{file}' meanwhile. Import into a new directory.");
        }
        var folder = System.IO.Path.GetDirectoryName(file)!;
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            _folders.Insert(0, folder);
        }
        _files.Add(file);
        return file;
    }

    /// <summary>Copies files into the folder. The originals stay as they are.</summary>
    /// <param name="files">The full path of each file, and its name in the folder.</param>
    /// <param name="progress">Gets the percentage that was copied.</param>
    public void Copy(List<(string Source, string Name)> files, Action<int>? progress, CancellationToken token)
    {
        var sizes = files.Select(file => new FileInfo(file.Source).Length).ToArray();
        var total = sizes.Sum();
        if (PInvoke.GetDiskFreeSpaceEx(Path, out var free, out _, out _) && free < (ulong)total)
        {
            throw new IOException($"The copy needs {Size(total)}, but only {Size((long)free)} are free on {System.IO.Path.GetPathRoot(Path)}. " +
                "Choose an --output directory on another drive.");
        }
        var before = 0L;
        for (var i = 0; i < files.Count; i++)
        {
            Copy(files[i].Source, Add(files[i].Name), new Copying(before, total, progress, token));
            before += sizes[i];
        }
    }

    public void Complete() => _completed = true;

    public void Dispose()
    {
        _claim.Dispose();
        if (!_completed)
        {
            RemoveWritten();
        }
    }

    internal static string Size(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):F1} GB")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes >> 20)} MB");

    private static void Copy(string source, string target, Copying copying)
    {
        // A copy, not a hard link: with a link, a tool that later writes to one of the two would change both. On a Dev Drive
        // Windows shares the unchanged data of the two files by itself.
        var root = GCHandle.Alloc(copying);
        try
        {
            if (!PInvoke.CopyFileEx(LongPathHelper.EnsureExtendedLengthPrefix(source), LongPathHelper.EnsureExtendedLengthPrefix(target),
                &OnProgress, (void*)GCHandle.ToIntPtr(root), COPYFILE_FLAGS.COPY_FILE_FAIL_IF_EXISTS))
            {
                var error = Marshal.GetLastPInvokeError();
                // Windows has deleted the part that was copied.
                copying.Token.ThrowIfCancellationRequested();
                throw new IOException(error == DiskFull
                    ? $"There isn't enough free space on {System.IO.Path.GetPathRoot(target)} for a copy of '{source}'. Choose an --output directory on another drive."
                    : $"Can't copy '{source}' to '{target}': {new Win32Exception(error).Message}");
            }
        }
        finally
        {
            root.Free();
        }
        // A copy has the attributes of its original, and winapp has to be able to delete it.
        File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static COPYPROGRESSROUTINE_PROGRESS OnProgress(long size, long copied, long streamSize, long streamCopied, uint stream,
        LPPROGRESS_ROUTINE_CALLBACK_REASON reason, HANDLE source, HANDLE target, void* context) =>
        ((Copying)GCHandle.FromIntPtr((nint)context).Target!).Continue(copied)
            ? COPYPROGRESSROUTINE_PROGRESS.PROGRESS_CONTINUE
            : COPYPROGRESSROUTINE_PROGRESS.PROGRESS_CANCEL;

    private void RemoveWritten()
    {
        foreach (var file in _files)
        {
            Remove(() => File.Delete(file));
            // SQLite leaves these next to a session that it read.
            Remove(() => File.Delete(file + "-wal"));
            Remove(() => File.Delete(file + "-shm"));
        }
        foreach (var folder in _folders)
        {
            // Not recursive, so a folder with files of someone else stays.
            Remove(() => Directory.Delete(folder));
        }
    }

    private static void Remove(Action remove)
    {
        try
        {
            remove();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The error that ended the import is the one to report.
        }
    }

    private sealed class Copying(long before, long total, Action<int>? progress, CancellationToken token)
    {
        private int _percent;

        public CancellationToken Token => token;

        public bool Continue(long copied)
        {
            var percent = total == 0 ? 100 : (int)Math.Min(100, 100 * (before + copied) / total);
            if (percent > _percent)
            {
                _percent = percent;
                progress?.Invoke(percent);
            }
            return !token.IsCancellationRequested;
        }
    }
}
