// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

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

[TinyhandObject(Structural = true)]
public partial class LargeDefaultData
{
    [Key(0)]
    public partial string Text { get; set; } = new('a', 1_000);
}

[TinyhandObject(Structural = true)]
public partial class LargeDefaultRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<LargeDefaultData> point = new();
}

[TinyhandObject(Structural = true)]
public partial class ReleaseCallbackData
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> point = new();

    /// <summary>
    /// Gets or sets the action that is called after the members are written.
    /// </summary>
    [IgnoreMember]
    public Action? Serialized { get; set; }

    [TinyhandOnSerialized]
    private void OnSerialized()
        => this.Serialized?.Invoke();
}

[TinyhandObject(Structural = true)]
public partial class ReleaseCallbackRoot
{
    [Key(0, PropertyName = "Blocked", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReleaseCallbackData> blocked = new();

    [Key(1, PropertyName = "Other", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> other = new();
}

/// <summary>
/// Verifies that collections accept changes after a release that could not be completed, and that changes are saved without an explicit request.
/// </summary>
public class StorageReleaseTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int MinimumDataSize = 256; // The minimum size of an object in MemoryUsage.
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
        using (var writer = node.Items.TryLock(1, AcquisitionMode.GetOnly))
        {
            Assert.NotNull(writer);
            Assert.False(await point.StoreData(StoreMode.TryRelease)); // The collection has a writer.
            Assert.Same(node, await point.TryGet());
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
        }

        // The release is completed regardless of the memory usage and the save delay.
        await WaitUntil(async () => (await point.TryGet()) != node);
        Assert.Equal(2, (await point.TryGet())!.Items.TryGet(1)!.Value);
        await SetNode(point, 3);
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
        using (var writer = node.Items.TryLock(1, AcquisitionMode.GetOnly))
        {
            Assert.NotNull(writer);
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

    [Fact]
    public async Task DataInMemoryIsAvailableWhileTheStorageControlIsBusy()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var root = control.GetCrystal<RandomRoot>().Data;
        await CreateItems(root, 0, 2);
        await scope.StopBackgroundTask();
        Assert.True(IsAvailable());

        bool IsAvailable()
        {// The lock is also held while the metadata of a storage is serialized.
            var lockObject = (Lock)typeof(StorageControl).GetField("lowestLockObject", PrivateFlags)!.GetValue(control.StorageControl)!;
            using (lockObject.EnterScope())
            {
                return Task.Run(Access).Wait(TimeSpan.FromSeconds(10));
            }
        }

        async Task Access()
        {
            for (var i = 0; i < 2; i++)
            {
                var point = root.Items.IdChain.FindFirst(i)!.Point;
                Assert.NotNull(await point.TryGet());
                using var dataScope = await point.TryLock();
                Assert.True(dataScope.IsRetrieved);
            }
        }
    }

    [Fact]
    public async Task RecentlyUsedDataStaysInMemory()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 10 * MinimumDataSize, }, };
        var control = await scope.Start(x => x.Add<RandomRoot>(), false); // This test calls the method of the background task.
        var root = control.GetCrystal<RandomRoot>().Data;
        await CreateItems(root, 0, 20);
        Assert.Equal(20 * MinimumDataSize, control.StorageControl.MemoryUsage);
        await ReleaseExcess(control);
        AssertLoaded(root, 20, Enumerable.Range(10, 10));

        // Used in different ways, and loaded again.
        Assert.NotNull(await GetPoint(root, 10).TryGet());
        using (var dataScope = await GetPoint(root, 11).TryLock())
        {
            Assert.True(dataScope.IsValid);
        }

        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(await GetPoint(root, i).TryGet());
        }

        await ReleaseExcess(control);
        AssertLoaded(root, 20, [0, 1, 2, 3, 4, 10, 11, 17, 18, 19]);
        Assert.Equal(10 * MinimumDataSize, control.StorageControl.MemoryUsage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseEndsAlthoughDataIsLoadedAgain(bool isTerminated)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseCallbackRoot>(), false);
        var root = control.GetCrystal<ReleaseCallbackRoot>().Data;
        var other = control.CreateCrystal<ReleaseCallbackRoot>(scope.GetConfiguration<ReleaseCallbackRoot>("Other")).Data;
        root.Blocked.Set(new());
        other.Blocked.Set(new());
        Assert.True(await root.Blocked.StoreData(StoreMode.TryRelease));
        Assert.True(await other.Blocked.StoreData(StoreMode.TryRelease));

        // Another thread uses one of the points while the other one is being released, so there is always data in memory.
        var count = 0;
        Load(root.Blocked, other.Blocked);
        var task = isTerminated ? scope.Stop() : control.StoreAndRelease(TestContext.Current.CancellationToken);
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        var isCompleted = task.IsCompleted;
        count = int.MinValue; // Ends the release in any case.
        await task;
        Assert.True(isCompleted);

