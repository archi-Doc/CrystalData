// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

internal interface ICrystalInternal : ICrystal
{
    CrystalConfiguration OriginalCrystalConfiguration { get; }

    Waypoint Waypoint { get; }

    ulong LeadingJournalPosition { get; }

    /// <summary>
    /// Gets the journal position from which the records are necessary to restore the data in memory after a crash, or 0 if no record is necessary.
    /// </summary>
    ulong RequiredJournalPosition { get; }

    /// <summary>
    /// Keeps the records from an earlier position until the next save, because an older storage file depends on them.
    /// </summary>
    /// <param name="journalPosition">The journal position.</param>
    void RequireJournal(ulong journalPosition);

    /// <summary>
    /// Gets a value indicating whether the data was loaded from an older snapshot, because the latest one has been lost, and may lack changes in obsolete journal files.
    /// </summary>
    bool IsOutdated { get; }

    /// <summary>
    /// Gets a value indicating whether the data is the metadata of a storage, which is loaded before the journal is applied to it.
    /// </summary>
    bool IsMetadata { get; }

    /// <summary>
    /// Gets a value indicating whether some <c>RepeatableRead</c> collections in the data are closed, although the data could not be released. The background task completes the release.
    /// </summary>
    bool IsReleaseSuspended { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the loaded data includes the changes in the journal after an unclean shutdown, see <see cref="CrystalObjectBase.ReplayResult"/>.
    /// </summary>
    CrystalResult ReplayResult { get; set; }

    /// <summary>
    /// Reports that the latest data has been lost, and could not be restored completely, see <see cref="CrystalObjectBase.DataLossHandler"/>.
    /// </summary>
    /// <returns>A task that represents the operation.</returns>
    Task ReportDataLoss();

    void SetStorage(IStorage storage);

    /// <summary>
    /// Determines whether the crystal uses a storage, and is not being deleted.
    /// </summary>
    /// <param name="storage">The storage.</param>
    /// <returns><see langword="true"/> if the crystal saves its storage points in the storage.</returns>
    bool UsesStorage(IStorage storage);

    /// <summary>
    /// Determines whether an object is the data in memory. The caller must hold the lock of <see cref="StorageControl"/>, so that the data is not released at the same time.
    /// </summary>
    /// <param name="data">The object.</param>
    /// <returns><see langword="false"/> if the object has been released, or the crystal has been deleted. New storage points in it would not be saved.</returns>
    bool IsData(object data);

    /// <summary>
    /// Deletes the snapshots, but keeps the data in memory. It is not saved again until it is changed, or <see cref="RequestSave(bool)"/> is called.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason why a file could not be deleted.</returns>
    Task<CrystalResult> DeleteSnapshots();

    /// <summary>
    /// Requests the background task to save the data as soon as possible.
    /// </summary>
    /// <param name="isRequired">Whether to write a new snapshot even if the data has not been changed.</param>
    void RequestSave(bool isRequired = false);

    /// <summary>
    /// Ends the attempts to release the data after a cancellation or a failure. If the data is a <c>RepeatableRead</c> collection, it accepts writers again.
    /// </summary>
    void CancelRelease();

    /// <summary>
    /// Makes the data inaccessible if the journal could not be applied to it, or to the metadata of its storage. The next attempt to load the crystal continues the replay.
    /// </summary>
    /// <returns>A task that represents the operation.</returns>
    Task SuspendLoading();

    /// <summary>
    /// Determines whether the data in memory contains changes that are recorded in the journal, but not included in the latest snapshot. The data is serialized and compared.
    /// </summary>
    /// <returns><see langword="true"/> if there are such changes.</returns>
    bool HasUnsavedChanges();
}
