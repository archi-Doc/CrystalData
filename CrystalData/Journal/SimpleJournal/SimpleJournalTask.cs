// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Journal;

public partial class SimpleJournal
{
    private class SimpleJournalTask : TaskCore
    {
        private readonly SimpleJournal simpleJournal;
        private readonly bool isMainOnly; // The backup is written by another task.
        private bool isFailed;

        public SimpleJournalTask(ExecutionRoot root, SimpleJournal simpleJournal, bool isMainOnly)
            : base(root.GetCrystalDataGroup(), Process, ExecutionCoreOptions.DelayedStart)
        {
            this.simpleJournal = simpleJournal;
            this.isMainOnly = isMainOnly;
        }

        private static async Task Process(object? parameter)
        {
            var core = (SimpleJournalTask)parameter!;
            while (await core.TryDelay(core.simpleJournal.SimpleJournalConfiguration.SaveIntervalInMilliseconds).ConfigureAwait(false))
            {
                await core.StoreJournal(true).ConfigureAwait(false);
            }

            await core.StoreJournal(false).ConfigureAwait(false);
        }

        private async Task StoreJournal(bool mergeBooks)
        {
            string? error = null;
            try
            {
                var result = this.isMainOnly
                    ? (await this.simpleJournal.StoreMainAsync(StorageTimeout, default).ConfigureAwait(false)).Result
                    : await this.simpleJournal.StoreJournalAsync(mergeBooks, default).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    error = result.ToString();
                }
            }
            catch (Exception ex)
            {// Keep the task running (subsequent records would not be saved).
                error = ex.Message;
            }

            if (error is null)
            {
                this.isFailed = false;
            }
            else if (!this.isFailed)
            {// The task is executed every second, so only the first of consecutive failures is reported.
                this.isFailed = true;
                this.simpleJournal.logger.GetWriter(LogLevel.Error)?.Write($"Failed to store the journal: {error}");
            }
        }
    }
}
