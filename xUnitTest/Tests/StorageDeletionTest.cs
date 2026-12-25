// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the deletion of a storage point whose data contains another storage point.
/// </summary>
public class StorageDeletionTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocksAreIgnoredAfterTheTime(bool isChild)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await CreateNode(point);
        Task task;
        using (var nodeScope = isChild ? default : await point.TryLock())
        using (var childScope = isChild ? await node.Point.TryLock() : default)
        {
            Assert.True(isChild ? childScope.IsValid : nodeScope.IsValid);
            task = point.DeleteData(DateTime.UtcNow.AddMilliseconds(300));
            Assert.False(task.IsCompleted);
            await task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.True(point.IsDeleted && node.Point.IsDeleted);
            node.Point.AddToSaveQueue();
        }

        using (var dataScope = await point.TryLock())
        {
            Assert.Equal(DataScopeResult.Obsolete, dataScope.Result);
        }

        await control.Store(TestContext.Current.CancellationToken);
        AssertNoPoint(control);
    }

    [Fact]
    public async Task DataIsDeletedWhileItIsBeingSaved()
    {
        BlockingFiler? filer = default;
        await using var scope = new RecoveryScope { Options = new() { FilerTimeout = TimeSpan.FromSeconds(60), }, };
        scope.Preparing = x => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(x, filer = new BlockingFiler(x.Root));
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        await CreateNode(point);
        filer!.IsBlocked = true;
        var task = point.StoreData(StoreMode.StoreOnly);
        try
        {
            await filer.Blocked.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await point.DeleteData(DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted);
        }
        finally
        {
            filer.IsBlocked = false;
        }

        await task;
        AssertNoPoint(control);
    }

    [Fact]
    public async Task PointIsNotDeletedIfItsFileCannotBeRead()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        await CreateNode(point);
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        await scope.WaitForFiler();
        var files = scope.GetStorageFiles();
        Assert.Equal(2, files.Length);

        // Another program locks the files for a moment. The storage points in the data could not be found.
        var streams = files.Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
        await Assert.ThrowsAsync<IOException>(() => point.DeleteData());
        Array.ForEach(streams, x => x.Dispose());
        Assert.False(point.IsDeleted);
        Assert.Equal(1, (await (await point.TryGet())!.Point.TryGet())!.First);

        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        await point.DeleteData();
        Assert.True(point.IsDeleted);
        AssertNoPoint(control);
    }

    [Fact]
    public async Task ChildIsDeletedIfTheLatestFileIsLost()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await CreateNode(point);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        using (var writer = node.Items.TryLock(1, AcquisitionMode.CreateOnly))
        {
            Assert.NotNull(writer?.Commit());
        }

        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        point.DeleteLatestStorageForTest();
        await point.DeleteData();
        AssertNoPoint(control);
    }

    [Fact]
    public async Task DeletionIsSavedInTheBackground()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        control.GetCrystal<RecoveryPoints>().Data.PointA.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        var file = Assert.Single(scope.GetFilesInSavedMap());
        await control.GetCrystal<RecoveryPoints>().Data.PointA.DeleteData();
        for (var i = 0; File.Exists(file); i++)
        {// The file is deleted after the metadata has been saved.
            Assert.True(i < 1_000);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Empty(control.GetCrystal<RecoveryPoints>().Storage.StorageMap.Dump());
        Assert.Null(await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet());
    }

    [Fact]
    public async Task ChildIsDeletedIfOnlyTheOldestFileIsLeft()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 3, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await CreateNode(point);
        Assert.True(await node.Point.StoreData(StoreMode.ForceRelease));
        var files = scope.GetStorageFiles();
        var isStored = false;
        for (var i = 1; i <= 3; i++)
        {
            using (var writer = node.Items.TryLock(i, AcquisitionMode.CreateOnly))
            {
                Assert.NotNull(writer?.Commit());
            }

            Assert.True(await point.StoreData(i == 3 ? StoreMode.ForceRelease : StoreMode.StoreOnly));
            if (!isStored)
            {
                files = scope.GetStorageFiles();
                isStored = true;
            }
        }

        foreach (var x in scope.GetStorageFiles().Except(files))
        {
            File.Delete(x);
        }

        await point.DeleteData();
        AssertNoPoint(control);
    }

    [Fact]
    public async Task ObjectOfACollectionIsDeletedAlthoughItsFileCannotBeRead()
    {// The object has already been removed from the collection, so the deletion cannot be repeated.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ModelPoint.GoshujinClass>());
        var points = control.GetCrystal<ModelPoint.GoshujinClass>().Data;
        for (var i = 1; i <= 2; i++)
        {
            using var dataScope = await points.TryLock(i, AcquisitionMode.GetOrCreate, TestContext.Current.CancellationToken);
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = i;
        }

        var file = await Release(1);
        await Release(2);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(DataScopeResult.Deleted, await points.Delete(1).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<ModelPoint.GoshujinClass>());
        points = control.GetCrystal<ModelPoint.GoshujinClass>().Data;
        Assert.Null(await points.TryGet(1, TestContext.Current.CancellationToken));
        Assert.Equal(2, (await points.TryGet(2, TestContext.Current.CancellationToken))?.Value);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.False(File.Exists(file));

        async Task<string> Release(int id)
        {
            var files = Directory.Exists(scope.StorageDirectory) ? scope.GetStorageFiles() : [];
            Assert.True(await points.GetObject(id)!.StoreData(StoreMode.ForceRelease));
            await scope.WaitForFiler();
            return Assert.Single(scope.GetStorageFiles().Except(files));
        }
    }

    [Fact]
    public async Task DataDeletedDuringItsCreationIsNotLocked()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>(), false);
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        using (var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, x => DeleteAndCreate()))
        {
            Assert.Equal(DataScopeResult.Obsolete, dataScope.Result);
        }

        Assert.False(point.IsLocked);
        AssertNoPoint(control);

        ReleaseNode DeleteAndCreate()
        {
            Assert.True(point.DeleteData(DateTime.UtcNow).IsCompletedSuccessfully);
            return new();
        }
    }

    [Fact]
    public async Task DeletedPointIsNotPinned()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        await CreateNode(point);
        using (var dataScope = await point.TryLock())
        {
            await point.DeleteData(DateTime.UtcNow);
            dataScope.SetControlState(DataControlState.Pinned);
        }

        Assert.False(point.IsPinned);
        AssertNoPoint(control);
    }

    [Fact]
    public async Task DeletedPointIsNotAddedToTheStorageAgain()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        await CreateNode(point);
        await point.DeleteData();

        // Another thread accessed the point for the first time at the same time, and waited for the lock.
        var storageObject = typeof(StoragePoint<ReleaseNode>).GetField("storageObject", PrivateFlags)!.GetValue(point);
        var method = typeof(StorageControl).GetMethod("GetOrCreate", PrivateFlags)!.MakeGenericMethod(typeof(ReleaseNode));
        Assert.Equal(false, method.Invoke(control.StorageControl, [point.PointId, storageObject, control.GetCrystal<ReleaseRoot>().Storage.StorageMap, point, null,]));
        AssertNoPoint(control);
    }

    private static async Task<ReleaseNode> CreateNode(StoragePoint<ReleaseNode> point)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.Point.Set(new() { First = 1, });
        return dataScope.Data;
    }

    private static void AssertNoPoint(CrystalControl control)
    {
        var map = Assert.Single((StorageMap[])typeof(StorageControl).GetField("storageMaps", PrivateFlags)!.GetValue(control.StorageControl)!);
        Assert.Empty(map.Dump());
        Assert.Equal(0, control.StorageControl.StorageUsage);
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        Assert.Null(typeof(StorageControl).GetField("onMemoryHead", PrivateFlags)!.GetValue(control.StorageControl));
        Assert.Null(typeof(StorageControl).GetField("pinnedHead", PrivateFlags)!.GetValue(control.StorageControl));
    }

    /// <summary>
    /// Stops the writes of the data of storage points.
    /// </summary>
    private sealed class BlockingFiler(ExecutionRoot root) : LocalFiler(root)
    {
        private readonly TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Blocked => this.blocked.Task;

        public bool IsBlocked
        {
            get;
            set
            {
                field = value;
                if (!value)
                {
                    this.released.TrySetResult();
                }
            }
        }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (this.IsBlocked && work.Type == FilerWork.WorkType.Write)
            {
                this.blocked.TrySetResult();
                await this.released.Task;
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
