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
        private StorageObject[] tempArray = new StorageObject[SaveBatchSize];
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
            StoreContext.Current = new() { IsBackground = true, CancellationToken = core.CancellationToken, };

            while (core.CanContinue)
            {
                var timeUpdated = crystalControl.UpdateTime();
                var delayFlag = true;

                if (storageControl.StorageReleaseRequired &&
                    await storageControl.ReleaseStorage(core.CancellationToken).ConfigureAwait(false))
                {// Releases storage when the memory usage limit is reached (waits if nothing can be released, e.g. all objects are locked).
                    delayFlag = false;
                }

                if (timeUpdated)
                {
                    if (await storageControl.ProcessSaveQueue(core.tempArray, crystalControl, core.CancellationToken).ConfigureAwait(false))
                    {// Processes the save queue.
                        delayFlag = false;
                    }

                    if (await crystalControl.ProcessSaveQueue(core.tempArray2, core.CancellationToken).ConfigureAwait(false))
                    {// Processes the save queue.
                        delayFlag = false;
                    }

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
