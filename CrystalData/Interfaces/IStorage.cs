// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// A storage directory: the files of storage points, and their metadata. It is used by <see cref="StoragePoint{TData}"/>; applications usually do not call it.
/// </summary>
/// <remarks>
/// The files are identified by numbers. A number of 0 creates a new file, and returns its number by reference.
/// Failures are returned as <see cref="CrystalResult"/>, not thrown. The methods can be called by several threads.<br/>
/// The list of the files is saved by <c>StoreData()</c>, and its changes are recorded in the journal. Until one of them has been written, a crash can leave a new file that is not listed.
/// </remarks>
public interface IStorage : IPersistable
{
    /// <summary>
    /// Gets the number of versions that are kept for each storage point, see <see cref="StorageConfiguration.NumberOfHistoryFiles"/>.
    /// </summary>
    int NumberOfHistoryFiles { get; }

    /// <summary>
    /// Gets the metadata of the storage points.
    /// </summary>
    StorageMap StorageMap { get; }

    /// <summary>
    /// Gets the size of all files in bytes, including older versions.
    /// </summary>
    long StorageUsage { get; }

    /// <summary>
    /// Sets the maximum time to wait for a file operation.
    /// </summary>
    /// <param name="timeout">The timeout, or <see cref="Timeout.InfiniteTimeSpan"/> to wait without a limit.</param>
    void SetTimeout(TimeSpan timeout);

    /// <summary>
    /// Checks that the directory can be used, and loads the metadata. It is called by CrystalData, and can be called repeatedly.
    /// </summary>
    /// <param name="param">The context of the preparation.</param>
    /// <param name="storageConfiguration">The settings of the storage.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    Task<CrystalResult> PrepareAndCheck(PrepareParam param, StorageConfiguration storageConfiguration);

    /// <summary>
    /// Reads a file.
    /// </summary>
    /// <param name="fileId">The number of the file. It is set to 0 if the file does not exist.</param>
    /// <returns>The result and the data. Call <see cref="CrystalMemoryOwnerResult.Return"/> once after a success.</returns>
    Task<CrystalMemoryOwnerResult> GetAsync(ref ulong fileId);

    /// <summary>
    /// Starts to write a file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <param name="fileId">The number of the file, or 0 to create a new one. It receives the number of the file.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the data has been written, or the reason of the failure.</returns>
    CrystalResult PutAndForget(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared);

    /// <summary>
    /// Writes a file.
    /// </summary>
    /// <param name="fileId">The number of the file, or 0 to create a new one. It receives the number of the file.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    Task<CrystalResult> PutAsync(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared);

    /// <summary>
    /// Starts to delete a file, and returns without waiting. Failures are not reported.
    /// </summary>
    /// <param name="fileId">The number of the file. It is set to 0.</param>
    /// <returns><see cref="CrystalResult.Started"/>, which does not mean that the file has been deleted, or the reason of the failure.</returns>
    CrystalResult DeleteAndForget(ref ulong fileId);

    /// <summary>
    /// Deletes a file.
    /// </summary>
    /// <param name="fileId">The number of the file. It is set to 0.</param>
    /// <returns><see cref="CrystalResult.Success"/>, <see cref="CrystalResult.NotFound"/> if there is no such file, or the reason of the failure.</returns>
    Task<CrystalResult> DeleteAsync(ref ulong fileId);

    /// <summary>
    /// Deletes the whole storage directory and its backup, including the data of all crystals that use it. Only their data that is in memory is saved again.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    Task<CrystalResult> DeleteStorageAsync();

    /// <summary>
    /// Writes the number and the total size of the files to the console, for debugging.
    /// </summary>
    void Dump()
    {
    }

    /// <summary>
    /// Reads the data of a storage object, including a file that is no longer listed because only a part of the metadata was saved.
    /// </summary>
    /// <param name="fileId">The file identifier.</param>
    /// <param name="hash">The hash of the data.</param>
    /// <returns>The caller-owned data with the specified hash, or a failure.</returns>
    internal async Task<CrystalMemoryOwnerResult> GetObjectAsync(ulong fileId, ulong hash)
    {
        var result = await this.GetAsync(ref fileId).ConfigureAwait(false);
        if (result.IsSuccess && FarmHash.Hash64(result.Data.Span) != hash)
        {
            result.Return();
            return new(CrystalResult.CorruptedData);
        }

        return result;
    }

    /// <summary>
    /// Writes the data of a storage object to a new file. Call <see cref="CommitFile(ulong)"/> after the location of the file has been recorded.
    /// </summary>
    /// <param name="fileId">When this method returns, the file identifier.</param>
    /// <param name="dataToBeShared">The data. Do not change the bytes until the operation has completed.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    internal Task<CrystalResult> PutObjectAsync(out ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        fileId = 0;
        return this.PutAsync(ref fileId, dataToBeShared);
    }

    /// <summary>
    /// Determines whether a file is in the index. A new file is not, if all files have been deleted since it was added.
    /// </summary>
    /// <param name="fileId">The file identifier.</param>
    /// <returns><see langword="true"/> if the storage contains the file.</returns>
    internal bool HasFile(ulong fileId)
        => true;

    /// <summary>
    /// Adds a file that was written by <see cref="PutObjectAsync(out ulong, BytePool.RentedReadOnlyMemory)"/> to the saved index. It has no effect on other files.
    /// </summary>
    /// <param name="fileId">The file identifier.</param>
    internal void CommitFile(ulong fileId)
    {
    }

    /// <summary>
    /// Adds a new file to the index. The data is written later by <see cref="PutAsync(ref ulong, BytePool.RentedReadOnlyMemory)"/>.
    /// </summary>
    /// <param name="size">The size of the data in bytes.</param>
    /// <returns>The file identifier, or 0 if the storage is not available.</returns>
    internal ulong ReserveFile(int size)
        => 0;

    /// <summary>
    /// Deletes a file that is not referenced by the storage map in memory. The deletion is postponed while the persisted metadata may refer to the file.
    /// </summary>
    /// <param name="fileId">The file identifier.</param>
    internal void DeleteObsoleteFile(ulong fileId)
        => this.DeleteAndForget(ref fileId);

    /// <summary>
    /// Prevents the files that are not listed in the metadata from being deleted, since the metadata does not match the files, or some data has been lost.
    /// </summary>
    /// <returns>A task that represents the operation.</returns>
    internal Task KeepUnlistedFiles()
        => Task.CompletedTask;

    /// <summary>
    /// Deletes the obsolete files that are not referenced once the journal has been saved.
    /// </summary>
    /// <param name="journalPosition">The records before this position have been saved.</param>
    internal void DeleteObsoleteFiles(ulong journalPosition)
    {
    }

    /// <summary>
    /// Called with the lock of the storage map held, immediately before the map is serialized.
    /// </summary>
    internal void BeginStoringMap()
    {
    }

    /// <summary>
    /// Called after the map serialized following <see cref="BeginStoringMap"/> has been saved.
    /// </summary>
    internal void EndStoringMap()
    {
    }
}
