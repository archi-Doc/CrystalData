// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record ReleaseItem
{
    public ReleaseItem()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "Value")]
    private int value;
}

[TinyhandObject(Structural = true)]
public partial class ReleaseNode
{
    [Key(0, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ReleaseItem.GoshujinClass items = new();

    [Key(1, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> point = new();
}

[TinyhandObject(Structural = true)]
public partial class ReleaseRoot
{
    [Key(0, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReleaseItem.GoshujinClass> items = new();

    [Key(1, PropertyName = "Node", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReleaseNode> node = new();
}

/// <summary>
/// Verifies that collections accept changes after a release that could not be completed, and that changes are saved without an explicit request.
/// </summary>
public class StorageReleaseTest
{
    private static readonly CrystalOptions ShortDelay = new() { SaveDelay = TimeSpan.FromSeconds(1), };

    [Fact]
    public async Task CollectionInUseIsNotClosedByTheMemoryLimit()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Items;
        ReleaseItem.GoshujinClass items;
        ReleaseItem.WriterClass? writer;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            items = dataScope.Data;
            writer = items.TryLock(1, AcquisitionMode.GetOrCreate);
        }

        using (writer)
        {
            Assert.NotNull(writer);
            await Task.Delay(500, TestContext.Current.CancellationToken); // The background task tries to release the collection.
            Assert.Same(items, await point.TryGet());
            using (var writer2 = items.TryLock(2, AcquisitionMode.GetOrCreate))
            {
                Assert.NotNull(writer2);
                writer2.Value = 20;
                Assert.NotNull(writer2.Commit());
            }

            writer.Value = 10;
            Assert.NotNull(writer.Commit());
        }

        await WaitUntil(() => Task.FromResult(control.StorageControl.MemoryUsage == 0));
        await scope.Stop();

        control = await scope.Start(x => x.Add<ReleaseRoot>());
        items = (await control.GetCrystal<ReleaseRoot>().Data.Items.TryGet())!;
        Assert.Equal(10, items.TryGet(1)!.Value);
        Assert.Equal(20, items.TryGet(2)!.Value);
    }

    [Fact]
    public async Task SuspendedReleaseIsCompletedInTheBackground()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        using (var dataScope = await node.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            Assert.False(await point.StoreData(StoreMode.TryRelease)); // The child is locked.
            Assert.Same(node, await point.TryGet());
            dataScope.Data.First = 2;
        }

        // The release is completed regardless of the memory usage and the save delay.
        await WaitUntil(async () => (await point.TryGet()) != node);
        await SetNode(point, 3);
        Assert.Equal(2, (await (await point.TryGet())!.Point.TryGet())!.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedReleaseIsCompletedWhenTheDataIsAcquired(bool pin)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        using (var dataScope = await node.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            Assert.False(await point.StoreData(StoreMode.TryRelease));
        }

        if (pin)
        {
            var pinned = await point.PinData();
            SetItem(pinned.Items, 2);
            Assert.True(await point.StoreData(StoreMode.TryRelease)); // The pinned data is saved, and continues to accept changes.
            Assert.Same(pinned, await point.TryGet());
            SetItem(pinned.Items, 3);
        }
        else
        {
            await SetNode(point, 3);
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        node = (await control.GetCrystal<ReleaseRoot>().Data.Node.TryGet())!;
        Assert.Equal(3, node.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task CollectionAcceptsChangesAfterFailedWrite()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        await scope.WaitForFiler();
        var movedDirectory = scope.StorageDirectory + "-moved";
        Directory.Move(scope.StorageDirectory, movedDirectory);
        await File.WriteAllTextAsync(scope.StorageDirectory, "Blocks storage writes", TestContext.Current.CancellationToken);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => point.StoreData(StoreMode.TryRelease));
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            Assert.Same(node, dataScope.Data); // The data is still available.
        }
        finally
        {
            File.Delete(scope.StorageDirectory);
            Directory.Move(movedDirectory, scope.StorageDirectory);
        }

        await SetNode(point, 2);
        Assert.Equal(2, (await point.TryGet())!.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task CollectionAcceptsChangesWhileTheStorageIsNotAvailable()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Items;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var movedDirectory = scope.StorageDirectory + "-moved";
        Directory.Move(scope.StorageDirectory, movedDirectory);
        await File.WriteAllTextAsync(scope.StorageDirectory, "Blocks storage writes", TestContext.Current.CancellationToken);
        ReleaseItem.GoshujinClass items;
        try
        {
            using (var dataScope = await point.TryLock())
            {
                Assert.True(dataScope.IsValid);
                items = dataScope.Data;
                SetItem(items, 1);
            }

            await Task.Delay(300, TestContext.Current.CancellationToken); // The background task tries to release the collection.
            for (var i = 2; i <= 10; i++)
            {// The collection is closed only while the background task is trying.
                await WaitUntil(() =>
                {
                    using var writer = items.TryLock(1, AcquisitionMode.GetOnly);
                    writer?.Value = i;
                    return Task.FromResult(writer?.Commit() is not null);
                });
            }

            Assert.Same(items, await point.TryGet());
        }
        finally
        {
            File.Delete(scope.StorageDirectory);
            Directory.Move(movedDirectory, scope.StorageDirectory);
        }

        await WaitUntil(() => Task.FromResult(control.StorageControl.MemoryUsage == 0));
        await scope.Stop();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        items = (await control.GetCrystal<ReleaseRoot>().Data.Items.TryGet())!;
        Assert.Equal(10, items.TryGet(1)!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAreSavedAfterTheDelay(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Items;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            SetItem(dataScope.Data, 1);
        }

        await WaitUntil(() => Task.FromResult(scope.GetStorageFiles().Length > 0));
        var items = (await point.TryGet())!;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var file = Assert.Single(scope.GetStorageFiles());

        SetItem(items, 2); // Commit() replaces the existing record.
        await WaitUntil(() => Task.FromResult(scope.GetStorageFiles().Any(x => x != file)));
        if (!journal)
        {// The metadata is also saved.
            await WaitUntil(() => Task.FromResult(!File.Exists(file)));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        items = (await control.GetCrystal<ReleaseRoot>().Data.Items.TryGet())!;
        Assert.Equal(2, items.TryGet(1)!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeOfRootCollectionIsSavedAfterTheDelay(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        var crystal = control.GetCrystal<ReleaseItem.GoshujinClass>();
        SetItem(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseItem.GoshujinClass)));

        SetItem(crystal.Data, 2);
        var path = await WaitForSnapshot<ReleaseItem.GoshujinClass>(scope, previous);
        var data = TinyhandSerializer.DeserializeFromUtf8<ReleaseItem.GoshujinClass>(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken))!;
        Assert.Equal(2, data.TryGet(1)!.Value);
    }

    [Fact]
    public async Task InlineDataIsSavedAfterTheDelay()
    {
        await using var scope = new RecoveryScope { HasStorage = false, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var crystal = control.GetCrystal<ReleaseRoot>();
        await SetNode(crystal.Data.Node, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseRoot)));

        var node = (await crystal.Data.Node.TryGet())!;
        using (var dataScope = await node.Point.TryLock())
        {// The data of a point stored in the data of another point.
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 5;
        }

        await WaitForSnapshot<ReleaseRoot>(scope, previous);
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        node = (await control.GetCrystal<ReleaseRoot>().Data.Node.TryGet())!;
        Assert.Equal(1, node.Items.TryGet(1)!.Value);
        Assert.Equal(5, (await node.Point.TryGet())!.First);
    }

    private static async Task<ReleaseNode> SetNode(StoragePoint<ReleaseNode> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        SetItem(dataScope.Data.Items, value);
        return dataScope.Data;
    }

    private static void SetItem(ReleaseItem.GoshujinClass items, int value)
    {
        using var writer = items.TryLock(1, AcquisitionMode.GetOrCreate);
        Assert.NotNull(writer);
        writer.Value = value;
        Assert.NotNull(writer.Commit());
    }

    private static async Task<string> WaitForSnapshot<TData>(RecoveryScope scope, string previous)
    {
        string? path = null;
        await WaitUntil(() =>
        {
            path = scope.GetSnapshots(scope.DataDirectory, typeof(TData).Name).FirstOrDefault(x => x != previous);
            return Task.FromResult(path is not null);
        });

        await scope.WaitForFiler(); // The file may be being written.
        return path!;
    }

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }
}
