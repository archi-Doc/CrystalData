// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc;
using CrystalData.Internal;
using CrystalData.Journal;

namespace CrystalData;

public partial class CrystalControl
{
    /// <summary>
    /// Deletes the oldest journal files while the journal exceeds its capacity.<br/>
    /// Files are deleted only if all changes in them are included in the latest snapshots and storage files, so the data that is still based on them is saved first.
    /// </summary>
    private sealed class JournalLimiter
    {
        private const int MaximumIntervalInSeconds = 60;

        public JournalLimiter(CrystalControl crystalControl)
        {
            this.crystalControl = crystalControl;
        }

        #region FieldAndProperty

        private readonly CrystalControl crystalControl;
        private int nextTime; // System time in seconds
        private int intervalInSeconds = 1;
        private bool isWarned;

        #endregion

        /// <summary>
        /// Limits the journal in the background. This method is called every second, after the queued data has been saved.
        /// </summary>
        /// <returns>A task that represents the operation.</returns>
        public async Task Process()
        {
            if (this.crystalControl.SystemTimeInSeconds < this.nextTime ||
                this.crystalControl.Journal is not SimpleJournal journal ||
                !journal.TryGetExcess(out var excess))
            {
                return;
            }

            try
            {
                List<StorageObject>? unloadedObjects = default;
                if (!this.crystalControl.storeLock.TryEnter())
                {// All data is being saved.
                    return;
                }

                try
                {
                    if (!this.crystalControl.isTerminated)
                    {
                        unloadedObjects = await this.Limit(journal, excess, false, default).ConfigureAwait(false);
                    }
                }
                finally
                {
                    this.crystalControl.storeLock.Exit();
                }

                if (unloadedObjects is not null)
                {// Load them without the lock of the control. Objects that are locked by users are not waited for.
                    foreach (var x in unloadedObjects)
                    {
                        await x.CompleteReplay(false).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// Keep the background task running (it would stop saving and releasing everything).
                this.Postpone();
                this.crystalControl.Logger.GetWriter(LogLevel.Error)?.Write($"Failed to limit the journal: {ex.Message}");
            }
        }

        /// <summary>
        /// Saves the supplement, and limits the journal. The caller must hold <see cref="storeLock"/>, and all data must have been saved.
        /// </summary>
        /// <param name="isRip">Whether to mark the shutdown as clean.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        /// <returns>A task that represents the operation.</returns>
        public async Task StoreSupplement(bool isRip, CancellationToken cancellationToken)
        {
            if (this.crystalControl.Journal is not SimpleJournal journal)
            {
                await this.crystalControl.CrystalSupplement.Store(isRip).ConfigureAwait(false);
                return;
            }

            if (isRip)
            {// No record is necessary after a clean shutdown.
                var position = ((IJournal)journal).GetCurrentPosition();
                this.crystalControl.CrystalSupplement.SetObsoleteJournalPosition(position);
                await this.crystalControl.CrystalSupplement.Store(true).ConfigureAwait(false);
                await journal.DeleteExcess(position).ConfigureAwait(false);
                return;
            }

            await this.crystalControl.CrystalSupplement.Store(false).ConfigureAwait(false);
            if (this.crystalControl.preparationCompleted && journal.TryGetExcess(out var excess))
            {// Do not depend on the background task, since the application may exit without a clean shutdown.
                await this.Limit(journal, excess, true, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Deletes the files whose records are obsolete, and requests the data that prevents the deletion to be saved.
        /// </summary>
        /// <param name="journal">The journal.</param>
        /// <param name="excess">The files that exceed the capacity.</param>
        /// <param name="waitForIndex">Whether to read all necessary parts of the journal at once. Otherwise, the next part is read by the next call.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        /// <returns>The storage objects that must be loaded before they can be saved, or <see langword="null"/> if there are none.</returns>
        private async Task<List<StorageObject>?> Limit(SimpleJournal journal, SimpleJournal.Excess excess, bool waitForIndex, CancellationToken cancellationToken)
        {// Lock:storeLock
            if (!this.crystalControl.replayLock.TryEnter())
            {// The journal is being applied to the loaded crystals.
                return default;
            }

            try
            {
                if (this.crystalControl.RequiresReplay)
                {// The journal may contain the changes of crystals that have not been loaded.
                    if (!this.crystalControl.replayQueue.IsEmpty)
                    {
                        return default;
                    }

                    var obsoletePosition = this.crystalControl.CrystalSupplement.ObsoleteJournalPosition;
                    var startingPosition = BaseHelper.CircularMax(excess.Start, obsoletePosition);
                    while (this.crystalControl.indexedPosition.CircularCompareTo(startingPosition) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!await this.crystalControl.IndexJournal(journal, startingPosition).ConfigureAwait(false))
                        {
                            this.Warn(excess, CrystalDataHashed.Journal.Corrupted, string.Empty);
                            this.Postpone();
                            return default;
                        }

                        if (!waitForIndex)
                        {
                            return default;
                        }
                    }

                    if (excess.Start.CircularCompareTo(Waypoint.ValidJournalPosition) > 0 && excess.Start.CircularCompareTo(obsoletePosition) > 0)
                    {// Some files before the first one have been lost: they were not deleted because of the capacity.
                        this.crystalControl.AddLostRecords(obsoletePosition, excess.Start);
                    }
                }

                // Changes made from now on are recorded after the end of the excess, so only the existing ones are examined.
                var position = this.RequestSave(excess.End, out var unsavedCrystal, out var unloadedObjects);
                position = this.crystalControl.GetUnclaimedPosition(position);
                if (position.CircularCompareTo(excess.FirstEnd) >= 0)
                {
                    // The position must be saved before the files are deleted: otherwise the records would be regarded as lost.
                    this.crystalControl.CrystalSupplement.SetObsoleteJournalPosition(position);
                    await this.crystalControl.CrystalSupplement.Store(false).ConfigureAwait(false);
                    await journal.DeleteExcess(position).ConfigureAwait(false);
                }

                if (position.CircularCompareTo(excess.End) >= 0)
                {
                    this.nextTime = 0;
                    this.intervalInSeconds = 1;
                    this.isWarned = false;
                    return default;
                }

                if (unsavedCrystal is not null)
                {
                    this.Warn(excess, CrystalDataHashed.Journal.NotSaved, unsavedCrystal.DataType.FullName);
                }
                else
                {
                    this.Warn(excess, CrystalDataHashed.Journal.NotLoaded, string.Empty);
                }

                this.Postpone();
                return unloadedObjects;
            }
            finally
            {
                this.crystalControl.replayLock.Exit();
            }
        }

        /// <summary>
        /// Requests the background task to save the data whose latest snapshot or storage file does not include the changes before a journal position.
        /// </summary>
        /// <param name="journalPosition">The journal position.</param>
        /// <param name="unsavedCrystal">When this method returns, the crystal that requires the earliest records, or <see langword="null"/> if all changes have been saved.</param>
        /// <param name="unloadedObjects">When this method returns, the storage objects that must be loaded before they can be saved, or <see langword="null"/> if there are none.</param>
        /// <returns>The position before which all changes have been saved. It does not exceed the specified position.</returns>
        private ulong RequestSave(ulong journalPosition, out ICrystalInternal? unsavedCrystal, out List<StorageObject>? unloadedObjects)
        {// Lock:storeLock, replayLock
            unsavedCrystal = default;
            unloadedObjects = default;
            foreach (var x in this.crystalControl.GetStorageArray())
            {// A map requires the records from the earliest change of its storage objects, so they are saved before the map.
                if (x.StorageMap.CrystalObject is ICrystalInternal crystal && IsRequired(crystal.RequiredJournalPosition))
                {
                    this.crystalControl.StorageControl.RequestSave(x.StorageMap, journalPosition, ref unloadedObjects);
                }
            }

            var position = journalPosition;
            foreach (var x in this.crystalControl.crystals.GetCrystals(true))
            {
                var requiredPosition = x.RequiredJournalPosition;
                if (!IsRequired(requiredPosition))
                {
                    continue;
                }

                if (requiredPosition.CircularCompareTo(position) < 0)
                {
                    position = requiredPosition;
                    unsavedCrystal = x;
                }

                if (!x.IsMetadata || !this.crystalControl.RequiresReplay || this.crystalControl.claimedPlanes.Contains(x.Waypoint.Plane))
                {// Metadata must not be saved until the journal has been applied to it.
                    x.RequestSave();
                }
            }

            return position;

            bool IsRequired(ulong requiredPosition)
                => requiredPosition != 0 && requiredPosition.CircularCompareTo(journalPosition) < 0;
        }

        /// <summary>
        /// Postpones the next process, since some data has to be saved, or cannot be saved.
        /// </summary>
        private void Postpone()
        {
            this.nextTime = this.crystalControl.SystemTimeInSeconds + this.intervalInSeconds;
            this.intervalInSeconds = Math.Min(this.intervalInSeconds * 2, MaximumIntervalInSeconds);
        }

        /// <summary>
        /// Logs the reason once if the files cannot be deleted after several attempts, and the journal has become much larger than its capacity.
        /// </summary>
        private void Warn(in SimpleJournal.Excess excess, ulong hash, string? argument)
        {
            if (!this.isWarned && excess.IsDoubled && this.intervalInSeconds == MaximumIntervalInSeconds)
            {
                this.isWarned = true;
                this.crystalControl.Logger.GetWriter(LogLevel.Warning)?.Write(hash, argument ?? string.Empty);
            }
        }
    }
}
