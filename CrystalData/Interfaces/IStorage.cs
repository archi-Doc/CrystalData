// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Defines auxiliary object storage used by structural data and <see cref="StoragePoint{TData}"/>.
/// </summary>
public interface IStorage : IPersistable
{
    int NumberOfHistoryFiles { get; }

    StorageMap StorageMap { get; }

    long StorageUsage { get; }

    void SetTimeout(TimeSpan timeout);

    /// <summary>
    /// Prepare the storage.<br/>
    /// This method may be called multiple times.
    /// </summary>
    /// <param name="param"><see cref="PrepareParam"/>.</param>
    /// <param name="storageConfiguration"><see cref="StorageConfiguration"/>.</param>
    /// <returns><see cref="CrystalResult"/>.</returns>
    Task<CrystalResult> PrepareAndCheck(PrepareParam param, StorageConfiguration storageConfiguration);

    Task<CrystalMemoryOwnerResult> GetAsync(ref ulong fileId);

    CrystalResult PutAndForget(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared);

    Task<CrystalResult> PutAsync(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared);

    CrystalResult DeleteAndForget(ref ulong fileId);

    Task<CrystalResult> DeleteAsync(ref ulong fileId);

    Task<CrystalResult> DeleteStorageAsync();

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
    /// Deletes a file that is not referenced by the storage map in memory. The deletion is postponed while the persisted metadata may refer to the file.
    /// </summary>
    /// <param name="fileId">The file identifier.</param>
    internal void DeleteObsoleteFile(ulong fileId)
        => this.DeleteAndForget(ref fileId);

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
