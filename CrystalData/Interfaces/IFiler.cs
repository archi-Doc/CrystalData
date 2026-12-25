// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Filer;

/// <summary>
/// Accesses the files of one location (the local file system, or one bucket of Amazon S3). Applications usually use <see cref="ISingleFiler"/>.
/// </summary>
/// <remarks>
/// Get an instance with <see cref="CrystalControl.ResolveFiler(FileConfiguration)"/>, and call <see cref="PrepareAndCheck(PrepareParam, PathConfiguration)"/> first.<br/>
/// <b>Reading</b>: call <see cref="CrystalMemoryOwnerResult.Return"/> once after the data has been used.<br/>
/// <b>Writing</b>: do not change the bytes until the operation has completed. The caller keeps its own reference to pooled memory, and must still return it.<br/>
/// The methods can be called by several threads. The operations on one path are executed in the order of the calls; operations on different paths can be executed at the same time.
/// Failures are returned as <see cref="CrystalResult"/>, not thrown. After a timeout, the result is <see cref="CrystalResult.Aborted"/>, but the operation can still be completed in the background, before the operations on the same path that are called afterwards.<br/>
/// A local file that has been written can still be in the cache of the operating system. A power failure can then damage it.
/// </remarks>
public interface IFiler
{
    /// <summary>
    /// Gets a value indicating whether a part of a file can be written: <see langword="true"/> for local files, <see langword="false"/> for Amazon S3.
    /// </summary>
    bool SupportsPartialWrite { get; }

    /// <summary>
    /// Checks that the location of a path can be used, and creates the directory if necessary. It can be called repeatedly.
    /// </summary>
    /// <param name="param">The context of the preparation.</param>
    /// <param name="configuration">The path to check.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or <see cref="CrystalResult.NoAccess"/> if the directory or the bucket cannot be used.</returns>
    Task<CrystalResult> PrepareAndCheck(PrepareParam param, PathConfiguration configuration);

    /// <summary>
    /// Waits until the operations that were queued before this call have been completed. Later ones are not waited for.
    /// </summary>
    /// <param name="terminate"><see langword="true"/> to stop the filer afterwards. The remaining operations return <see cref="CrystalResult.Aborted"/>, and it cannot be used again.</param>
    /// <returns>A task that completes when these operations have been completed. Their failures are not reported.</returns>
    Task FlushAsync(bool terminate);

    /// <summary>
    /// Reads a file or a part of it.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="offset">The position of the first byte. It is ignored if <paramref name="length"/> is negative.</param>
    /// <param name="length">The number of bytes, or -1 to read the whole file. With 0, Amazon S3 returns a success even if the file does not exist.</param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns>
    /// The result and the data. Call <see cref="CrystalMemoryOwnerResult.Return"/> once after a success.<br/>
    /// <see cref="CrystalResult.NotFound"/>: the file does not exist.
    /// <see cref="CrystalResult.CorruptedData"/>: the file is shorter than requested.
    /// <see cref="CrystalResult.FileOperationError"/>: the file cannot be read at present.
    /// </returns>
    Task<CrystalMemoryOwnerResult> ReadAsync(string path, long offset, int length, TimeSpan timeout);

    /// <summary>
    /// Starts to write a file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="offset">The position of the first byte. It must be 0 for Amazon S3.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <param name="truncate"><see langword="true"/> (default) to remove the bytes after the written data. It must be <see langword="true"/> for Amazon S3.</param>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the data has been written, or <see cref="CrystalResult.NoPartialWriteSupport"/>.</returns>
    CrystalResult WriteAndForget(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate = true);

    /// <summary>
    /// Writes a file or a part of it. The file and its directory are created if necessary.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="offset">The position of the first byte. It must be 0 for Amazon S3.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="truncate"><see langword="true"/> (default) to remove the bytes after the written data. It must be <see langword="true"/> for Amazon S3.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the data was written, <see cref="CrystalResult.NoPartialWriteSupport"/> if the location cannot write a part of a file, or the reason of the failure.
    /// </returns>
    Task<CrystalResult> WriteAsync(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, TimeSpan timeout, bool truncate = true);

