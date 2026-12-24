// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1124 // Do not use regions

using System.Runtime.CompilerServices;

namespace CrystalData.Filer;

/// <summary>
/// The base class for implementations of <see cref="IFiler"/>. It queues the operations, and keeps the order of the operations on the same path.
/// </summary>
/// <remarks>A derived class implements <c>ProcessJobAsync()</c>, which executes one <see cref="FilerWork"/>, and <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/>.</remarks>
public abstract class FilerBase : ReusableJobWorker<FilerWork>, IFiler
{
    /// <summary>
    /// The number of operations that are executed at the same time.
    /// </summary>
    public const int DefaultConcurrentTasks = 4;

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
    private readonly Dictionary<string, FilerWork> pathToLastWork;

    #endregion

    /// <summary>
    /// Queues an operation. It is executed after the operations on the same path that were queued before.
    /// </summary>
    /// <param name="work">The operation, which has been initialized and not been queued yet.</param>
    /// <returns>A completed task. The operation itself has not been completed.</returns>
    /// <exception cref="InvalidOperationException">The operation has already been queued.</exception>
    public new Task Add(FilerWork work)
    {
        using (this.queueLock.EnterScope())
        {
            if (work.IsQueued || work.State != ReusableJobState.Initial)
            {
                throw new InvalidOperationException("A filer job can only be queued once before it is returned and initialized again.");
            }

            work.QueuePath = this.GetQueuePath(work.Path);
            work.IsQueued = true;
            if (this.pathToLastWork.TryGetValue(work.QueuePath, out var previous))
            {
                previous.NextWork = work;
                this.pathToLastWork[work.QueuePath] = work;
            }
            else
            {
                this.pathToLastWork.Add(work.QueuePath, work);
                base.Add(work);
            }
        }

        return Task.CompletedTask;
    }

    async Task<CrystalResult> IFiler.PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
    {
        throw new NotImplementedException();
    }

    async Task IFiler.FlushAsync(bool terminate)
    {
        await this.WaitForCompletionAsync().ConfigureAwait(false);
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
        _ = this.Add(job);
        return CrystalResult.Started;
    }

    CrystalResult IFiler.DeleteAndForget(string path)
    {
        var job = this.Rent(ReusableJobOptions.ReturnToPoolOnCompletion);
        job.Initialize(FilerWork.WorkType.Delete, path);
        _ = this.Add(job);
        return CrystalResult.Started;
    }

    async Task<CrystalMemoryOwnerResult> IFiler.ReadAsync(string path, long offset, int length, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(path, offset, length);
        await this.Add(job).ConfigureAwait(false);
        if (!await this.WaitForJobAsync(job, timeout).ConfigureAwait(false))
        {
            return new(CrystalResult.Aborted); // Timeout
        }

        var result = new CrystalMemoryOwnerResult(job.Result, job.ReadData.ReadOnly);
        job.ReadData = default; // Transfer ownership to the caller before reusing the job.
        this.Return(job);
        return result;
    }

    async Task<CrystalResult> IFiler.WriteAsync(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, TimeSpan timeout, bool truncate)
    {
        if (!((IFiler)this).SupportsPartialWrite && (offset != 0 || !truncate))
        {// Not supported
            return CrystalResult.NoPartialWriteSupport;
        }

        var job = this.Rent();
        job.Initialize(path, offset, dataToBeShared, truncate);
        await this.Add(job).ConfigureAwait(false);
        return await this.WaitForResultAsync(job, timeout).ConfigureAwait(false);
    }

    async Task<CrystalResult> IFiler.DeleteAsync(string path, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(FilerWork.WorkType.Delete, path);
        await this.Add(job).ConfigureAwait(false);
        return await this.WaitForResultAsync(job, timeout).ConfigureAwait(false);
    }

    async Task<CrystalResult> IFiler.DeleteDirectoryAsync(string path, bool recursive, TimeSpan timeout)
    {
        var workType = recursive ? FilerWork.WorkType.DeleteDirectory : FilerWork.WorkType.DeleteEmptyDirectory;
        var job = this.Rent();
        job.Initialize(workType, path);
        await this.Add(job).ConfigureAwait(false);
        return await this.WaitForResultAsync(job, timeout).ConfigureAwait(false);
    }

    async Task<List<PathInformation>> IFiler.ListAsync(string path, TimeSpan timeout)
        => (await ((IFiler)this).TryListAsync(path, timeout).ConfigureAwait(false)).List;

    async Task<(CrystalResult Result, List<PathInformation> List)> IFiler.TryListAsync(string path, TimeSpan timeout)
    {
        var job = this.Rent();
        job.Initialize(FilerWork.WorkType.List, path);
        await this.Add(job).ConfigureAwait(false);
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
