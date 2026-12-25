// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using Arc.Collections;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using Xunit;

namespace xUnitTest.CrystalDataTest;

public class FilerQueueRegressionTest
{
    [Fact]
    public async Task MissingFileIsDistinguishedFromReadErrors()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new LocalFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var missing = await raw.ReadAsync(Path.Combine(directory, "missing"), 0, -1);
            Assert.Equal(CrystalResult.NotFound, missing.Result);
            missing.Return();
            missing = await raw.ReadAsync(Path.Combine(directory, "missing", "file"), 0, -1);
            Assert.Equal(CrystalResult.NotFound, missing.Result);
            missing.Return();
            var unreadable = await raw.ReadAsync(directory, 0, -1);
            Assert.Equal(CrystalResult.FileOperationError, unreadable.Result);
            unreadable.Return();
        }
        finally
        {
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task QueuedOperationTimeoutIncludesWaitingForTheSamePath()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var path = Path.Combine(directory, "data");
            var first = raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([1]));
            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var second = raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([2]), TimeSpan.FromMilliseconds(20));
            Assert.Equal(CrystalResult.Aborted, await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            filer.Release.TrySetResult();
            Assert.Equal(CrystalResult.Success, await first);
            await raw.FlushAsync(false);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task FlushDrainsFireAndForgetOperationsInSubmissionOrder()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var path = Path.Combine(directory, "data");
            for (var i = 0; i < 64; i++)
            {
                Assert.Equal(CrystalResult.Started, raw.WriteAndForget(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([(byte)i])));
            }

            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var flush = raw.FlushAsync(true);
            Assert.False(flush.IsCompleted);
            filer.Release.TrySetResult();
            await flush.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(Enumerable.Range(0, 64).Select(x => (byte)x), filer.WrittenValues);
            Assert.Equal(new byte[] { 63 }, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task EquivalentLocalPathsShareTheSameQueue()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var path = Path.Combine(directory, "data");
            var first = raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([1]));
            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var alias = Path.Combine(directory, ".", "data");
            if (OperatingSystem.IsWindows())
            {
                alias = alias.ToUpperInvariant();
            }

            var second = raw.WriteAsync(alias, 0, BytePool.RentedReadOnlyMemory.CreateFrom([2]));
            Assert.False(second.IsCompleted);
            filer.Release.TrySetResult();
            Assert.All(await Task.WhenAll(first, second), result => Assert.Equal(CrystalResult.Success, result));
            Assert.Equal(new byte[] { 1, 2 }, filer.WrittenValues);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DirectoryIsDeletedAfterTheQueuedOperations()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var target = Path.Combine(directory, "target");
            for (var i = 0; i < 3; i++)
            {// The second and the third operation wait for the first one.
                raw.WriteAndForget(Path.Combine(target, "data"), 0, BytePool.RentedReadOnlyMemory.CreateFrom([(byte)i,]));
            }

            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(CrystalResult.Aborted, await raw.DeleteDirectoryAsync(target, true, TimeSpan.FromMilliseconds(20)));
            var deletion = raw.DeleteDirectoryAsync(target, true);
            filer.Release.TrySetResult();
            Assert.Equal(CrystalResult.Success, await deletion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            await raw.FlushAsync(false);
            Assert.Equal(new byte[] { 0, 1, 2, }, filer.WrittenValues);
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DirectoryIsNotDeletedIfTheQueuedOperationsDoNotReturn()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var target = Directory.CreateDirectory(Path.Combine(directory, "target")).FullName;
            var write = raw.WriteAsync(Path.Combine(target, "data"), 0, BytePool.RentedReadOnlyMemory.CreateFrom([1,]));
            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(CrystalResult.Aborted, await raw.DeleteDirectoryAsync(target, true, TimeSpan.FromMilliseconds(20)));
            filer.Release.TrySetResult();
            Assert.Equal(CrystalResult.Success, await write);
            await raw.FlushAsync(false);
            Assert.True(File.Exists(Path.Combine(target, "data")));
            Assert.DoesNotContain(filer.ProcessedJobs, x => x.Type == FilerWork.WorkType.DeleteDirectory);
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DirectoryIsDeletedWhileOtherOperationsAreAdded()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var target = Path.Combine(directory, "target");
            var first = raw.WriteAsync(Path.Combine(target, "data"), 0, BytePool.RentedReadOnlyMemory.CreateFrom([1,]));
            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var deletion = raw.DeleteDirectoryAsync(target, true);

            // The queue is not empty until the last operation has been completed.
            var path = Path.Combine(directory, GatedFiler.BlockedName);
            var last = raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([2,]));
            filer.Release.TrySetResult();
            Assert.Equal(CrystalResult.Success, await deletion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(CrystalResult.Success, await first);
            Assert.False(Directory.Exists(target));
            Assert.False(last.IsCompleted);
            filer.ReleaseBlocked.TrySetResult();
            Assert.Equal(CrystalResult.Success, await last);
        }
        finally
        {
            filer.Release.TrySetResult();
            filer.ReleaseBlocked.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DirectoryIsDeletedAlthoughAFileIsWrittenAtTheSameTime()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new InterferingFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            var target = Path.Combine(directory, "target");
            Assert.Equal(CrystalResult.Success, await raw.WriteAsync(Path.Combine(target, "data"), 0, BytePool.RentedReadOnlyMemory.CreateFrom([1,])));
            Assert.Equal(CrystalResult.Success, await raw.DeleteDirectoryAsync(target, true));
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlushWaitsOnlyForEarlierOperations(bool terminate)
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            for (var i = 0; i < 3; i++)
            {// The second and the third operation wait for the first one.
                raw.WriteAndForget(Path.Combine(directory, "data"), 0, BytePool.RentedReadOnlyMemory.CreateFrom([(byte)i,]));
            }

            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var flushes = new[] { raw.FlushAsync(false), raw.FlushAsync(terminate), };
            var last = raw.WriteAsync(Path.Combine(directory, GatedFiler.BlockedName), 0, BytePool.RentedReadOnlyMemory.CreateFrom([3,]));
            Assert.DoesNotContain(flushes, x => x.IsCompleted);
            filer.Release.TrySetResult();
            await Task.WhenAll(flushes).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 0, 1, 2, }, filer.WrittenValues);
            if (terminate)
            {
                Assert.Equal(CrystalResult.Aborted, await last.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {// The queue is not empty.
                Assert.False(last.IsCompleted);
                filer.ReleaseBlocked.TrySetResult();
                Assert.Equal(CrystalResult.Success, await last);
            }
        }
        finally
        {
            filer.Release.TrySetResult();
            filer.ReleaseBlocked.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DisposedFilerReleasesWriteOwnershipWithoutProcessing()
    {
        using var filer = new LocalFiler(new ExecutionRoot());
        filer.Dispose();
        using var owner = BytePool.Default.Rent(1);
        Assert.Equal(CrystalResult.Aborted, await ((IFiler)filer).WriteAsync("unused", 0, owner.AsReadOnlyMemory(0, 1)));
        Assert.Equal(1, owner.ReferenceCount);
    }

    [Fact]
    public async Task ManyOperationsOnTheSamePathAreAborted()
    {// The operations are not finished recursively.
        const int Count = 20_000;
        using var filer = new GatedFiler(new ExecutionRoot());
        IFiler raw = filer;
        using var owner = BytePool.Default.Rent(1);
        var tasks = new Task<CrystalResult>[Count];
        for (var i = 0; i < Count; i++)
        {
            tasks[i] = raw.WriteAsync("unused", 0, owner.AsReadOnlyMemory(0, 1));
        }

        await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        filer.RequestTermination();
        Assert.All(await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), x => Assert.Equal(CrystalResult.Aborted, x));
        Assert.Equal(1, owner.ReferenceCount);
        Assert.Empty(filer.WrittenValues);
    }

    [Fact]
    public async Task InvalidRequestsDoNotAffectTheFollowingOperations()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            IFiler raw = filer;
            Assert.NotEmpty(filer.ToString());
            using var owner = BytePool.Default.Rent(1);
            owner.AsSpan()[0] = 1;
            var path = Path.Combine(directory, "data");
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => raw.WriteAsync(path, 0, owner.AsReadOnlyMemory(0, 1), TimeSpan.FromSeconds(-2)));
            await filer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // The object is used by the queue until the operation has finished.
            var job = filer.ProcessedJobs.Single();
            Assert.Throws<InvalidOperationException>(() => filer.Add(job));
            filer.Release.TrySetResult();
            var result = await raw.ReadAsync(path, 0, -1);
            Assert.Equal([1], result.Data.Span.ToArray());
            result.Return();
            Assert.Equal(1, owner.ReferenceCount);
        }
        finally
        {
            filer.Release.TrySetResult();
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CompletedJobsAreReturnedToThePool()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-FilerQueue-").FullName;
        using var filer = new GatedFiler(new ExecutionRoot());
        try
        {
            filer.Release.TrySetResult();
            IFiler raw = filer;
            var path = Path.Combine(directory, "data");
            Assert.Equal(CrystalResult.Success, await raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([1])));
            Assert.Equal(CrystalResult.Success, await raw.WriteAsync(path, 0, BytePool.RentedReadOnlyMemory.CreateFrom([2])));
            var jobs = filer.ProcessedJobs.ToArray();
            Assert.Same(jobs[0], jobs[1]);
        }
        finally
        {
            await ((IFiler)filer).FlushAsync(true);
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    /// <summary>
    /// Writes a file in a directory while the directory is being deleted for the first time.
    /// </summary>
    private sealed class InterferingFiler(ExecutionRoot root) : LocalFiler(root)
    {
        private bool isInterfering = true;

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type == FilerWork.WorkType.DeleteDirectory && this.isInterfering)
            {// On Windows, a directory with an open file cannot be deleted.
                this.isInterfering = false;
                using var handle = File.OpenHandle(Path.Combine(work.Path, "other"), FileMode.Create, FileAccess.Write, FileShare.None);
                await base.ProcessJobAsync(work, cancellationToken);
                return;
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }

    private sealed class GatedFiler : LocalFiler
    {
        public const string BlockedName = "blocked";

        private int started;

        public GatedFiler(ExecutionRoot root)
            : base(root)
        {
        }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<byte> WrittenValues { get; } = new();

        public ConcurrentQueue<FilerWork> ProcessedJobs { get; } = new();

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            this.ProcessedJobs.Enqueue(work);
            if (Interlocked.Increment(ref this.started) == 1)
            {
                this.Entered.TrySetResult();
                await this.Release.Task.WaitAsync(cancellationToken);
            }

            if (Path.GetFileName(work.Path) == BlockedName)
            {
                await this.ReleaseBlocked.Task.WaitAsync(cancellationToken);
            }

            if (work.Type == FilerWork.WorkType.Write)
            {
                this.WrittenValues.Enqueue(work.WriteData.Span[0]);
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