        void Load(StoragePoint<ReleaseCallbackData> point, StoragePoint<ReleaseCallbackData> next)
        {
            if (Interlocked.Increment(ref count) > 0)
            {
                point.TryGet().AsTask().GetAwaiter().GetResult()!.Serialized = () => Load(next, point);
            }
        }
    }

    [Fact]
    public async Task DataThatIsUsedAllTheTimeIsReleased()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<ReleaseCallbackRoot>(), false);
        var root = control.GetCrystal<ReleaseCallbackRoot>().Data;
        root.Blocked.Set(new());
        root.Other.Set(new() { First = 1, });
        var blocked = (await root.Blocked.TryGet())!;
        using (var dataScope = await blocked.Point.TryLock())
        {// The parent of the locked point cannot be released.
            Assert.True(dataScope.IsValid);
            var count = 0;
            blocked.Serialized = () =>
            {// The other data is used during each attempt to release something, but not loaded again.
                count++;
                if (HasData(root.Other))
                {
                    _ = root.Other.TryGet();
                }
            };

            await ReleaseStorage(control);
            Assert.InRange(count, 1, 3);
            Assert.False(HasData(root.Other));
            Assert.True(HasData(root.Blocked));
        }

        blocked.Serialized = null;
        Assert.Equal(1, (await root.Other.TryGet())!.First);
    }

    [Fact]
    public async Task ReleaseDoesNotWaitForDataThatIsLoadedInTheMeantime()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>(), false);
        var root = control.GetCrystal<RandomRoot>().Data;
        await CreateItems(root, 0, 2);
        var (locked, released) = (GetPoint(root, 0), GetPoint(root, 1));
        Task task;
        using (var dataScope = await locked.TryLock())
        {
            Assert.True(dataScope.IsValid);
            task = control.StoreAndRelease(TestContext.Current.CancellationToken);
            await WaitUntil(() => Task.FromResult(!HasData(released)));
            dataScope.Data.Value = 10;
        }

        using (var dataScope = await released.TryLock())
        {// The data is used again. The release only waits for the scope that existed before.
            Assert.True(dataScope.IsRetrieved);
            dataScope.Data.Value = 11;
            await task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.False(HasData(locked));
            Assert.True(HasData(released));
        }

        await scope.Stop();
        control = await scope.Start(x => x.Add<RandomRoot>());
        root = control.GetCrystal<RandomRoot>().Data;
        Assert.Equal(10, (await GetPoint(root, 0).TryGet())!.Value);
        Assert.Equal(11, (await GetPoint(root, 1).TryGet())!.Value);
    }

    [Fact]
    public async Task MemoryUsageIsUpdatedWhenTheDataIsSaved()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<MigrationRoot>(), false);
        var root = control.GetCrystal<MigrationRoot>().Data;
        root.Text.Set(new('a', 1_000));
        Assert.InRange(control.StorageControl.MemoryUsage, 1_000, 1_010);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        Assert.NotNull(await control.GetCrystal<MigrationRoot>().Data.Text.TryGet());
        Assert.InRange(control.StorageControl.MemoryUsage, 1_000, 1_010);
    }

    [Fact]
    public async Task DefaultDataCountsUntilItIsSaved()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<LargeDefaultRoot>(), false);
        using (var dataScope = await control.GetCrystal<LargeDefaultRoot>().Data.Point.TryLock())
        {
            Assert.True(dataScope.IsCreated);
            Assert.Equal(1_000, dataScope.Data.Text.Length);
        }

        Assert.Equal(MinimumDataSize, control.StorageControl.MemoryUsage);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(control.StorageControl.MemoryUsage, 1_000, 1_010);
    }

    private static async Task CreateItems(RandomRoot root, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            using (root.Items.LockObject.EnterScope())
            {
                root.Items.Add(new(i));
            }

            using var dataScope = await GetPoint(root, i).TryLock();
            Assert.True(dataScope.IsCreated);
            dataScope.Data.Value = i;
        }
    }

    private static bool HasData<TData>(StoragePoint<TData> point)
        where TData : class
    {
        var storageObject = typeof(StoragePoint<TData>).GetField("storageObject", PrivateFlags)!.GetValue(point)!;
        return (bool)storageObject.GetType().GetProperty("HasData", PrivateFlags)!.GetValue(storageObject)!;
    }

    private static void AssertLoaded(RandomRoot root, int count, IEnumerable<int> expected)
        => Assert.Equal(expected, Enumerable.Range(0, count).Where(x => HasData(GetPoint(root, x))));

    private static Task<bool> ReleaseStorage(CrystalControl control)
        => (Task<bool>)typeof(StorageControl).GetMethod("ReleaseStorage", PrivateFlags)!.Invoke(control.StorageControl, [TestContext.Current.CancellationToken])!;

    private static async Task ReleaseExcess(CrystalControl control)
    {// The method returns after a limited time, so several calls are necessary if the files are written slowly.
        for (var i = 0; control.StorageControl.StorageReleaseRequired; i++)
        {
            Assert.True(i < 100);
            await ReleaseStorage(control);
        }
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
}
