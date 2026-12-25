// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Reads, writes, and deletes one file at any supported location: a local file, or an object in Amazon S3.
/// </summary>
/// <remarks>
/// Get an instance with <see cref="CrystalControl.ResolveAndPrepareAndCheckSingleFiler{TData}(FileConfiguration)"/>.<br/>
/// <b>Reading</b>: call <see cref="CrystalMemoryOwnerResult.Return"/> once after the data has been used.<br/>
/// <b>Writing</b>: do not change the bytes until the operation has completed. The caller keeps its own reference to pooled memory, and must still return it.<br/>
/// The operations on one file are executed in the order of the calls. Failures are returned as <see cref="CrystalResult"/>, not thrown.
/// After a timeout (<see cref="CrystalOptions.FilerTimeout"/>), the result is <see cref="CrystalResult.Aborted"/>, but the operation can still be completed in the background.
/// </remarks>
/// <example>
/// <code>
/// var (filer, _) = await control.ResolveAndPrepareAndCheckSingleFiler&lt;MyService&gt;(new LocalFileConfiguration("Data/Note.txt"));
/// if (filer is not null)
/// {
///     await filer.WriteAsync(0, BytePool.RentedReadOnlyMemory.CreateFrom("Hello"u8.ToArray()));
///
///     var result = await filer.ReadAsync(0, -1);
///     if (result.IsSuccess)
///     {
///         Console.WriteLine(Encoding.UTF8.GetString(result.Data.Span));
///         result.Return();
///     }
/// }
/// </code>
/// </example>
public interface ISingleFiler
{
    /// <summary>
    /// Gets a value indicating whether a part of a file can be written: <see langword="true"/> for local files, <see langword="false"/> for Amazon S3.
    /// </summary>
    bool SupportsPartialWrite { get; }

    /// <summary>
    /// Sets the maximum time to wait for an operation. The initial value is <see cref="CrystalOptions.FilerTimeout"/>.
    /// </summary>
    /// <param name="timeout">The timeout, or <see cref="Timeout.InfiniteTimeSpan"/> to wait without a limit.</param>
    void SetTimeout(TimeSpan timeout);

    /// <summary>
    /// Creates a filer for a file with the same path and another extension.
    /// </summary>
    /// <param name="extension">The new extension, for example <c>.bak</c>. It replaces the current one.</param>
    /// <returns>The new filer, which has the same timeout.</returns>
    ISingleFiler CloneWithExtension(string extension);

    /// <summary>
    /// Checks that the location can be used, and creates the directory if necessary. It is called by CrystalData, and can be called repeatedly.
    /// </summary>
    /// <param name="param">The context of the preparation.</param>
    /// <param name="configuration">The path to check.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or <see cref="CrystalResult.NoAccess"/> if the directory or the bucket cannot be used.</returns>
    Task<CrystalResult> PrepareAndCheck(PrepareParam param, PathConfiguration configuration);

    /// <summary>
    /// Reads the file or a part of it.
    /// </summary>
    /// <param name="offset">The position of the first byte. It is ignored if <paramref name="length"/> is negative.</param>
    /// <param name="length">The number of bytes, or -1 to read the whole file.</param>
    /// <returns>
    /// The result and the data. Call <see cref="CrystalMemoryOwnerResult.Return"/> once after a success.<br/>
    /// <see cref="CrystalResult.NotFound"/>: the file does not exist.
    /// <see cref="CrystalResult.CorruptedData"/>: the file is shorter than requested.
    /// <see cref="CrystalResult.FileOperationError"/>: the file cannot be read at present.
    /// </returns>
    Task<CrystalMemoryOwnerResult> ReadAsync(long offset, int length);

    /// <summary>
    /// Writes the file or a part of it. The file and its directory are created if necessary.
    /// </summary>
    /// <param name="offset">The position of the first byte. It must be 0 for Amazon S3.</param>
    /// <param name="dataToBeShared">The data. Use <c>BytePool.RentedReadOnlyMemory.CreateFrom(bytes)</c> for an array.</param>
    /// <param name="truncate"><see langword="true"/> (default) to remove the bytes after the written data. It must be <see langword="true"/> for Amazon S3.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the data was written, <see cref="CrystalResult.NoPartialWriteSupport"/> if the location cannot write a part of a file, or the reason of the failure.
    /// </returns>
    /// <remarks>The existing file is overwritten directly. A crash during the operation can leave a damaged file.</remarks>
    Task<CrystalResult> WriteAsync(long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate = true);

    /// <summary>
    /// Starts to write the file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <param name="offset">The position of the first byte. It must be 0 for Amazon S3.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <param name="truncate"><see langword="true"/> (default) to remove the bytes after the written data. It must be <see langword="true"/> for Amazon S3.</param>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the data has been written, or <see cref="CrystalResult.NoPartialWriteSupport"/>.</returns>
    CrystalResult WriteAndForget(long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate = true);

    /// <summary>
    /// Starts to delete the file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the file has been deleted.</returns>
    CrystalResult DeleteAndForget();

    /// <summary>
    /// Deletes the file.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/> if the file was deleted or does not exist; otherwise, the reason of the failure.</returns>
    Task<CrystalResult> DeleteAsync();
}
