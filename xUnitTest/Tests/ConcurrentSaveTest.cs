// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Internal;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that several storage points are saved at the same time, and that a cancellation and failures are handled as if they were saved one after another.
/// </summary>
public class ConcurrentSaveTest
{
    private const int NumberOfPoints = 20;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public enum Operation
    {
        Store,
        StoreAndRelease,
        StoreAndRip,
        SaveQueue,
    }

    [Theory]
    [InlineData(Operation.Store, false)]
    [InlineData(Operation.StoreAndRelease, false)]
    [InlineData(Operation.StoreAndRelease, true)]
    [InlineData(Operation.StoreAndRip, false)]
    [InlineData(Operation.SaveQueue, false)]
    public async Task StoragePointsAreSavedAtTheSameTime(Operation operation, bool isPinned)
    {
        await using var scope = CreateScope();
        CountingFiler? filer = default;
        scope.Preparing = x => filer = new(x);
        var control = await scope.Start(x => x.Add<RandomRoot>(), false); // This test calls the method of the background task.
        var root = control.GetCrystal<RandomRoot>().Data;
        for (var i = 0; i < NumberOfPoints; i++)
        {
            AddPoint(root, i).Set(new() { Value = i, });
            if (isPinned)
            {
                await GetPoint(root, i).PinData();
            }
        }

        // The writes end when the expected number of writes has started.
        filer!.Block(FilerBase.DefaultConcurrentTasks);
        var task = operation switch
        {
            Operation.Store => control.Store(TestContext.Current.CancellationToken),
            Operation.StoreAndRelease => control.StoreAndRelease(TestContext.Current.CancellationToken),
            Operation.StoreAndRip => scope.Stop(),
            _ => ProcessSaveQueue(control),
        };

        try
        {
            await filer.Reached.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }
        finally
        {
            filer.Continue();
        }

        await task;
        if (scope.HasStarted)
        {
            await control.Store(TestContext.Current.CancellationToken);
            await scope.Crash(false);
        }

        control = await scope.Start(x => x.Add<RandomRoot>());
        root = control.GetCrystal<RandomRoot>().Data;
        for (var i = 0; i < NumberOfPoints; i++)
        {
            Assert.Equal(i, (await GetPoint(root, i).TryGet())!.Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationWaitsForTheStartedSaves(bool isReleased)
    {
        await using var scope = CreateScope();
        CountingFiler? filer = default;
        scope.Preparing = x => filer = new(x);
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var root = control.GetCrystal<RandomRoot>().Data;
        for (var i = 0; i < NumberOfPoints; i++)
        {
            AddPoint(root, i).Set(new() { Value = i, });
        }

        filer!.Block(int.MaxValue);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = isReleased ? control.StoreAndRelease(cancellation.Token) : control.Store(cancellation.Token);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            while (filer.NumberOfWrites < FilerBase.DefaultConcurrentTasks)
            {
                Assert.True(stopwatch.Elapsed < Timeout);
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            cancellation.Cancel();
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted);
        }
        finally
        {
            filer.Continue();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(FilerBase.DefaultConcurrentTasks, filer.NumberOfWrites); // No other save was started.

        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(NumberOfPoints, scope.GetStorageFiles().Length);
    }

    [Fact]
    public async Task MovedDataIsNotReleasedBeforeItsFileIsWritten()
    {
        await using var scope = CreateScope();
        SequentialFiler? filer = default;
        var (control, crystal) = await StartWithMovedData(scope, x => filer = new(x), 2);
        var (point, other) = (GetPoint(crystal.Data, 0), GetPoint(crystal.Data, 1));

        // The first file cannot be written, so the data still depends on the previous snapshot.
        filer!.IsEnabled = true;
        Assert.Equal(1, (await point.TryGet())!.Value);
        (await filer.GetWrite(0)).SetResult(false);
        await WaitUntilCompleted(point);
        await other.TryGet();
        var otherWrite = await filer.GetWrite(1);

        // While the data is being released, another thread serializes the parent, and writes the file again.
        var release = point.StoreData(StoreMode.TryRelease);
        Assert.False(release.IsCompleted); // It waits for the other file.
        var save = crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
        var secondWrite = await filer.GetWrite(2);
        otherWrite.SetResult(true);
        await Task.WhenAny(release, Task.Delay(100, TestContext.Current.CancellationToken)); // Without the fix, the data is released.
        secondWrite.SetResult(false);
        filer.IsEnabled = false;
        await Assert.ThrowsAsync<IOException>(() => release);
        await save;

        Assert.Equal(1, (await point.TryGet())!.Value);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RandomRoot>());
        Assert.Equal(1, (await GetPoint(control.GetCrystal<RandomRoot>().Data, 0).TryGet())!.Value);
    }

    [Fact]
    public async Task FailedFileDoesNotAffectDataThatIsMovedLater()
    {
        await using var scope = CreateScope();
        SequentialFiler? filer = default;
        var (_, crystal) = await StartWithMovedData(scope, x => filer = new(x), 3);
        var points = Enumerable.Range(0, 3).Select(x => GetPoint(crystal.Data, x)).ToArray();
        filer!.IsEnabled = true;
        await points[0].TryGet();
        var firstWrite = await filer.GetWrite(0);
        await points[1].TryGet();
        await filer.GetWrite(1);
        firstWrite.SetResult(false);
        await WaitUntilCompleted(points[0]);

        // This file is added after the failure, and must not be discarded with the second one, whose data could contain the first point.
        await points[2].TryGet();
        (await filer.GetWrite(1)).SetResult(true);
        (await filer.GetWrite(2)).SetResult(true);
        await WaitUntilCompleted(points[1]);
        await WaitUntilCompleted(points[2]);
        filer.IsEnabled = false;
        Assert.Equal([false, false, true,], points.Select(x => (bool)PrivateProperty(PrivateField(x, "storageObject"), "IsRestorable")));
    }

    [Fact]
    public async Task SuspendedReleaseWaitsForTheMetadata()
    {
        await using var scope = CreateScope();
        var (control, crystal) = await StartWithMovedData(scope, default, 1);
        var releaseCrystal = control.GetCrystal<ReleaseStressRoot>();
        using (var writer = releaseCrystal.Data.Items.TryLock(1, AcquisitionMode.GetOrCreate)!)
        {
            Assert.Equal(CrystalResult.DataIsLocked, await releaseCrystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
        }

        // The metadata must be saved before the next snapshot, since data has been moved to the storage, and is being saved by another thread.
        await GetPoint(crystal.Data, 0).TryGet();
        var metadata = PrivateField(crystal.Storage, "storageCrystal");
        var semaphore = (SemaphoreLock)PrivateField(metadata, "storeSemaphore");
        await semaphore.EnterAsync(TestContext.Current.CancellationToken);
        var release = releaseCrystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken);
        await Task.WhenAny(release, Task.Delay(100, TestContext.Current.CancellationToken)); // Without the fix, the result is NotStarted.
        semaphore.Exit();
        Assert.Equal(CrystalResult.Success, await release);
        Assert.Equal(1, releaseCrystal.Data.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task DataIsUsedWhileItIsMovedToTheStorage()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<ReleaseCallbackRoot>());
        var root = control.GetCrystal<ReleaseCallbackRoot>().Data;
        root.Other.Set(new() { First = 1, }); // Another object in the list.

        // The data is set before the point belongs to a crystal.
        var newRoot = new ReleaseCallbackRoot();
        var data = new ReleaseCallbackData();
        newRoot.Blocked.Set(data);
        var storageObject = (StorageObject)PrivateField(newRoot.Blocked, "storageObject");
        var disabledControl = (StorageControl)typeof(StorageControl).GetField("Disabled", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(default)!;
        var results = new List<object?>();
        data.Serialized = () =>
        {// The data is being moved. Other threads have obtained the previous control before, and use it now.
            data.Serialized = default;
            Invoke("UpdateLink", storageObject);
            results.Add(Invoke("PinObject", storageObject));
            results.Add(Invoke("SetDataControlState", storageObject, DataControlState.Pinned));
            results.Add(Invoke("EraseStorage", storageObject, false));
        };

        ((IStructuralObject)newRoot).SetupStructure((IStructuralObject)control.GetCrystal<ReleaseCallbackRoot>());
        typeof(ReleaseCallbackRoot).GetField("blocked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(root, newRoot.Blocked);
        ((IStructuralObject)root).SetupStructure((IStructuralObject)control.GetCrystal<ReleaseCallbackRoot>());
        Assert.Same(data, await root.Blocked.TryGet());

        Assert.Equal([false, false, false,], results); // They try it again with the new control.
        Assert.Null(disabledControl.GetType().GetField("onMemoryHead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(disabledControl));
        Assert.False(root.Blocked.IsPinned || root.Blocked.IsDeleted);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        Assert.Equal(2, scope.GetStorageFiles().Length);

        object? Invoke(string name, params object[] args)
            => typeof(StorageControl).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(disabledControl, args);
    }

    [Fact]
    public async Task DisabledControlDoesNotWaitForTheStorage()
    {// Another thread can move the data at any time. Then, it acquires the lock of the storage before the one of the disabled control, so the reverse order would be a deadlock.
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var point = AddPoint(control.GetCrystal<RandomRoot>().Data, 0);
        point.Set(new() { Value = 1, });
        var storageObject = PrivateField(point, "storageObject");
        var disabledControl = typeof(StorageControl).GetField("Disabled", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(default)!;
        var method = typeof(StorageControl).GetMethod("GetOrCreate", BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(RandomNode));

        using var entered = new ManualResetEventSlim();
        using var completed = new ManualResetEventSlim();
        var holder = Task.Run(
            () =>
            {
                using (((Lock)PrivateField(control.StorageControl, "lowestLockObject")).EnterScope())
                {
                    entered.Set();
                    Assert.True(completed.Wait(Timeout, TestContext.Current.CancellationToken));
                }
            },
            TestContext.Current.CancellationToken);
        entered.Wait(Timeout, TestContext.Current.CancellationToken);
        object?[] args = [point.PointId, storageObject, StorageMap.Disabled, default, default,];
        Assert.Equal(false, method.Invoke(disabledControl, args));
        completed.Set();
        await holder;
        Assert.Same(storageObject, args[1]);
    }

    /// <summary>
    /// Starts a session in which the data of some storage points is moved from the crystal to a storage at the first access.
    /// </summary>
    private static async Task<(CrystalControl Control, ICrystal<RandomRoot> Crystal)> StartWithMovedData(RecoveryScope scope, Action<CrystalControl>? preparing, int numberOfPoints)
    {
        scope.HasStorage = false;
        var control = await scope.Start(Register);
        for (var i = 0; i < numberOfPoints; i++)
        {
            AddPoint(control.GetCrystal<RandomRoot>().Data, i).Set(new() { Value = i + 1, });
        }

        await scope.Stop();
        scope.HasStorage = true;
        scope.Preparing = preparing;
        control = await scope.Start(Register, false);
        return (control, control.GetCrystal<RandomRoot>());

        static void Register(RecoveryScope.Registration x)
        {
            x.Add<RandomRoot>();
            x.Add<ReleaseStressRoot>();
        }
    }

    /// <summary>
    /// Waits until the first file of moved data has been written, or has been discarded after a failure.
    /// </summary>
    private static async Task WaitUntilCompleted(StoragePoint<RandomNode> point)
    {
        var stopwatch = Stopwatch.StartNew();
        while ((bool)PrivateProperty(PrivateField(point, "storageObject"), "IsFirstFilePending"))
        {
            Assert.True(stopwatch.Elapsed < Timeout);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static object PrivateProperty(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj)!;

    private static object PrivateField(object obj, string name)
        => obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj)!;

    private static RecoveryScope CreateScope()
        => new() { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromHours(1), FilerTimeout = TimeSpan.FromMinutes(1), }, }; // A suspended write must not be repeated.

    private static Task ProcessSaveQueue(CrystalControl control)
    {// The save delay has elapsed.
        typeof(CrystalControl).GetProperty(nameof(CrystalControl.SystemTimeInSeconds))!.SetValue(control, control.SystemTimeInSeconds + 3_600);
        var method = typeof(StorageControl).GetMethod("ProcessSaveQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(control.StorageControl, [Array.CreateInstance(typeof(StorageObject), 32), control, TestContext.Current.CancellationToken])!;
    }

    private static StoragePoint<RandomNode> AddPoint(RandomRoot root, int id)
    {
        using (root.Items.LockObject.EnterScope())
        {
            root.Items.Add(new(id));
        }

        return GetPoint(root, id);
    }

    /// <summary>
    /// Suspends each write of the data of a storage point until its result is set.
    /// </summary>
    private sealed class SequentialFiler : LocalFiler
    {
        private readonly List<TaskCompletionSource<bool>> writes = new();

        public SequentialFiler(CrystalControl control)
            : base(control.Root)
            => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);

        public bool IsEnabled { get; set; }

        /// <summary>
        /// Waits until a write has started.
        /// </summary>
        /// <param name="index">The number of the writes before it.</param>
        /// <returns>The source of its result: whether the file is written.</returns>
        public async Task<TaskCompletionSource<bool>> GetWrite(int index)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (this.writes)
                {
                    if (index < this.writes.Count)
                    {
                        return this.writes[index];
                    }
                }

                Assert.True(stopwatch.Elapsed < Timeout);
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (this.IsEnabled && work.Type == FilerWork.WorkType.Write && ControlledFiler.IsStorageFile(work))
            {
                TaskCompletionSource<bool> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (this.writes)
                {
                    this.writes.Add(source);
                }

                if (!await source.Task.WaitAsync(cancellationToken))
                {
                    typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.FileOperationError);
                    return;
                }
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }

    /// <summary>
    /// Counts the files of storage points that are written, and suspends them until a number of writes has started.
    /// </summary>
    private sealed class CountingFiler : LocalFiler
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int numberOfWrites;
        private int expectedNumber;

        public CountingFiler(CrystalControl control)
            : base(control.Root)
            => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);

        /// <summary>
        /// Gets a task that ends when the expected number of writes has started.
        /// </summary>
        public Task Reached => this.reached.Task;

        public int NumberOfWrites => Volatile.Read(ref this.numberOfWrites);

        public void Block(int expectedNumber)
            => Volatile.Write(ref this.expectedNumber, expectedNumber);

        public void Continue()
            => this.reached.TrySetResult();

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type == FilerWork.WorkType.Write && ControlledFiler.IsStorageFile(work) && Volatile.Read(ref this.expectedNumber) is > 0 and var expectedNumber)
            {
                if (Interlocked.Increment(ref this.numberOfWrites) >= expectedNumber)
                {
                    this.reached.TrySetResult();
                }

                await this.reached.Task.WaitAsync(cancellationToken);
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
