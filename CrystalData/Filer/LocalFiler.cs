// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using CrystalData.Results;

#pragma warning disable SA1202 // Elements should be ordered by access
#pragma warning disable SA1204 // Static elements should appear before instance elements

namespace CrystalData.Filer;

/// <summary>
/// The filer for local files. Use <see cref="CrystalControl.ResolveFiler(FileConfiguration)"/> to get the shared instance.
/// </summary>
/// <remarks>
/// Relative paths are combined with <see cref="CrystalOptions.DataDirectory"/>. Directories are created when a file is written.<br/>
/// A directory that was checked by <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/> and has disappeared (e.g. a disconnected disk) is not created again:
/// the operations in it return <see cref="CrystalResult.FileOperationError"/> until it returns, so that its files are not treated as lost.
/// It is created again if it was deleted with <see cref="IFiler.DeleteDirectoryAsync(string, bool, TimeSpan)"/> or <see cref="CrystalControl.DeleteDirectory(DirectoryConfiguration)"/>.
/// </remarks>
public class LocalFiler : FilerBase, IFiler
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalFiler"/> class. It is called by <see cref="CrystalControl"/>.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    public LocalFiler(ExecutionRoot root)
        : base(root, 32, PathComparer)
    {
    }

    /// <summary>
    /// Checks whether a directory exists, and creates it if necessary.
    /// </summary>
    /// <param name="crystalControl">The control whose <see cref="CrystalOptions.DataDirectory"/> is the base of a relative path.</param>
    /// <param name="directory">The path of the directory.</param>
    /// <returns><see cref="AddStorageResult.Success"/>, or <see cref="AddStorageResult.WriteError"/> if the directory cannot be created.</returns>
    public static AddStorageResult CheckDirectory(CrystalControl crystalControl, string directory)
    {
        return CheckPath(crystalControl, directory) ? AddStorageResult.Success : AddStorageResult.WriteError;
    }

    async Task<CrystalResult> IFiler.PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
    {
        this.CrystalControl = param.CrystalControl;
        if (this.CrystalControl.Options.EnableFilerLogger)
        {
            this.logger ??= this.CrystalControl.LogUnit.RootLogService.GetLogger<LocalFiler>();
        }

        // The path of a directory may have no separator at the end: an empty path is DataDirectory.
        var directoryPath = PathHelper.GetRootedFile(this.CrystalControl.Options.DataDirectory, configuration.Path);
        directoryPath = configuration is DirectoryConfiguration ? Path.TrimEndingDirectorySeparator(directoryPath) : Path.GetDirectoryName(directoryPath);
        if (directoryPath is null)
        {
            this.LogFailedAccess(configuration.Path, param);
            return CrystalResult.NoAccess;
        }

        directoryPath = Path.GetFullPath(directoryPath); // The full path is compared with the paths of the operations.
        if (!this.checkedPath.ContainsKey(directoryPath))
        {
            bool accessible;
            try
            {
                Directory.CreateDirectory(directoryPath);
                accessible = StorageHelper.IsDirectoryWritable(directoryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                accessible = false;
            }

            if (!accessible)
            {
                this.LogFailedAccess(directoryPath, param);
                return CrystalResult.NoAccess;
            }

            this.checkedPath.TryAdd(directoryPath, true);
        }

        return CrystalResult.Success;
    }

    /// <inheritdoc/>
    public override string ToString()
        => $"LocalFiler";

    /// <summary>
    /// Removes a directory that is deleted on purpose (e.g. the storage of a deleted crystal) from the prepared directories, so that it is created again when a file is written.
    /// </summary>
    /// <param name="path">The full path of the directory.</param>
    internal void ForgetDirectory(string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(path.AsSpan());
        foreach (var x in this.checkedPath)
        {
            var prepared = x.Key.AsSpan();
            if (prepared.StartsWith(directory, PathComparison) &&
                (prepared.Length == directory.Length || Path.EndsInDirectorySeparator(directory) || prepared[directory.Length] == Path.DirectorySeparatorChar))
            {// The directory itself, or a directory in it
                this.checkedPath.TryRemove(x.Key, out _);
            }
        }
    }

    /// <inheritdoc/>
    protected override Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        => this.ProcessJob(work).AsTask();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ProcessJob(FilerWork work)
    {// The asynchronous methods of RandomAccess are necessary although the handles are synchronous: on Windows, only they cancel a read or write that does not return (e.g. a disk that does not respond) when the filer is terminated.
        var tryCount = 0;

        // The full path is reused to avoid creating the same string again, except for a prefix: a full path does not end with a period on Windows.
        var filePath = work.Type == FilerWork.WorkType.List ? work.Path : work.QueuePath;
        work.Result = CrystalResult.Started;
        // Console.WriteLine($"{work.ToString()} -> {filePath}");
        if (work.Type == FilerWork.WorkType.Write)
        {// Write
TryWrite:
            tryCount++;
            if (tryCount > 2)
            {
                work.Result = CrystalResult.FileOperationError;
                return;
            }

            try
            {
                using (var handle = File.OpenHandle(filePath, mode: FileMode.OpenOrCreate, access: FileAccess.Write))
                {
                    await RandomAccess.WriteAsync(handle, work.WriteData.Memory, work.Offset, this.CancellationToken).ConfigureAwait(false);
                    this.logger?.GetWriter(LogLevel.Debug)?.Write($"Written[{work.WriteData.Memory.Length}] {work.Path}");

                    if (work.Truncate)
                    {
                        var newSize = checked(work.Offset + work.WriteData.Memory.Length);
                        if (RandomAccess.GetLength(handle) > newSize)
                        {
                            RandomAccess.SetLength(handle, newSize);
                        }
                    }

                    work.Result = CrystalResult.Success;
                }
            }
            catch (DirectoryNotFoundException)
            {
                if (Path.GetDirectoryName(filePath) is string directoryPath &&
                    !this.IsUnavailable(directoryPath))
                {// Create directory
                    try
                    {
                        Directory.CreateDirectory(directoryPath);
                    }
                    catch
                    {
                        work.Result = CrystalResult.FileOperationError;
                        return;
                    }

                    this.logger?.GetWriter(LogLevel.Debug)?.Write($"Directory created: {directoryPath}");
                }
                else
                {// A new directory would hide the fact that the existing files are not available.
                    work.Result = CrystalResult.FileOperationError;
                    return;
                }

                goto TryWrite;
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
                return;
            }
            catch
            {
                this.logger?.GetWriter(LogLevel.Warning)?.Write($"Retry {work.Path}");
                goto TryWrite;
            }
        }
        else if (work.Type == FilerWork.WorkType.Read)
        {// Read
            BytePool.RentedMemory memoryOwner = default;
            try
            {
                var offset = work.Offset;
                var lengthToRead = work.Length;
                using var handle = File.OpenHandle(filePath, mode: FileMode.Open, access: FileAccess.Read);
                if (lengthToRead < 0)
                {
                    var fileLength = RandomAccess.GetLength(handle);
                    if (fileLength > int.MaxValue)
                    {
                        work.Result = CrystalResult.FileOperationError;
                        return;
                    }

                    lengthToRead = (int)fileLength;
                    offset = 0;
                }

                {
                    memoryOwner = BytePool.Default.Rent(lengthToRead).AsMemory(0, lengthToRead);
                    var read = 0;
                    while (read < lengthToRead)
                    {
                        var count = await RandomAccess.ReadAsync(handle, memoryOwner.Memory[read..], checked(offset + read), this.CancellationToken).ConfigureAwait(false);
                        if (count == 0)
                        {
                            break;
                        }

                        read += count;
                    }

                    // Console.WriteLine($"Read {filePath} {read.ToString()}");
                    if (read != lengthToRead)
                    {
                        this.logger?.GetWriter(LogLevel.Error)?.Write($"Unexpected end of file: {work.Path}");
                        work.Result = CrystalResult.CorruptedData;
                        return;
                    }

                    work.Result = CrystalResult.Success;
                    work.ReadData = memoryOwner;
                    memoryOwner = default;
                    this.logger?.GetWriter(LogLevel.Debug)?.Write($"Read[{work.ReadData.Memory.Length}] {work.Path}");
                    return;
                }
            }
            catch (FileNotFoundException)
            {
                work.Result = CrystalResult.NotFound;
            }
            catch (DirectoryNotFoundException)
            {// The file may exist if its directory is not available, and must not be treated as lost.
                work.Result = this.IsUnavailable(Path.GetDirectoryName(filePath.AsSpan())) ? CrystalResult.FileOperationError : CrystalResult.NotFound;
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
                return;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
                this.logger?.GetWriter(LogLevel.Error)?.Write($"Read exception {work.Path}");
            }
            finally
            {
                memoryOwner.Return();
            }
        }
        else if (work.Type == FilerWork.WorkType.Delete)
        {// Delete
            try
            {
                File.Delete(filePath);
                this.logger?.GetWriter(LogLevel.Debug)?.Write($"Deleted: {work.Path}");
                work.Result = CrystalResult.Success;
            }
            catch (DirectoryNotFoundException)
            {// The file does not exist, unless its directory is not available.
                work.Result = this.IsUnavailable(Path.GetDirectoryName(filePath.AsSpan())) ? CrystalResult.FileOperationError : CrystalResult.Success;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
            }
        }
        else if (work.Type == FilerWork.WorkType.DeleteEmptyDirectory ||
            work.Type == FilerWork.WorkType.DeleteDirectory)
        {// Delete directory recursively
            try
            {
                if (work.Type == FilerWork.WorkType.DeleteEmptyDirectory &&
                    StorageHelper.ContainsAnyFile(filePath))
                {// Directory is not empty
                    work.Result = CrystalResult.FileOperationError;
                    return;
                }

                Directory.Delete(filePath, true);
                this.ForgetDirectory(filePath);
                work.Result = CrystalResult.Success;
            }
            catch (DirectoryNotFoundException)
            {// The directory does not exist, unless the directory that contains it is not available.
                if (this.IsUnavailable(Path.TrimEndingDirectorySeparator(filePath.AsSpan())))
                {
                    work.Result = CrystalResult.FileOperationError;
                }
                else
                {
                    this.ForgetDirectory(filePath);
                    work.Result = CrystalResult.Success;
                }
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
            }
        }
        else if (work.Type == FilerWork.WorkType.List)
        {// List
            var list = new List<PathInformation>();
            string directory = string.Empty;
            string prefix = string.Empty;
            try
            {
                /*if (Directory.Exists(filePath))
                {// filePath is a directory
                    directory = filePath;
                }
                else
                {// "Directory/Prefix"
                    (directory, prefix) = PathHelper.PathToDirectoryAndFile(filePath);
                }*/

                (directory, prefix) = StorageHelper.PathToDirectoryAndFile(filePath);
                directory = CrystalControl.GetRootedFile(this.CrystalControl, directory); // Not before the split: an empty path is DataDirectory, which may have no separator at the end.
                list.AddRange(new FileSystemEnumerable<PathInformation>(directory, ToPathInformation, ListOptions)
                {// Entries that do not match the prefix are skipped without allocation.
                    ShouldIncludePredicate = (ref FileSystemEntry x) => x.FileName.StartsWith(prefix, StringComparison.Ordinal),
                });

                work.Result = CrystalResult.Success;
            }
            catch (DirectoryNotFoundException)
            {// No files, unless the directory is not available: existing files must not be treated as missing.
                work.Result = this.IsUnavailable(Path.GetFullPath(directory)) ? CrystalResult.FileOperationError : CrystalResult.Success;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
                this.logger?.GetWriter(LogLevel.Error)?.Write($"List exception {work.Path}");
            }

            work.OutputObject = list;
        }
    }

    #region FieldAndProperty

    private static readonly EnumerationOptions ListOptions = new() { AttributesToSkip = 0, IgnoreInaccessible = false, };

    private ILogger? logger;
    private ConcurrentDictionary<string, bool> checkedPath = new(PathComparer); // The full paths of the directories that have been prepared.

    #endregion

    /// <inheritdoc/>
    protected override string GetQueuePath(string path)
    {
        if (this.CrystalControl?.Options.DataDirectory is not { Length: > 0, } directory || path.Length == 0 || Path.IsPathRooted(path))
        {
            return Path.GetFullPath(CrystalControl.GetRootedFile(this.CrystalControl, path));
        }

        // The separators of the system are used, since GetFullPath() creates another string only if the path is not normalized.
        var length = directory.Length + path.Length + (Path.EndsInDirectorySeparator(directory) ? 0 : 1);
        return Path.GetFullPath(string.Create(length, (directory, path), static (span, x) =>
        {
            x.directory.CopyTo(span);
            span[x.directory.Length] = Path.DirectorySeparatorChar; // Overwritten if the directory ends with a separator.
            x.path.CopyTo(span[^x.path.Length..]);
            span.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }));
    }

    private static PathInformation ToPathInformation(ref FileSystemEntry x)
        => x.IsDirectory ? new(x.ToFullPath()) : new(x.ToFullPath(), x.Length, x.LastWriteTimeUtc.UtcDateTime);

    private static bool CheckPath(CrystalControl crystalControl, string file)
    {
        try
        {
            Directory.CreateDirectory(CrystalControl.GetRootedFile(crystalControl, file));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Writes the location that cannot be used to the log, regardless of <see cref="CrystalOptions.EnableFilerLogger"/>: the callers only return the result.
    /// </summary>
    private void LogFailedAccess(string path, PrepareParam param)
        => param.CrystalControl.LogUnit.RootLogService.GetLogger<LocalFiler>().GetWriter(LogLevel.Fatal)?.Write(CrystalDataHashed.LocalFiler.FailedToAccess, path, param.DataTypeName);

    /// <summary>
    /// Determines whether the prepared directory that contains a directory is missing: its disk or share is disconnected, or it has been moved or deleted by another program.<br/>
    /// In this case, existing files cannot be distinguished from missing ones. The directory is not created again, since new files in an empty directory would not match the files that return.
    /// </summary>
    /// <param name="directory">The full path of the directory of an operation that has failed because a directory was not found.</param>
    /// <returns><see langword="true"/> if the operation must fail; <see langword="false"/> if the directory is not in a prepared directory, or the prepared directory exists.</returns>
    private bool IsUnavailable(ReadOnlySpan<char> directory)
    {
        var lookup = this.checkedPath.GetAlternateLookup<ReadOnlySpan<char>>();
        for (; directory.Length > 0; directory = Path.GetDirectoryName(directory))
        {
            if (lookup.TryGetValue(directory, out var prepared, out _))
            {
                return !Directory.Exists(prepared);
            }
        }

        return false;
    }
}