    /// <summary>
    /// Starts to delete a file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the file has been deleted.</returns>
    CrystalResult DeleteAndForget(string path);

    /// <summary>
    /// Deletes a file.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns><see cref="CrystalResult.Success"/> if the file was deleted or does not exist; otherwise, the reason of the failure.</returns>
    Task<CrystalResult> DeleteAsync(string path, TimeSpan timeout);

    /// <summary>
    /// Deletes a directory after all operations that have been queued before. Do not write files in the directory until this method has completed.
    /// </summary>
    /// <param name="path">The path of the directory.</param>
    /// <param name="recursive">
    /// <see langword="true"/> to delete the directory and everything in it.
    /// <see langword="false"/> to delete it only if it contains no files, also not in its subdirectories. This has no effect in Amazon S3, which has no empty directories.
    /// </param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the directory was deleted or does not exist; otherwise, the reason of the failure, such as <see cref="CrystalResult.FileOperationError"/> if it is not empty.
    /// </returns>
    Task<CrystalResult> DeleteDirectoryAsync(string path, bool recursive, TimeSpan timeout);

    /// <summary>
    /// Lists the files and directories in a directory. Subdirectories are not searched.
    /// </summary>
    /// <param name="path">
    /// The directory and a separator, for example <c>Directory/</c>. With a text after the last separator, for example <c>Directory/Prefix</c>, only the names that start with it are listed.
    /// An empty path is <see cref="CrystalOptions.DataDirectory"/> or the root of the bucket.
    /// </param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns>The files and directories. After a failure, the list can be empty or incomplete; use <see cref="TryListAsync(string, TimeSpan)"/> to detect it.</returns>
    Task<List<PathInformation>> ListAsync(string path, TimeSpan timeout);

    /// <summary>
    /// Lists the files and directories in a directory, and reports failures. Subdirectories are not searched.
    /// </summary>
    /// <param name="path">
    /// The directory and a separator, for example <c>Directory/</c>. With a text after the last separator, for example <c>Directory/Prefix</c>, only the names that start with it are listed.
    /// An empty path is <see cref="CrystalOptions.DataDirectory"/> or the root of the bucket.
    /// </param>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns>The result, and the files and directories. If the directory does not exist, the result is <see cref="CrystalResult.Success"/>, and the list is empty.</returns>
    async Task<(CrystalResult Result, List<PathInformation> List)> TryListAsync(string path, TimeSpan timeout)
        => (CrystalResult.Success, await this.ListAsync(path, timeout).ConfigureAwait(false));

    #region InfiniteTimeout

    /// <inheritdoc cref="ReadAsync(string, long, int, TimeSpan)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<CrystalMemoryOwnerResult> ReadAsync(string path, long offset, int length)
        => this.ReadAsync(path, offset, length, Timeout.InfiniteTimeSpan);

    /// <inheritdoc cref="WriteAsync(string, long, BytePool.RentedReadOnlyMemory, TimeSpan, bool)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<CrystalResult> WriteAsync(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate = true)
        => this.WriteAsync(path, offset, dataToBeShared, Timeout.InfiniteTimeSpan, truncate);

    /// <inheritdoc cref="DeleteAsync(string, TimeSpan)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<CrystalResult> DeleteAsync(string path)
        => this.DeleteAsync(path, Timeout.InfiniteTimeSpan);

    /// <inheritdoc cref="DeleteDirectoryAsync(string, bool, TimeSpan)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<CrystalResult> DeleteDirectoryAsync(string path, bool recursive)
        => this.DeleteDirectoryAsync(path, recursive, Timeout.InfiniteTimeSpan);

    /// <inheritdoc cref="ListAsync(string, TimeSpan)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<List<PathInformation>> ListAsync(string path)
    => this.ListAsync(path, Timeout.InfiniteTimeSpan);

    /// <inheritdoc cref="TryListAsync(string, TimeSpan)"/>
    /// <remarks>This overload waits without a timeout.</remarks>
    Task<(CrystalResult Result, List<PathInformation> List)> TryListAsync(string path)
        => this.TryListAsync(path, Timeout.InfiniteTimeSpan);

    #endregion
}
