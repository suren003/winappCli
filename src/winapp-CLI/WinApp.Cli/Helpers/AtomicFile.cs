// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.Helpers;

/// <summary>
/// File writes that publish their result atomically: content is first written to a uniquely-named
/// temporary file in the destination directory, then moved into place with a single rename. A
/// concurrent reader (e.g. a second <c>winapp run --debug-output</c>, or the same run re-resolving
/// the debugger cache) therefore only ever observes the final path as either absent or fully written
/// — never partially written or not-yet-verified.
/// </summary>
/// <remarks>
/// Windows refuses to rename over a file that any handle still has open, even one opened with
/// <see cref="FileShare.Delete"/>, and reports it as "Access to the path is denied". A concurrent
/// reader therefore makes the publishing rename fail, not just wait. Readers hold the file only for
/// as long as one read takes, so every rename retries that refusal for a short, bounded window
/// before giving up.
/// </remarks>
internal static class AtomicFile
{
    /// <summary>How long a publishing rename keeps retrying while a reader holds the destination open.</summary>
    internal static readonly TimeSpan ReplaceRetryWindow = TimeSpan.FromSeconds(2);

    // A virus scanner can take seconds for the programs in a folder that was just built.
    private static readonly TimeSpan MoveDirectoryRetryWindow = TimeSpan.FromSeconds(10);

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="destinationPath"/> atomically.</summary>
    public static async Task WriteAllBytesAsync(string destinationPath, byte[] bytes, CancellationToken cancellationToken)
    {
        var tempPath = MakeTempPath(destinationPath);
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken);
            ReplaceWithRetry(tempPath, destinationPath);
        }
        finally
        {
            TryDeleteLeftoverTemp(tempPath);
        }
    }

    /// <summary>Writes <paramref name="content"/> to <paramref name="destinationPath"/> atomically.</summary>
    public static void WriteAllText(string destinationPath, string content) =>
        WriteAllText(destinationPath, content, onRenameRefused: null);

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="destinationPath"/> atomically, calling
    /// <paramref name="onRenameRefused"/> on the writing thread each time the publishing rename is
    /// refused, before it is retried. Lets a test release the destination in response to the refusal
    /// itself instead of racing a timer against <see cref="ReplaceRetryWindow"/>.
    /// </summary>
    internal static void WriteAllText(string destinationPath, string content, Action? onRenameRefused)
    {
        var tempPath = MakeTempPath(destinationPath);
        try
        {
            File.WriteAllText(tempPath, content);
            ReplaceWithRetry(tempPath, destinationPath, onRenameRefused);
        }
        finally
        {
            TryDeleteLeftoverTemp(tempPath);
        }
    }

    /// <summary>
    /// Reads a file that another process may be replacing at the same time. While Windows moves the new file into
    /// place, it refuses readers that don't allow the file to be deleted.
    /// </summary>
    public static string ReadAllText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Copies <paramref name="sourcePath"/> to <paramref name="destinationPath"/> atomically.</summary>
    public static void Copy(string sourcePath, string destinationPath)
    {
        var tempPath = MakeTempPath(destinationPath);
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: true);
            ReplaceWithRetry(tempPath, destinationPath);
        }
        finally
        {
            TryDeleteLeftoverTemp(tempPath);
        }
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to a temporary file in the destination directory and returns its
    /// path without publishing it, so the caller can validate the content (e.g. verify an Authenticode
    /// signature) before calling <see cref="Publish"/> to move it into place.
    /// </summary>
    public static async Task<string> WriteStagedAsync(string destinationPath, byte[] bytes, CancellationToken cancellationToken)
    {
        var tempPath = MakeTempPath(destinationPath);
        await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken);
        return tempPath;
    }

    /// <summary>Atomically moves a staged temp file (from <see cref="WriteStagedAsync"/>) into place.</summary>
    public static void Publish(string stagedPath, string destinationPath) =>
        ReplaceWithRetry(stagedPath, destinationPath);

    /// <summary>
    /// Moves a finished file to <paramref name="destinationPath"/>, or fails when there is a file already. A virus scanner
    /// can still read what was just written, so a refusal is retried for a moment.
    /// </summary>
    public static void MoveNew(string sourcePath, string destinationPath) =>
        ReplaceWithRetry(sourcePath, destinationPath, overwrite: false);

    /// <summary>Deletes a staged temp file that will not be published. Best effort.</summary>
    public static void DiscardStaged(string stagedPath) => TryDeleteLeftoverTemp(stagedPath);

    /// <summary>
    /// Moves a finished folder to a path that doesn't exist yet. Windows refuses to rename a folder while a file in it is
    /// open, for example because a virus scanner still reads what was just written, so that is retried for a while.
    /// </summary>
    public static void MoveDirectory(string sourcePath, string destinationPath, CancellationToken cancellationToken,
        Action? onRenameRefused = null)
    {
        var deadline = Environment.TickCount64 + (long)MoveDirectoryRetryWindow.TotalMilliseconds;
        while (true)
        {
            try
            {
                Directory.Move(sourcePath, destinationPath);
                return;
            }
            // Unlike File.Move, Directory.Move reports "access denied" as an IOException.
            catch (IOException ex) when ((ex.HResult & 0xffff) is 5 or 32 or 33 && Environment.TickCount64 < deadline)
            {
                onRenameRefused?.Invoke();
                cancellationToken.WaitHandle.WaitOne(50);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    /// Moves a finished folder to <paramref name="destinationPath"/>. A folder that is already there is moved to
    /// <paramref name="previousPath"/> first, and comes back if the new one can't be moved.
    /// </summary>
    /// <returns>Whether there was a folder, which the caller now finds at <paramref name="previousPath"/>.</returns>
    public static bool ReplaceDirectory(string sourcePath, string destinationPath, string previousPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(destinationPath))
        {
            MoveDirectory(sourcePath, destinationPath, cancellationToken);
            return false;
        }
        MoveDirectory(destinationPath, previousPath, cancellationToken);
        try
        {
            MoveDirectory(sourcePath, destinationPath, cancellationToken);
        }
        catch
        {
            MoveDirectory(previousPath, destinationPath, CancellationToken.None);
            throw;
        }
        return true;
    }

    private static void ReplaceWithRetry(string sourcePath, string destinationPath, Action? onRenameRefused = null, bool overwrite = true)
    {
        var deadline = Environment.TickCount64 + (long)ReplaceRetryWindow.TotalMilliseconds;
        var delay = 1;
        while (true)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                return;
            }
            catch (Exception ex) when (IsHeldOpenByAnotherHandle(ex) && Environment.TickCount64 < deadline)
            {
                onRenameRefused?.Invoke();
                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 50);
            }
        }
    }

    // ERROR_ACCESS_DENIED is how a rename over an open destination fails; sharing and lock
    // violations are how it fails while another writer is mid-replace.
    private static bool IsHeldOpenByAnotherHandle(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException && (ex.HResult & 0xffff) is 32 or 33);

    private static string MakeTempPath(string destinationPath) =>
        destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void TryDeleteLeftoverTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best effort — a leftover .tmp is harmless and will be overwritten or ignored.
        }
    }
}
