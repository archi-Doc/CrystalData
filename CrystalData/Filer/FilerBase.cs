// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1124 // Do not use regions

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CrystalData.Filer;

/// <summary>
/// The base class for implementations of <see cref="IFiler"/>. It queues the operations, and keeps the order of the operations on the same path.
/// </summary>
/// <remarks>A derived class implements <c>ProcessJobAsync()</c>, which executes one <see cref="FilerWork"/>, and <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/>.</remarks>
public abstract class FilerBase : ReusableJobWorker<FilerWork>, IFiler
{
    /// <summary>
    /// Completes when the operations that were in the queue have been completed.
    /// </summary>
    /// <param name="numberOfPaths">The number of paths with operations in the queue.</param>
    internal sealed class Flush(int numberOfPaths) : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private int remainingPaths = numberOfPaths; // Lock:queueLock

        public void CompletePath()
        {
            if (--this.remainingPaths == 0)
            {
                this.SetResult();
            }
        }
    }

    /// <summary>
    /// The number of operations that are executed at the same time.
    /// </summary>
    public const int DefaultConcurrentTasks = 4;

    private const int MaxDeletionAttempts = 3;

    /// <summary>
    /// Initializes a new instance of the <see cref="FilerBase"/> class, with paths that are compared by case.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    /// <param name="poolCapacity">The number of <see cref="FilerWork"/> objects to keep for reuse.</param>
    public FilerBase(ExecutionRoot root, int poolCapacity = 32)
        : this(root, poolCapacity, StringComparer.Ordinal)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FilerBase"/> class.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    /// <param name="poolCapacity">The number of <see cref="FilerWork"/> objects to keep for reuse.</param>
    /// <param name="pathComparer">The comparer that determines whether two paths are the same file.</param>
    protected FilerBase(ExecutionRoot root, int poolCapacity, StringComparer pathComparer)
        : base(root.GetCrystalDataGroup(), null, poolCapacity)
    {
        this.MaxConcurrentTasks = DefaultConcurrentTasks;
        this.pathToLastWork = new(pathComparer);
    }

    /// <summary>
    /// Returns the name of the filer.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"FilerBase";

    #region FieldAndProperty

    bool IFiler.SupportsPartialWrite => true;

    /// <summary>
    /// Gets or sets the control, which is set by <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/>.
    /// </summary>
    protected CrystalControl? CrystalControl { get; set; }

    private readonly Lock queueLock = new();
    private readonly Dictionary<string, FilerWork> pathToLastWork; // Lock:queueLock The last operation of each path in the queue.

    #endregion

    /// <summary>
    /// Queues an operation. It is executed after the operations on the same path that were queued before.
    /// </summary>
    /// <param name="work">The operation, which has been initialized and not been queued yet.</param>
    /// <exception cref="InvalidOperationException">The operation has already been queued.</exception>
    public new void Add(FilerWork work)
    {
        var queuePath = this.GetQueuePath(work.Path);
        using (this.queueLock.EnterScope())
        {
            if (work.IsQueued || work.State != ReusableJobState.Initial)
            {
                throw new InvalidOperationException("A filer job can only be queued once before it is returned and initialized again.");
            }

            work.QueuePath = queuePath;
            work.IsQueued = true;
            ref var lastWork = ref CollectionsMarshal.GetValueRefOrAddDefault(this.pathToLastWork, queuePath, out _);
            var previous = lastWork;
            lastWork = work;
            if (previous is not null)
            {
                previous.NextWork = work;
            }
            else
            {
                base.Add(work);
            }
        }
    }

    async Task<CrystalResult> IFiler.PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
    {
        throw new NotImplementedException();
    }

    async Task IFiler.FlushAsync(bool terminate)
    {
        await this.WaitForQueuedWorks().ConfigureAwait(false);
        if (terminate)
        {
            this.Dispose();
        }
    }

    CrystalResult IFiler.WriteAndForget(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate)
    {
        if (!((IFiler)this).SupportsPartialWrite && (offset != 0 || !truncate))
        {// Not supported
            return CrystalResult.NoPartialWriteSupport;
        }

        var job = this.Rent(ReusableJobOptions.ReturnToPoolOnCompletion);
        job.Initialize(path, offset, dataToBeShared, truncate);
        this.Add(job);
        return CrystalResult.Started;
    }

    CrystalResult IFiler.DeleteAndForget(string path)
    {
        var job = this.Rent(ReusableJobOptions.ReturnToPoolOnCompletion);
        job.Initialize(FilerWork.WorkType.Delete, path);
        this.Add(job);
        return CrystalResult.Started;
    }

    Task<CrystalMemoryOwnerResult> IFiler.ReadAsync(string path, long offset, int length, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(path, offset, length);
        this.Add(job);
        return this.WaitForDataAsync(job, timeout).AsTask();
    }

    Task<CrystalResult> IFiler.WriteAsync(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, TimeSpan timeout, bool truncate)
    {
        if (!((IFiler)this).SupportsPartialWrite && (offset != 0 || !truncate))
        {// Not supported
            return Task.FromResult(CrystalResult.NoPartialWriteSupport);
        }

        var job = this.Rent();
        job.Initialize(path, offset, dataToBeShared, truncate);
        this.Add(job);
        return this.WaitForResultAsync(job, timeout).AsTask();
    }

    Task<CrystalResult> IFiler.DeleteAsync(string path, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(FilerWork.WorkType.Delete, path);
        this.Add(job);
        return this.WaitForResultAsync(job, timeout).AsTask();
    }

    async Task<CrystalResult> IFiler.DeleteDirectoryAsync(string path, bool recursive, TimeSpan timeout)
    {
        var startingTime = Stopwatch.GetTimestamp();
        var remainingTime = timeout;
        for (var i = 1; true; i++)
        {
            // The operations on the files in the directory have other paths, so the deletion is queued after they have been completed. The ones that are queued from now on do not delay the deletion.
            var flush = this.WaitForQueuedWorks();
            await flush.WaitAsync(remainingTime).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!flush.IsCompleted)
            {// Timeout
                return CrystalResult.Aborted;
            }

            if (timeout != Timeout.InfiniteTimeSpan)
            {
                remainingTime = timeout - Stopwatch.GetElapsedTime(startingTime);
                remainingTime = remainingTime < TimeSpan.Zero ? TimeSpan.Zero : remainingTime;
            }

            var job = this.Rent();
            job.Initialize(recursive ? FilerWork.WorkType.DeleteDirectory : FilerWork.WorkType.DeleteEmptyDirectory, path);
            this.Add(job);
            var result = await this.WaitForResultAsync(job, remainingTime).ConfigureAwait(false);
            if (result != CrystalResult.FileOperationError || !recursive || i >= MaxDeletionAttempts)
            {
                return result;
            }

            // Another thread may have written a file in the directory at the same time (e.g. a background save). The next attempt waits for it.
        }
    }

    async Task<List<PathInformation>> IFiler.ListAsync(string path, TimeSpan timeout)
        => (await ((IFiler)this).TryListAsync(path, timeout).ConfigureAwait(false)).List;

    async Task<(CrystalResult Result, List<PathInformation> List)> IFiler.TryListAsync(string path, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(FilerWork.WorkType.List, path);
        this.Add(job);
        if (!await this.WaitForJobAsync(job, timeout).ConfigureAwait(false))
        {
            return (CrystalResult.Aborted, new());
        }

        var result = (job.Result, job.OutputObject as List<PathInformation> ?? new());
        job.OutputObject = null;
        this.Return(job);
        return result;
    }

    /// <summary>
    /// Gets the text that identifies a file. Operations with the same text are executed in order.
    /// </summary>
    /// <param name="path">The path of the operation.</param>
    /// <returns>The identifying text. The default implementation returns the path itself.</returns>
    protected virtual string GetQueuePath(string path)
        => path;

    /// <inheritdoc/>
    protected override void OnJobFinished(FilerWork job)
    {
        job.ReturnWriteData(); // Also release writes aborted before their processor starts.
        if (job.State == ReusableJobState.Aborted)
        {
            job.Result = CrystalResult.Aborted;
        }

        using (this.queueLock.EnterScope())
        {
            if (job.Flushes is { } flushes)
            {
                job.Flushes = null;
                foreach (var x in flushes)
                {
                    x.CompletePath();
                }
            }

            var next = job.NextWork;
            job.NextWork = null;
            if (next is null)
            {
                this.pathToLastWork.Remove(job.QueuePath);
            }
            else if (!this.CanContinue)
            {
                this.pathToLastWork.Remove(job.QueuePath);
                while (next is not null)
                {// Aborting a long queue must not recursively finish its entire chain.
                    var following = next.NextWork;
                    next.NextWork = null;
                    base.Add(next);
                    next = following;
                }
            }
            else
            {
                base.Add(next); // Keep an outstanding worker job until the entire path queue is drained.
            }
        }
    }

    /// <summary>
    /// Waits until the operations in the queue have been completed. The ones that are queued from now on are not waited for, since the queue may never be empty.
    /// </summary>
    private Task WaitForQueuedWorks()
    {
        using (this.queueLock.EnterScope())
        {
            if (this.pathToLastWork.Count == 0)
            {
                return Task.CompletedTask;
            }

            var flush = new Flush(this.pathToLastWork.Count);
            foreach (var x in this.pathToLastWork.Values)
            {
                (x.Flushes ??= new()).Add(flush);
            }

            return flush.Task;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<CrystalMemoryOwnerResult> WaitForDataAsync(FilerWork job, TimeSpan timeout)
    {
        if (!await this.WaitForJobAsync(job, timeout).ConfigureAwait(false))
        {
            return new(CrystalResult.Aborted); // Timeout
        }

        var result = new CrystalMemoryOwnerResult(job.Result, job.ReadData.ReadOnly);
        job.ReadData = default; // Transfer ownership to the caller before reusing the job.
        this.Return(job);
        return result;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<CrystalResult> WaitForResultAsync(FilerWork job, TimeSpan timeout)
    {
        if (!await this.WaitForJobAsync(job, timeout).ConfigureAwait(false))
        {
            return CrystalResult.Aborted;
        }

        var result = job.Result;
        this.Return(job);
        return result;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> WaitForJobAsync(FilerWork job, TimeSpan timeout)
    {
        try
        {
            var wait = job.WaitAsync(timeout);
            await wait.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (wait.IsCompletedSuccessfully)
            {
                return true;
            }
        }
        catch
        {
            _ = this.ReturnAbandonedJobAsync(job);
            throw;
        }

        _ = this.ReturnAbandonedJobAsync(job);
        return false;
    }

    private async Task ReturnAbandonedJobAsync(FilerWork job)
    {
        await job.Task.ConfigureAwait(false);
        job.ReadData = job.ReadData.Return();
        job.OutputObject = null;
        this.Return(job);
    }
}
