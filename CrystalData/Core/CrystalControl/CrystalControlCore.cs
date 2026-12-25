// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData.Internal;

namespace CrystalData;

public partial class CrystalControl
{
    private class CrystalControlCore : TaskCore<CrystalControlCore>
    {
        private const int IntervalInMilliseconds = 100;
        private const int SaveBatchSize = 32;
        private static readonly TimeSpan CleaningTime = TimeSpan.FromMilliseconds(50); // Per second

        private readonly CrystalControl crystalControl;
        private readonly StorageControl storageControl;
        private StorageObject?[] tempArray = new StorageObject?[SaveBatchSize];
        private ICrystalInternal[] tempArray2 = new ICrystalInternal[SaveBatchSize];

        public CrystalControlCore(ExecutionRoot root, CrystalControl crystalControl)
            : base(root.GetCrystalDataGroup(), Process, ExecutionCoreOptions.DelayedStart)
        {
            this.crystalControl = crystalControl;
            this.storageControl = crystalControl.StorageControl;
        }

        private static async Task Process(CrystalControlCore core)
        {
            var crystalControl = core.crystalControl;
            var storageControl = core.storageControl;
            var context = new StoreContext() { IsBackground = true, CancellationToken = core.CancellationToken, };
            var saveQueueContext = new StoreContext() { IsBackground = true, IncludesStorageObjects = true, FullSaveContext = context, CancellationToken = core.CancellationToken, };

            var isRemaining = false; // Whether the time was not sufficient to save all data that is due.
            while (core.CanContinue)
            {
                var timeUpdated = crystalControl.UpdateTime();
                var delayFlag = true;
                StoreContext.Current = context;

                if (storageControl.StorageReleaseRequired &&
                    await storageControl.ReleaseStorage(core.CancellationToken).ConfigureAwait(false))
                {// Releases storage when the memory usage limit is reached (waits if nothing can be released, e.g. all objects are locked).
                    delayFlag = false;
                }

                if (timeUpdated)
                {// Completes the releases that have been suspended, so that all collections accept writers again.
                    await storageControl.CompleteReleases(core.CancellationToken).ConfigureAwait(false);
                    await crystalControl.CompleteReleases(core.CancellationToken).ConfigureAwait(false);
                }

                if (timeUpdated || isRemaining)
                {// Processes the save queues.
                    StoreContext.Current = saveQueueContext;
                    isRemaining = await storageControl.ProcessSaveQueue(core.tempArray, crystalControl, core.CancellationToken).ConfigureAwait(false);
                    isRemaining |= await crystalControl.ProcessSaveQueue(core.tempArray2, core.CancellationToken).ConfigureAwait(false);
                    if (isRemaining)
                    {
                        delayFlag = false;
                    }
                }

                if (timeUpdated)
                {
                    await crystalControl.journalLimiter.Process().ConfigureAwait(false);
                    await crystalControl.CleanStorages(CleaningTime).ConfigureAwait(false);
                }

                if (delayFlag)
                {
                    await core.TryDelay(IntervalInMilliseconds).ConfigureAwait(false);
                }
            }
        }
    }
}
