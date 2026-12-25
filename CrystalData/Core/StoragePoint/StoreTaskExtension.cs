// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace CrystalData.Unload;

internal static class StoreTaskExtension
{
    // Most locks are released immediately (e.g. a storage point is being saved), so the interval is extended gradually.
    private const int MinimumRetryIntervalInMilliseconds = 10;
    private const int MaximumRetryIntervalInMilliseconds = 1_000;

    /// <summary>
    /// Saves the objects, and releases them if requested. An object that cannot be saved does not prevent the others from being saved.
    /// </summary>
    /// <param name="crystalControl">The control.</param>
    /// <param name="goshujin">The objects. Several methods can process them at the same time.</param>
    /// <param name="storeMode"><see cref="StoreMode.StoreOnly"/>, or <see cref="StoreMode.TryRelease"/> to release the objects, by force after <see cref="CrystalOptions.TimeoutUntilForcedRelease"/>.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when no object is left.</returns>
    /// <exception cref="IOException">Some objects could not be saved.</exception>
    public static async Task StoreTask(CrystalControl crystalControl, ReleaseTask.GoshujinClass goshujin, StoreMode storeMode, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? exception = default;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var delay = await ProcessGoshujin(crystalControl, goshujin, storeMode, cancellationToken).ConfigureAwait(false);
                if (delay == TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// The object has been removed. Continue with the others, and report the first failure at the end.
                exception ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        exception?.Throw();
    }

    /// <summary>
    /// Processes the tasks until no task is left, or the remaining tasks wait for a retry.
    /// </summary>
    /// <returns>The time until the next retry, or zero if there is no task.</returns>
    private static async Task<TimeSpan> ProcessGoshujin(CrystalControl crystalControl, ReleaseTask.GoshujinClass goshujin, StoreMode storeMode, CancellationToken cancellationToken)
    {
        ReleaseTask? task;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var time = GetTime();
            using (goshujin.LockObject.EnterScope())
            {
                task = goshujin.NextProcessChain.First;
                if (task is null)
                {// No remaining tasks.
                    return TimeSpan.Zero;
                }

                if (task.NextProcess > time)
                {// A timer has a resolution of milliseconds.
                    return task.NextProcess - time + TimeSpan.FromMilliseconds(1);
                }

                task.Goshujin = null;
            }

            if (task.FirstProcessed == default)
            {
                task.FirstProcessed = time;
            }

            if (storeMode == StoreMode.StoreOnly)
            {// Store only
                CheckResult(await task.PersistableObject.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false), task);
            }
            else if ((time - task.FirstProcessed) > crystalControl.Options.TimeoutUntilForcedRelease)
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
                        task.NextProcess = GetTime() + TimeSpan.FromMilliseconds(task.RetryInterval);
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

    /// <summary>
    /// Gets a time that is not affected by corrections of the system clock. Otherwise, a lock could be ignored too early.
    /// </summary>
    private static TimeSpan GetTime()
        => Stopwatch.GetElapsedTime(0);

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

    public TimeSpan FirstProcessed { get; set; }

    [Link(Primary = true, Type = ChainType.Ordered)]
    public TimeSpan NextProcess { get; set; }

    public int RetryInterval { get; set; }

    #endregion
}
