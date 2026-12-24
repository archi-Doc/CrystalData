// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.IO.Enumeration;
using CrystalData.Results;

namespace CrystalData.Filer;

/// <summary>
/// The filer for local files. Use <see cref="CrystalControl.ResolveFiler(FileConfiguration)"/> to get the shared instance.
/// </summary>
/// <remarks>Relative paths are combined with <see cref="CrystalOptions.DataDirectory"/>. Directories are created when a file is written.</remarks>
public class LocalFiler : FilerBase, IFiler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LocalFiler"/> class. It is called by <see cref="CrystalControl"/>.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    public LocalFiler(ExecutionRoot root)
        : base(root, 32, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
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
        var result = CheckPath(crystalControl, directory);
        if (!result.Success)
        {
            return AddStorageResult.WriteError;
        }

        return AddStorageResult.Success;
    }

    async Task<CrystalResult> IFiler.PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
    {
        this.CrystalControl = param.CrystalControl;
        if (this.CrystalControl.Options.EnableFilerLogger)
        {
            this.logger ??= this.CrystalControl.LogUnit.RootLogService.GetLogger<LocalFiler>();
        }

        var directoryPath = Path.GetDirectoryName(PathHelper.GetRootedFile(this.CrystalControl.Options.DataDirectory, configuration.Path));
        if (directoryPath is null)
        {
            return CrystalResult.NoAccess;
        }

        if (!this.checkedPath.TryGetValue(directoryPath, out var accessible))
        {
            try
            {
                Directory.CreateDirectory(directoryPath);
                accessible = StorageHelper.IsDirectoryWritable(directoryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return CrystalResult.NoAccess;
            }

            if (accessible)
            {
                this.checkedPath.TryAdd(directoryPath, true);
            }

            if (!accessible)
            {
                this.logger?.GetWriter(LogLevel.Fatal)?.Write(CrystalDataHashed.LocalFiler.FailedToAccess, directoryPath);
            }
        }

        if (!accessible)
        {
            return CrystalResult.NoAccess;
        }

        return CrystalResult.Success;
    }

    /// <inheritdoc/>
    public override string ToString()
        => $"LocalFiler";

    /// <inheritdoc/>
    protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
    {
        var tryCount = 0;

        // The full path is reused to avoid creating the same string again, except for a prefix: a full path does not end with a period on Windows.
        var filePath = work.Type == FilerWork.WorkType.List ? CrystalControl.GetRootedFile(this.CrystalControl, work.Path) : work.QueuePath;
        work.Result = CrystalResult.Started;
        // Console.WriteLine($"{work.ToString()} -> {filePath}");
        if (work.Type == FilerWork.WorkType.Write)
        {// Write
            try
            {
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
                    if (Path.GetDirectoryName(filePath) is string directoryPath)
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
                    {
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
            finally
            {
                work.ReturnWriteData();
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
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                work.Result = CrystalResult.NotFound;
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
            {// The file does not exist.
                work.Result = CrystalResult.Success;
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
                work.Result = CrystalResult.Success;
            }
            catch (DirectoryNotFoundException)
            {// The directory does not exist.
                work.Result = CrystalResult.Success;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
            }
        }
        else if (work.Type == FilerWork.WorkType.List)
        {// List
            var list = new List<PathInformation>();
            try
            {
                string directory = string.Empty;
                string prefix = string.Empty;

                /*if (Directory.Exists(filePath))
                {// filePath is a directory
                    directory = filePath;
                }
                else
                {// "Directory/Prefix"
                    (directory, prefix) = PathHelper.PathToDirectoryAndFile(filePath);
                }*/

                (directory, prefix) = StorageHelper.PathToDirectoryAndFile(filePath);
                list.AddRange(new FileSystemEnumerable<PathInformation>(directory, ToPathInformation, ListOptions)
                {// Entries that do not match the prefix are skipped without allocation.
                    ShouldIncludePredicate = (ref FileSystemEntry x) => x.FileName.StartsWith(prefix, StringComparison.Ordinal),
                });

                work.Result = CrystalResult.Success;
            }
            catch (DirectoryNotFoundException)
            {// No files
                work.Result = CrystalResult.Success;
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
    private ConcurrentDictionary<string, bool> checkedPath = new();

    #endregion

    /// <inheritdoc/>
    protected override string GetQueuePath(string path)
        => Path.GetFullPath(CrystalControl.GetRootedFile(this.CrystalControl, path));

    private static PathInformation ToPathInformation(ref FileSystemEntry x)
        => x.IsDirectory ? new(x.ToFullPath()) : new(x.ToFullPath(), x.Length, x.LastWriteTimeUtc.UtcDateTime);

    private static (bool Success, string RootedPath) CheckPath(CrystalControl crystalControl, string file)
    {
        string rootedPath = string.Empty;
        try
        {
            if (Path.IsPathRooted(file))
            {
                rootedPath = file;
            }
            else
            {
                rootedPath = Path.Combine(crystalControl.Options.DataDirectory, file);
            }

            Directory.CreateDirectory(rootedPath);
            return (true, rootedPath);
        }
        catch
        {
        }

        return (false, rootedPath);
    }
}
