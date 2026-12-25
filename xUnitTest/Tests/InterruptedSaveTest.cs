// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.UserInterface;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that saves and releases that are canceled, blocked, or fail in the background do not leave locks, and are repeated.
/// </summary>
public class InterruptedSaveTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly CrystalOptions ShortDelay = new() { SaveDelay = TimeSpan.FromSeconds(1), };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockRequestEndsIfThePointIsNotAvailableAfterTheWait(bool isDeleted)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = 1;
        var request = point.TryLock(AcquisitionMode.GetOrCreate, Timeout, TestContext.Current.CancellationToken).AsTask();
        Assert.False(request.IsCompleted);
        if (isDeleted)
        {
            await dataScope.UnlockAndDelete().WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }
        else
        {
            control.StorageControl.Rip(); // Called by StoreAndRip().
            dataScope.Dispose();
        }

        using (var result = await request)
        {
            Assert.Equal(isDeleted ? DataScopeResult.Obsolete : DataScopeResult.Shutdown, result.Result);
        }

        await scope.Stop().WaitAsync(Timeout, TestContext.Current.CancellationToken);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(isDeleted ? null : 1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
    }

    [Fact]
    public async Task SaveIsCanceledWhileTheCrystalIsBeingLoaded()
    {
        await using var scope = new RecoveryScope { HasStorage = false, LoadCrystals = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await scope.Stop();

        var query = new WaitingQuery();
        control = await scope.Start(x => x.Add<RecoveryData>());
        typeof(CrystalControl).GetField("<Query>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, query);
        crystal = control.GetCrystal<RecoveryData>();
        Task<CrystalResult> loading;
        using (new FileStream(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            loading = crystal.PrepareAndLoad(true);
            await query.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var save = crystal.StoreData(StoreMode.StoreOnly, cancellation.Token);
            Assert.False(save.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
            query.Answer(AbortOrContinue.Abort);
            Assert.Equal(CrystalResult.FileOperationError, await loading);
        }

        // The canceled save does not block the following ones.
        Assert.Equal(CrystalResult.NotPrepared, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.Equal(1, crystal.Data.First);
        crystal.Data.First = 2;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailureOfALockedPointIsReported()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        CallbackData data;
        Task task;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Value = 1;
            control.GetCrystal<RecoveryData2>().Data.Value = 1;
            data.Serialized = () => throw new InvalidOperationException("The data cannot be serialized.");
            task = control.Store(TestContext.Current.CancellationToken); // Locked points are saved last.
            Assert.False(task.IsCompleted);
        }

        await Assert.ThrowsAsync<IOException>(() => task);
        data.Serialized = null;
        await scope.CopyTo("failed");
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(Register);
        Assert.Equal(1, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value);
        await scope.Crash(false);

        // The other data was saved in spite of the failure.
        scope.RestoreFrom("failed");
        control = await scope.Start(Register);
        Assert.Null(await control.GetCrystal<CallbackRoot>().Data.Point.TryGet());
        Assert.Equal(1, control.GetCrystal<RecoveryData2>().Data.Value);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CallbackRoot>();
            registration.Add<RecoveryData2>();
        }
    }

    [Theory]
    [InlineData(StoreMode.TryRelease)]
    [InlineData(StoreMode.ForceRelease)]
    public async Task PointStoredInItsParentIsLockedDuringTheRelease(StoreMode mode)
    {// Without a storage, the parent must not be released while the point is locked.
        ControlledFiler? filer = default;
        await using var scope = new RecoveryScope
        {
            HasStorage = false,
            HasJournal = false,
            Preparing = x => filer = new(x, work => work.Path.Contains(nameof(RecoveryPoints), StringComparison.Ordinal)),
        };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        var data = crystal.Data;
        await control.Store(TestContext.Current.CancellationToken);
        data.Value = 1;
        filer!.Block();
        var release = crystal.StoreData(mode, TestContext.Current.CancellationToken);
        await WaitUntil(() => filer.NumberOfBlockedWrites == 1); // The data has been serialized.
        using (var dataScope = await data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            filer.Continue(ControlledFiler.WriteMode.Write);
            if (mode == StoreMode.TryRelease)
            {
                Assert.Equal(CrystalResult.DataIsLocked, await release.WaitAsync(Timeout, TestContext.Current.CancellationToken));
                Assert.Same(data, crystal.Data);
            }
            else
            {
                await Task.WhenAny(release, Task.Delay(100, TestContext.Current.CancellationToken));
                Assert.False(release.IsCompleted);
            }

            dataScope.Data.First = 2;
        }

        if (mode == StoreMode.ForceRelease)
        {
            Assert.Equal(CrystalResult.Success, await release.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.NotSame(data, crystal.Data);
        }

        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((1, 2), (data.Value, (await data.PointA.TryGet())?.First));
    }

    [Fact]
    public async Task PointIsSavedAfterItsNewDataHasBeenUnlocked()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<MigrationParent<MigrationRoot>>().Data.Point;
        point.Set(new());
        await control.Store(TestContext.Current.CancellationToken);
        var file = Assert.Single(scope.GetStorageFiles());

        // The data is stored in the new point until it is moved to the storage. It is locked, so its parent cannot be saved.
        var text = new StoragePoint<string>();
        text.Set("a");
        using (var textScope = await text.TryLock())
        {
            Assert.True(textScope.IsValid);
            using (var dataScope = await point.TryLock())
            {
                Assert.True(dataScope.IsValid);
                dataScope.Data.Text = text;
            }

            var time = control.SystemTimeInSeconds;
            await WaitUntil(() => control.SystemTimeInSeconds >= time + 3);
            Assert.True(File.Exists(file));
        }

        await WaitUntil(() => scope.GetFilesInSavedMap() is { Length: 2, } files && !files.Contains(file));
        await scope.Crash(false);
        control = await scope.Start(Register);
        point = control.GetCrystal<MigrationParent<MigrationRoot>>().Data.Point;
        Assert.Equal("a", await (await point.TryGet())!.Text.TryGet());

        void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<MigrationParent<MigrationRoot>>(scope.GetConfiguration<MigrationRoot>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedReleaseIsCompletedAfterAFailure(bool isCrystal)
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x => Register(x, isCrystal));
        var node = await GetNode(control, isCrystal);
        Assert.True(TrySet(node, 1));
        await SetPoint(node, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        using (var writer = node.Items.TryLock(1))
        {// The release is suspended, and the background task cannot complete it because of the storage.
            Assert.NotNull(writer);
            Assert.False(await Release(control, isCrystal));
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
            await SetPoint(node, 2);
            Block(scope.StorageDirectory);
        }

        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds >= time + 3);
        if (!isCrystal)
        {// The data is still available.
            using var dataScope = await control.GetCrystal<ReleaseRoot>().Data.Node.TryLock();
            Assert.True(dataScope.IsValid);
            Assert.Same(node, dataScope.Data);
        }

        Assert.Same(node, await GetNode(control, isCrystal));
        Assert.False(TrySet(node, 3)); // Its collection is closed.
        Unblock(scope.StorageDirectory);
        await WaitUntil(async () => TrySet(await GetNode(control, isCrystal), 3));
        Assert.NotSame(node, await GetNode(control, isCrystal));
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => Register(x, isCrystal));
        node = await GetNode(control, isCrystal);
        Assert.Equal((3, 2), (node.Items.TryGet(1)?.Value, (await node.Point.TryGet())?.First));

        static async Task SetPoint(ReleaseNode node, int value)
        {
            using var dataScope = await node.Point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    [Fact]
    public async Task SuspendedReleaseIsCompletedAfterTheUnlock()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x => Register(x, false));
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await GetNode(control, false);
        Assert.True(TrySet(node, 1));
        DataScope<ReleaseNode> dataScope;
        using (var writer = node.Items.TryLock(1))
        {
            Assert.NotNull(writer);
            Assert.False(await point.StoreData(StoreMode.TryRelease));
            dataScope = await point.TryLock();
        }

        using (dataScope)
        {// The background task tries it while the point is locked.
            Assert.Same(node, dataScope.Data);
            var time = control.SystemTimeInSeconds;
            await WaitUntil(() => control.SystemTimeInSeconds >= time + 3);
        }

        await WaitUntil(async () => await point.TryGet() != node); // The user does not lock it again.
        Assert.True(TrySet((await point.TryGet())!, 2));
    }

    [Fact]
    public async Task SuspendedReleaseIsCompletedAfterAnotherSave()
    {
        ControlledFiler? filer = default;
        await using var scope = new RecoveryScope
        {
            HasStorage = false,
            HasJournal = false,
            Preparing = x => filer = new(x, work => work.Path.Contains(nameof(ReleaseNode), StringComparison.Ordinal)),
        };
        var control = await scope.Start(x => Register(x, true));
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        Assert.True(TrySet(node, 1));
        Task<CrystalResult> save;
        using (var writer = node.Items.TryLock(1))
        {
            Assert.NotNull(writer);
            Assert.False(await Release(control, true));
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
            filer!.Block();
            save = crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
            await WaitUntil(() => filer.NumberOfBlockedWrites == 1);
        }

        // The background task tries it while the crystal is being saved.
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds >= time + 3);
        Assert.Same(node, crystal.Data);
        filer.Continue(ControlledFiler.WriteMode.Write);
        Assert.Equal(CrystalResult.Success, await save);
        await WaitUntil(() => crystal.Data != node);
        Assert.Equal(2, crystal.Data.Items.TryGet(1)?.Value);
        Assert.True(TrySet(crystal.Data, 3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedReleaseDoesNotWaitForALockedPoint(bool isCrystal)
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(x => Register(x, isCrystal));
        var node = await GetNode(control, isCrystal);
        Assert.True(TrySet(node, 1));
        DataScope<RecoveryData> pointScope;
        using (var writer = node.Items.TryLock(1))
        {
            Assert.NotNull(writer);
            Assert.False(await Release(control, isCrystal));
            pointScope = await node.Point.TryLock();
            Assert.True(pointScope.IsValid);
            pointScope.Data.First = 1;
        }

        using (pointScope)
        {// The collection accepts changes again, although the user still holds the point.
            await WaitUntil(async () => TrySet(await GetNode(control, isCrystal), 2));
            pointScope.Data.First = 2;
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => Register(x, isCrystal));
        node = await GetNode(control, isCrystal);
        Assert.Equal((2, 2), (node.Items.TryGet(1)?.Value, (await node.Point.TryGet())?.First));
    }

    [Fact]
    public async Task ChangesOfARootCollectionAreSavedAfterAFailedRelease()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<ReleaseItem.GoshujinClass>();
        await control.Store(TestContext.Current.CancellationToken);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseItem));
        using (var writer = crystal.Data.TryLock(1, AcquisitionMode.GetOrCreate))
        using (var writer2 = crystal.Data.TryLock(2, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            Assert.NotNull(writer2);
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
            Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));

            // The failed attempt does not postpone the save until the end of the save interval.
            await WaitUntil(() => !snapshots.SequenceEqual(scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseItem))));
            await scope.Crash();
        }

        control = await scope.Start(Register);
        Assert.Equal(1, control.GetCrystal<ReleaseItem.GoshujinClass>().Data.TryGet(1)?.Value);

        void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<ReleaseItem.GoshujinClass>(scope.GetConfiguration<ReleaseItem.GoshujinClass>(nameof(ReleaseItem)));
    }

    [Fact]
    public async Task CollectionIsOpenedIfTheReleaseIsCanceledDuringAnotherSave()
    {
        ControlledFiler? filer = default;
        await using var scope = new RecoveryScope
        {
            HasStorage = false,
            Preparing = x => filer = new(x, work => work.Path.Contains(nameof(ReleaseItem), StringComparison.Ordinal)),
        };
        var control = await scope.Start(x => x.Context.AddCrystal<ReleaseItem.GoshujinClass>(scope.GetConfiguration<ReleaseItem.GoshujinClass>(nameof(ReleaseItem))));
        var crystal = control.GetCrystal<ReleaseItem.GoshujinClass>();
        var items = crystal.Data;
        using (var writer = items.TryLock(1, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
            await control.Store(TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var release = control.StoreAndRelease(cancellation.Token);
            await WaitUntil(() => ((IRepeatableReadSemaphore)items).State == GoshujinState.Releasing);

            // The crystal is being saved when the release is canceled, so the collection cannot be opened immediately.
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
            filer!.Block();
            var save = crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
            await WaitUntil(() => filer.NumberOfBlockedWrites == 1);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.Null(items.TryLock(2, AcquisitionMode.GetOrCreate));
            filer.Continue(ControlledFiler.WriteMode.Write);
            Assert.Equal(CrystalResult.Success, await save);
        }

        await WaitUntil(() =>
        {
            using var writer = items.TryLock(2, AcquisitionMode.GetOrCreate);
            writer?.Value = 3;
            return writer?.Commit() is not null;
        });
        Assert.Same(items, crystal.Data);
    }

    [Fact]
    public async Task CrystalThatCannotBeSavedInTheBackgroundIsSavedLater()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        await SetValue(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        var previousFile = Assert.Single(scope.GetFilesInSavedMap());

        // The crystal is saved with its storage points.
        Block(scope.StorageDirectory);
        SaveQueueTest.SetSaveInterval(crystal, 0);
        await SetValue(crystal.Data, 2);
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds >= time + 4);
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
        Unblock(scope.StorageDirectory);
        await WaitUntil(() => !snapshots.SequenceEqual(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints))));
        await WaitUntil(() => scope.GetFilesInSavedMap() is [{ } file,] && file != previousFile);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        crystal = control.GetCrystal<RecoveryPoints>();
        Assert.Equal((2, 2), (crystal.Data.Value, (await crystal.Data.PointA.TryGet())?.First));

        static async Task SetValue(RecoveryPoints data, int value)
        {
            data.Value = value;
            using var dataScope = await data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    private static void Register(RecoveryScope.Registration registration, bool isCrystal)
    {
        if (isCrystal)
        {
            registration.Add<ReleaseNode>();
        }
        else
        {
            registration.Add<ReleaseRoot>();
        }
    }

    /// <summary>
    /// Gets the data of a crystal, or of a storage point.
    /// </summary>
    private static async Task<ReleaseNode> GetNode(CrystalControl control, bool isCrystal)
    {
        if (isCrystal)
        {
            return control.GetCrystal<ReleaseNode>().Data;
        }

        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        if (await point.TryGet() is { } node)
        {
            return node;
        }

        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        return dataScope.Data;
    }

    private static async Task<bool> Release(CrystalControl control, bool isCrystal)
        => isCrystal
            ? await control.GetCrystal<ReleaseNode>().StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken) == CrystalResult.Success
            : await control.GetCrystal<ReleaseRoot>().Data.Node.StoreData(StoreMode.TryRelease);

    private static bool TrySet(ReleaseNode node, int value)
    {
        using var writer = node.Items.TryLock(1, AcquisitionMode.GetOrCreate);
        writer?.Value = value;
        return writer?.Commit() is not null;
    }

    private static void Block(string directory)
    {
        TestHelper.MoveDirectory(directory, directory + "-moved");
        File.WriteAllText(directory, "Blocks the directory");
    }

    private static void Unblock(string directory)
    {
        File.Delete(directory);
        TestHelper.MoveDirectory(directory + "-moved", directory);
    }

    /// <summary>
    /// Waits for an answer, like a query that asks the user.
    /// </summary>
    private sealed class WaitingQuery : ICrystalDataQuery
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<AbortOrContinue> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => this.started.Task;

        public void Answer(AbortOrContinue answer)
            => this.answer.SetResult(answer);

        public Task<AbortOrContinue> FailedToLoad(FileConfiguration configuration, CrystalResult result)
        {
            this.started.SetResult();
            return this.answer.Task;
        }

        public Task<YesOrNo> LoadBackup(string path)
            => Task.FromResult(YesOrNo.Yes);
    }
}
