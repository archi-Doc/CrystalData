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
    /// Gets a value indicating whether the data was loaded from an older snapshot, because the latest one has been lost.
    /// </summary>
    bool IsOutdated { get; }

    /// <summary>
    /// Gets a value indicating whether the data is the metadata of a storage, which is loaded before the journal is applied to it.
    /// </summary>
    bool IsMetadata { get; }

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
    /// Requests the background task to save the data as soon as possible.
    /// </summary>
    /// <param name="isRequired">Whether to write a new snapshot even if the data has not been changed.</param>
    void RequestSave(bool isRequired = false);

    /// <summary>
    /// Makes the data inaccessible if the journal could not be applied to it, or to the metadata of its storage. The next attempt to load the crystal continues the replay.
    /// </summary>
    /// <returns>A task that represents the operation.</returns>
    Task SuspendLoading();
}
