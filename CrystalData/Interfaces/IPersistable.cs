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
    /// <see cref="StoreMode.ForceRelease"/> to wait until it can be released.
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
    /// Only this object is saved. To save the journal and the metadata of the storages, too, call <see cref="CrystalControl.Store(CancellationToken)"/>.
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
