// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// An object that can be saved: a crystal, a storage, or the journal.
/// </summary>
public interface IPersistable
{
    /// <summary>
    /// Gets the type of the data.
    /// </summary>
    Type DataType { get; }

    /// <summary>
    /// Saves the data now, and optionally removes it from memory.
    /// </summary>
    /// <param name="storeMode">
    /// <see cref="StoreMode.StoreOnly"/> to keep the data in memory,
    /// <see cref="StoreMode.TryRelease"/> to release it if it is not in use, or
    /// <see cref="StoreMode.ForceRelease"/> to wait for locked storage points, and to release it even if a <c>RepeatableRead</c> collection has a writer. Changes that the writer commits later are lost.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the data was saved, or has not changed since the last save.<br/>
    /// <see cref="CrystalResult.NotPrepared"/>: the data has not been loaded.
    /// <see cref="CrystalResult.Deleted"/>: the data has been deleted.
    /// <see cref="CrystalResult.DataIsLocked"/> or <see cref="CrystalResult.DataIsObsolete"/>: the data was not released.
    /// Otherwise, the data was not saved, for example <see cref="CrystalResult.FileOperationError"/>.
    /// </returns>
    /// <remarks>
    /// Always check the result. After a failure, a crystal is saved again after <see cref="CrystalOptions.SaveDelay"/>.<br/>
    /// Release the locks and dispose the scopes of the data before you await this method. Otherwise, it waits forever.<br/>
    /// A crystal is saved with its storage points, except those of the objects in a <c>Serializable</c> collection. The journal and the metadata of the storage, which are needed to find new files of storage points after a crash, are not always saved. To save everything, call <see cref="CrystalControl.Store(CancellationToken)"/>.<br/>
    /// After a release, get the data of a crystal again. The result is <see cref="CrystalResult.DataIsLocked"/> if the data is changed all the time, or if a <c>RepeatableRead</c> collection in it has a writer.
    /// If this collection is a member of the data, the background task completes the release after the writer has finished. Data that is registered as a singleton is not released.
    /// </remarks>
    /// <exception cref="IOException">The data of a storage point cannot be saved.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    Task<CrystalResult> StoreData(StoreMode storeMode = StoreMode.StoreOnly, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the journal to each history file, and compares the result with the next one. This method is for tests.
    /// </summary>
    /// <returns><see langword="true"/> if all of them are equal, or if there is nothing to compare; otherwise, <see langword="false"/>.</returns>
    Task<bool> TestJournal();
}
