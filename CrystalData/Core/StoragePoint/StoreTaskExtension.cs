// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Unload;

internal static class StoreTaskExtension
{
    // Most locks are released immediately (e.g. a storage point is being saved), so the interval is extended gradually.
    private const int MinimumRetryIntervalInMilliseconds = 10;
    private const int MaximumRetryIntervalInMilliseconds = 1_000;

    public static async Task StoreTask(CrystalControl crystalControl, ReleaseTask.GoshujinClass goshujin, StoreMode storeMode, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delay = await ProcessGoshujin(crystalControl, goshujin, storeMode, cancellationToken).ConfigureAwait(false);
            if (delay == TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Processes the tasks until no task is left, or the remaining tasks wait for a retry.
    /// </summary>
    /// <returns>The time until the next retry, or zero if there is no task.</returns>
    private static async Task<TimeSpan> ProcessGoshujin(CrystalControl crystalControl, ReleaseTask.GoshujinClass goshujin, StoreMode storeMode, CancellationToken cancellationToken)
    {
        ReleaseTask? task;
        DateTime utc;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            utc = DateTime.UtcNow;
            using (goshujin.LockObject.EnterScope())
            {
                task = goshujin.NextProcessChain.First;
                if (task is null)
                {// No remaining tasks.
                    return TimeSpan.Zero;
                }

                if (task.NextProcess > utc)
                {// A timer has a resolution of milliseconds.
                    return task.NextProcess - utc + TimeSpan.FromMilliseconds(1);
                }

                task.Goshujin = null;
            }

            if (task.FirstProcessed == default)
            {
                task.FirstProcessed = utc;
            }

            if (storeMode == StoreMode.StoreOnly)
            {// Store only
                CheckResult(await task.PersistableObject.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false), task);
            }
            else if (storeMode == StoreMode.ForceRelease ||
                (utc - task.FirstProcessed) > crystalControl.Options.TimeoutUntilForcedRelease)
            {// Force release
                CheckResult(await task.PersistableObject.StoreData(StoreMode.ForceRelease, cancellationToken).ConfigureAwait(false), task);
                crystalControl.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Unload.ForceUnloaded, task.PersistableObject.DataType.FullName!);
            }
            else
            {// Try release
                var result = await task.PersistableObject.StoreData(StoreMode.TryRelease, cancellationToken).ConfigureAwait(false);
                if (result == CrystalResult.DataIsLocked)
                {
                    if (task.RetryInterval >= MaximumRetryIntervalInMilliseconds)
                    {
                        crystalControl.Logger.GetWriter(LogLevel.Warning)?.Write(CrystalDataHashed.Unload.Locked, task.PersistableObject.DataType.FullName!);
                    }

                    task.RetryInterval = Math.Clamp(task.RetryInterval * 2, MinimumRetryIntervalInMilliseconds, MaximumRetryIntervalInMilliseconds);
                    using (goshujin.LockObject.EnterScope())
                    {
                        task.NextProcess = DateTime.UtcNow + TimeSpan.FromMilliseconds(task.RetryInterval);
                        task.Goshujin = goshujin;
                    }
                }
                else
                {
                    CheckResult(result, task);
                    crystalControl.Logger.GetWriter(LogLevel.Information)?.Write(CrystalDataHashed.Unload.Unloaded, task.PersistableObject.DataType.FullName!);
                }
            }
        }
    }

    private static void CheckResult(CrystalResult result, ReleaseTask task)
    {
        if (result != CrystalResult.Success && result != CrystalResult.NotPrepared && result != CrystalResult.Deleted)
        {
            throw new IOException($"Failed to store {task.PersistableObject.DataType.FullName}: {result}.");
        }
    }
}

[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
internal partial class ReleaseTask
{
    public ReleaseTask(IPersistable persistableObject)
    {
        this.PersistableObject = persistableObject;
    }

    #region FieldAndProperty

    public IPersistable PersistableObject { get; }

    public DateTime FirstProcessed { get; set; }

    [Link(Primary = true, Type = ChainType.Ordered)]
    public DateTime NextProcess { get; set; }

    public int RetryInterval { get; set; }

    #endregion
}
