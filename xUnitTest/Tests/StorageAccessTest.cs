// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class AccessRoot
{
    [Key(0, PropertyName = "PointA")]
    private StoragePoint<RecoveryData> pointA = new();

    [Key(1, PropertyName = "PointB")]
    private StoragePoint<RecoveryData> pointB = new();

    [Key(2, PropertyName = "PointC")]
    private StoragePoint<RecoveryData> pointC = new();
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record AccessItem
{
    public AccessItem()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> point = new();
}

/// <summary>
/// Verifies the access to storage points: the results of lock requests, pinned data, and points that are attached to a crystal later.
/// </summary>
public class StorageAccessTest
{
    [Fact]
    public async Task LockResultDescribesTheState()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var point = control.GetCrystal<AccessRoot>().Data.PointA;
        Assert.True(point.IsEnabled);
        Assert.False(point.IsLocked || point.IsPinned || point.IsNotLockable || point.IsDeleted);
        Assert.Equal(new StoragePoint<RecoveryData>().TypeIdentifier, point.TypeIdentifier);
        Assert.NotEqual(0u, point.TypeIdentifier);
        Assert.Equal(DataScopeResult.NotFound, (await point.TryLock(AcquisitionMode.GetOnly)).Result);
        Assert.True(point.DataEquals((RecoveryData?)null));

        RecoveryData data;
        using (var dataScope = await point.TryLock())
        {
            Assert.Equal(DataScopeResult.Created, dataScope.Result);
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            Assert.True(point.IsLocked);
            Assert.Equal(DataScopeResult.Timeout, (await point.TryLock(AcquisitionMode.GetOnly, TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken)).Result);
            Assert.Equal(DataScopeResult.Timeout, (await point.TryLock(AcquisitionMode.GetOnly, TimeSpan.FromSeconds(10), new CancellationToken(true))).Result);
            dataScope.SetControlState(DataControlState.NotLockable);
        }

        Assert.False(point.IsLocked);
        Assert.True(point.IsNotLockable);
        Assert.Equal(DataScopeResult.NotLockable, (await point.TryLock()).Result);
        using (var dataScope = await point.TryLock(AcquisitionMode.GetOnlyIgnoreState))
        {
            Assert.Equal(DataScopeResult.Retrieved, dataScope.Result);
            Assert.Equal(DataControlState.NotLockable, dataScope.GetControlState());
            Assert.Same(data, dataScope.Data);
            dataScope.SetControlState(DataControlState.None);
        }

        Assert.Equal(DataScopeResult.AlreadyExists, (await point.TryLock(AcquisitionMode.CreateOnly)).Result);
        Assert.False(point.IsLocked);
        Assert.True(point.DataEquals(data));
        Assert.True(point.DataEquals(point));
        Assert.False(point.DataEquals(new RecoveryData()));
        Assert.False(point.DataEquals((RecoveryData?)null));

        await scope.Stop();
        Assert.Equal(DataScopeResult.Shutdown, (await point.TryLock()).Result);
    }

    [Fact]
    public async Task DataIsNotAvailableWhileItIsBeingCreated()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var point = control.GetCrystal<AccessRoot>().Data.PointA;
        using var entered = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var creation = Task.Run(
            async () =>
            {
                using var dataScope = await point.TryLock(factory: _ =>
                {
                    entered.Release();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                    return new() { First = 1, };
                });
                return dataScope.Result;
            },
            TestContext.Current.CancellationToken);
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Null(await point.TryGet(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(DataScopeResult.Created, await creation);
        Assert.Equal(1, (await point.TryGet())!.First);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PinnedDataIsSavedAfterAnotherPointIsDeleted(int deleted)
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var points = GetPoints(control);
        var data = new RecoveryData[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            data[i] = await points[i].PinData();
            data[i].First = i + 1;
            Assert.True(points[i].IsPinned);
        }

        await points[deleted].DeleteData();
        Assert.Null(await points[deleted].TryGet());
        for (var i = 0; i < points.Length; i++)
        {
            if (i != deleted)
            {
                data[i].Second = 10;
                points[i].Set(new()); // Pinned data is not replaced.
                Assert.Same(data[i], await points[i].TryGet());
                Assert.True(await points[i].StoreData(StoreMode.ForceRelease));
                Assert.Same(data[i], await points[i].TryGet()); // Not released
                data[i].Second = 20;
            }
        }

        Assert.Equal(0, control.StorageControl.MemoryUsage);
        await scope.Stop();
        control = await scope.Start(x => x.Add<AccessRoot>());
        points = GetPoints(control);
        for (var i = 0; i < points.Length; i++)
        {
            var restored = await points[i].TryGet();
            Assert.Equal(i == deleted ? (-1, -1) : (i + 1, 20), restored is null ? (-1, -1) : (restored.First, restored.Second));
        }

        static StoragePoint<RecoveryData>[] GetPoints(CrystalControl control)
        {
            var root = control.GetCrystal<AccessRoot>().Data;
            return [root.PointA, root.PointB, root.PointC,];
        }
    }

    [Fact]
    public async Task UnpinnedDataIsReleased()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var root = control.GetCrystal<AccessRoot>().Data;
        (await root.PointA.PinData()).First = 1;
        foreach (var x in (StoragePoint<RecoveryData>[])[root.PointB, root.PointC,])
        {
            using var dataScope = await x.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
        }

        var usage = control.StorageControl.MemoryUsage;
        using (var dataScope = await root.PointA.TryLock(AcquisitionMode.GetOnlyIgnoreState))
        {
            dataScope.SetControlState(DataControlState.None);
        }

        Assert.False(root.PointA.IsPinned);
        Assert.True(control.StorageControl.MemoryUsage > usage);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        root = control.GetCrystal<AccessRoot>().Data;
        Assert.Equal((1, 2, 2), ((await root.PointA.TryGet())!.First, (await root.PointB.TryGet())!.First, (await root.PointC.TryGet())!.First));
    }

    [Fact]
    public async Task PinnedPointIsMovedToTheStorage()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var root = control.GetCrystal<AccessRoot>().Data;
        var point = new StoragePoint<RecoveryData>();
        var data = await point.PinData();
        data.First = 1;
        root.PointA = point;
        Assert.Same(data, await root.PointA.TryGet());
        Assert.True(root.PointA.IsEnabled && root.PointA.IsPinned);
        data.Second = 2;
        await control.Store(TestContext.Current.CancellationToken);
        data.Second = 3;
        await scope.Crash();

        control = await scope.Start(x => x.Add<AccessRoot>());
        data = (await control.GetCrystal<AccessRoot>().Data.PointA.TryGet())!;
        Assert.Equal((1, 3), (data.First, data.Second));
    }

    [Fact]
    public async Task UnrecordedChangeIsSavedWhenItIsQueued()
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<ReplayRoot>());
        var point = control.GetCrystal<ReplayRoot>().Data.Text;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Text = "a";
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var file = Assert.Single(scope.GetStorageFiles());
        (await point.TryGet())!.Unrecorded = "b";
        point.AddToSaveQueue();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (scope.GetStorageFiles().All(x => x == file))
        {
            await Task.Delay(20, timeout.Token);
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<ReplayRoot>());
        var data = (await control.GetCrystal<ReplayRoot>().Data.Text.TryGet())!;
        Assert.Equal(("a", "b"), (data.Text, data.Unrecorded));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssignedPointIsMovedToTheStorage(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, };
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var root = control.GetCrystal<AccessRoot>().Data;

        // The data was set before the point belonged to the crystal.
        var point = new StoragePoint<RecoveryData>();
        Assert.True(await point.StoreData(StoreMode.StoreOnly)); // No data
        point.Set(new() { First = 1, });
        Assert.False(point.IsEnabled);
        root.PointA = point;
        Assert.Equal(1, (await root.PointA.TryGet())!.First);
        Assert.True(root.PointA.IsEnabled);
        Assert.NotEqual(0ul, root.PointA.PointId);

        // The data is being changed when the point is assigned.
        point = new();
        point.Set(new() { First = 2, });
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            root.PointB = point;
            Assert.Same(dataScope.Data, await root.PointB.TryGet());
            dataScope.Data.Second = 3;
        }

        Assert.Equal(3, (await root.PointB.TryGet())!.Second);
        Assert.True(root.PointB.IsEnabled);
        Assert.NotEqual(root.PointA.PointId, root.PointB.PointId);
        if (journal)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<AccessRoot>());
        root = control.GetCrystal<AccessRoot>().Data;
        Assert.Equal(1, (await root.PointA.TryGet())!.First);
        var data = (await root.PointB.TryGet())!;
        Assert.Equal((2, 3), (data.First, data.Second));
        Assert.Null(await root.PointC.TryGet());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopiedIdentifierRefersToTheSameData(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, };
        var control = await scope.Start(x => x.Add<AccessRoot>());
        var root = control.GetCrystal<AccessRoot>().Data;
        using (var dataScope = await root.PointA.TryLock())
        {
            dataScope.Data!.First = 1;
        }

        // The data is available only in the crystal.
        var copy = TinyhandSerializer.Deserialize<StoragePoint<RecoveryData>>(TinyhandSerializer.Serialize(root.PointA))!;
        Assert.Equal(root.PointA.PointId, copy.PointId);
        Assert.Null(await copy.TryGet());
        var clone = TinyhandSerializer.CloneObject(root)!;
        Assert.Equal(root.PointA.PointId, clone.PointA.PointId);
        Assert.Null(await clone.PointA.TryGet());

        root.PointB = copy;
        Assert.Same(await root.PointA.TryGet(), await root.PointB.TryGet());
        Assert.Equal(root.PointA.PointId, root.PointB.PointId);
        await scope.Stop();
        control = await scope.Start(x => x.Add<AccessRoot>());
        root = control.GetCrystal<AccessRoot>().Data;
        Assert.Equal(1, (await root.PointB.TryGet())!.First);
    }

    [Fact]
    public async Task CloneOfAnIndependentPointContainsTheData()
    {
        var root = new AccessRoot();
        root.PointA.Set(new() { First = 1, });
        var clone = TinyhandSerializer.CloneObject(root)!;
        var data = (await clone.PointA.TryGet())!;
        Assert.Equal(1, data.First);
        Assert.NotSame(await root.PointA.TryGet(), data);
        data.First = 2;
        Assert.Equal(1, (await root.PointA.TryGet())!.First);
        Assert.Null(await clone.PointB.TryGet());

        // Without a crystal, the data is included in the serialized object.
        var restored = TinyhandSerializer.Deserialize<AccessRoot>(TinyhandSerializer.Serialize(clone))!;
        Assert.Equal(2, (await restored.PointA.TryGet())!.First);
        Assert.Null(TinyhandSerializer.Clone<StoragePoint<RecoveryData>?>(null));
    }

    [Fact]
    public async Task CollectionAcceptsChangesWhileAPointOfAnItemIsLocked()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<StoragePoint<AccessItem.GoshujinClass>>());
        var point = control.GetCrystal<StoragePoint<AccessItem.GoshujinClass>>().Data;
        AccessItem.GoshujinClass items;
        AccessItem item;
        DataScope<RecoveryData> child;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            items = dataScope.Data;
            await AddItem(items, 1);
            item = items.TryGet(1)!;
            child = await item.Point.TryLock();
        }

        using (child)
        {
            Assert.True(child.IsValid);
            await Task.Delay(500, TestContext.Current.CancellationToken); // The background task tries to release the collection.
            Assert.Same(items, await point.TryGet());
            await AddItem(items, 2);
            child.Data.First = 10;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (control.StorageControl.MemoryUsage != 0)
        {
            await Task.Delay(20, timeout.Token);
        }

        Assert.Equal(0, control.StorageControl.AvailableMemory - 1);
        await scope.Stop();
        control = await scope.Start(x => x.Add<StoragePoint<AccessItem.GoshujinClass>>());
        items = (await control.GetCrystal<StoragePoint<AccessItem.GoshujinClass>>().Data.TryGet())!;
        Assert.Equal(2, items.Count);
        Assert.Equal(10, (await items.TryGet(1)!.Point.TryGet())!.First);
        Assert.Null(await items.TryGet(2)!.Point.TryGet());

        static async Task AddItem(AccessItem.GoshujinClass items, int id)
        {
            for (var i = 0; i < 100; i++)
            {
                using (var writer = items.TryLock(id, AcquisitionMode.CreateOnly))
                {
                    if (writer is not null)
                    {
                        Assert.NotNull(writer.Commit());
                        return;
                    }
                }

                await Task.Delay(1, TestContext.Current.CancellationToken); // The background task is trying to release the collection at this moment.
            }

            Assert.Fail("The collection does not accept changes.");
        }
    }
}
