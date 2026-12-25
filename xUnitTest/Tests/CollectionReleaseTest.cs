// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// An item whose data can be changed while the collection does not accept writers.
/// </summary>
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record ReleasePointItem
{
    public ReleasePointItem()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<CallbackData> point = new();
}

/// <summary>
/// Verifies that a release that cannot be completed does not leave <c>RepeatableRead</c> collections closed, and does not prevent the changes from being saved.
/// </summary>
public class CollectionReleaseTest
{
    private static readonly CrystalOptions ShortDelay = new() { SaveDelay = TimeSpan.FromSeconds(1), };

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The background task tries to release the data.
    public async Task CollectionIsNotClosedWhileAChildPointIsLocked(bool isLimited)
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = isLimited ? 1 : CrystalOptions.DefaultMemoryUsageLimit, }, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        ReleaseNode node;
        DataScope<RecoveryData> childScope;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            node = dataScope.Data;
            childScope = await node.Point.TryLock();
        }

        using (childScope)
        {
            Assert.True(childScope.IsValid);
            if (isLimited)
            {
                var time = control.SystemTimeInSeconds;
                await WaitUntil(() => control.SystemTimeInSeconds >= time + 2);
            }

            Assert.False(await point.StoreData(StoreMode.TryRelease));
            Assert.Same(node, await point.TryGet());
            Assert.True(TrySet(node.Items, 1, 1));
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            Assert.Same(node, dataScope.Data);
            Assert.True(TrySet(node.Items, 1, 2));
        }

        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        Assert.Equal(2, (await point.TryGet())!.Items.TryGet(1)!.Value);
    }

    [Theory]
    [InlineData(false)] // A child point is locked.
    [InlineData(true)] // A collection has a writer.
    public async Task ChangesAreSavedAfterAFailedRelease(bool hasWriter)
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = scope.GetFilesInSavedMap();
        Assert.Single(previous);

        using (var writer = node.Items.TryLock(1))
        using (var writer2 = hasWriter ? node.Items.TryLock(2, AcquisitionMode.GetOrCreate) : null)
        using (var childScope = hasWriter ? default : await node.Point.TryLock())
        {
            Assert.NotNull(writer);
            Assert.True(hasWriter ? writer2 is not null : childScope.IsValid);
            if (!hasWriter)
            {// Only the child prevents the release.
                writer.Dispose();
            }

            Assert.False(await point.StoreData(StoreMode.TryRelease));
            if (hasWriter)
            {
                writer.Value = 2;
                Assert.NotNull(writer.Commit());
                writer.Dispose();
            }
            else
            {
                Assert.True(TrySet(node.Items, 1, 2));
            }

            // The release cannot be completed yet, but the change is saved after the delay.
            await WaitUntil(() => scope.GetFilesInSavedMap() is { Length: > 0, } files && !files.Order().SequenceEqual(previous.Order()));
            Assert.Same(node, await point.TryGet());
            await scope.Crash(false);
        }

        control = await scope.Start(x => x.Add<ReleaseRoot>());
        Assert.Equal(2, (await control.GetCrystal<ReleaseRoot>().Data.Node.TryGet())!.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task PinDataWaitsForTheWriterOfASuspendedRelease()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        Task<ReleaseNode> task;
        using (var writer = node.Items.TryLock(1))
        {
            Assert.NotNull(writer);
            Assert.False(await point.StoreData(StoreMode.TryRelease));
            task = point.PinData().AsTask();
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted); // The collection is closed, so this object must not be pinned.
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
        }

        var pinned = await task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.NotSame(node, pinned);
        Assert.Equal(2, pinned.Items.TryGet(1)!.Value);
        for (var i = 3; i < 6; i++)
        {
            Assert.True(TrySet(pinned.Items, 1, i));
            Assert.True(await point.StoreData(StoreMode.TryRelease)); // The pinned data is saved, and stays in memory.
            Assert.Same(pinned, await point.PinData());
        }

        Assert.Equal(0, control.StorageControl.MemoryUsage);
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        Assert.Equal(5, (await control.GetCrystal<ReleaseRoot>().Data.Node.TryGet())!.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task DataPinnedDuringASuspendedReleaseAcceptsChangesAgain()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        var node = await SetNode(point, 1);
        using (var writer = node.Items.TryLock(1))
        {
            Assert.NotNull(writer);
            Assert.False(await point.StoreData(StoreMode.TryRelease));
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.SetControlState(DataControlState.Pinned);
        }

        await WaitUntil(async () => (await point.TryGet()) != node); // In the background
        Assert.True(point.IsPinned);
        var pinned = (await point.TryGet())!;
        Assert.True(TrySet(pinned.Items, 1, 2));
        Assert.Same(pinned, await point.PinData());
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            Assert.Same(pinned, dataScope.Data);
            dataScope.SetControlState(DataControlState.None);
        }

        Assert.True(control.StorageControl.MemoryUsage > 0);
        Assert.True(await point.StoreData(StoreMode.TryRelease));
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        Assert.Equal(2, (await point.TryGet())!.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task CrystalCollectionAcceptsWritersAfterAFailedRelease()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        var crystal = control.GetCrystal<ReleaseItem.GoshujinClass>();
        var items = crystal.Data;
        using (var writer = items.TryLock(1, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            Assert.True(TrySet(items, 2, 2));

            await CancelRelease(control);
            Assert.True(TrySet(items, 3, 3));
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
        }

        Assert.Same(items, crystal.Data); // The data can be used as before.
        Assert.True(TrySet(items, 4, 4));
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.NotSame(items, crystal.Data);
        Assert.Equal([1, 2, 3, 4], crystal.Data.GetArray().Select(x => x.Value).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrystalCollectionThatIsChangedAllTheTimeIsReleased(bool isCanceled)
    {
        await using var scope = new RecoveryScope { HasStorage = false, Options = new() { TimeoutUntilForcedRelease = isCanceled ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(300), }, };
        var control = await scope.Start(x => x.Add<ReleasePointItem.GoshujinClass>());
        var crystal = control.GetCrystal<ReleasePointItem.GoshujinClass>();
        var items = crystal.Data;
        Assert.True(TryAdd(items, 1));
        CallbackData data;
        using (var dataScope = await items.TryGet(1)!.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
        }

        data.Serialized = () => data.Value++; // The point has no file, so the crystal is changed.
        if (isCanceled)
        {// The collection has been closed by several attempts.
            await CancelRelease(control);
            await WaitUntil(() => TryAdd(items, 2)); // If the background task is saving the crystal, it opens the collection afterwards.
            data.Serialized = null;
            await WaitUntil(() => crystal.State == CrystalState.Initial); // In the background
        }
        else
        {
            await control.StoreAndRelease(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }

        Assert.NotSame(items, crystal.Data);
        Assert.True((await crystal.Data.TryGet(1)!.Point.TryGet())!.Value > 0);
        Assert.Equal(isCanceled, crystal.Data.TryGet(2) is not null);
        Assert.True(TryAdd(crystal.Data, 3));
        await scope.Stop();

        static bool TryAdd(ReleasePointItem.GoshujinClass items, int id)
        {
            using var writer = items.TryLock(id, AcquisitionMode.CreateOnly);
            return writer?.Commit() is not null;
        }
    }

    [Fact]
    public async Task VolatileCrystalIsReleasedOnlyOnce()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        using (var writer = node.Items.TryLock(1, AcquisitionMode.GetOrCreate))
        {// The release is suspended, and the settings are changed in the meantime.
            Assert.NotNull(writer);
            Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            crystal.Configure(scope.GetConfiguration<ReleaseNode>() with { IsVolatile = true, });
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        }

        // The background task releases the data once. Otherwise, it would discard the new data in each second.
        await WaitUntil(() => crystal.Data != node);
        Assert.False(IsReleaseSuspended(crystal));
        Assert.True(TrySet(crystal.Data.Items, 1, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberCollectionOfCrystalAcceptsWritersAfterTheWriterHasFinished(bool isCanceled)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        using (var writer = node.Items.TryLock(1, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            if (isCanceled)
            {
                await CancelRelease(control);
            }
            else
            {
                Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            }

            Assert.Same(node, crystal.Data);
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
        }

        // The background task completes the release, so that the data is loaded again.
        await WaitUntil(() => TrySet(crystal.Data.Items, 2, 2));
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseNode>());
        Assert.Equal([1, 2], control.GetCrystal<ReleaseNode>().Data.Items.GetArray().Select(x => x.Value).Order());
    }

    [Fact]
    public async Task ChangesOfCrystalAreSavedAfterAFailedRelease()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasJournal = false, Options = ShortDelay, };
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        Assert.True(TrySet(node.Items, 1, 1));
        using (var writer = node.Items.TryLock(1))
        using (var writer2 = node.Items.TryLock(2, AcquisitionMode.CreateOnly))
        {
            Assert.True(writer is not null && writer2 is not null);
            Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            await scope.WaitForFiler();
            var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseNode)));
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
            writer.Dispose();
            await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(ReleaseNode)) is [{ } snapshot,] && snapshot != previous);
            Assert.Same(node, crystal.Data); // The release cannot be completed yet.
            await scope.Crash(false);
        }

        control = await scope.Start(x => x.Add<ReleaseNode>());
        Assert.Equal(2, control.GetCrystal<ReleaseNode>().Data.Items.TryGet(1)!.Value);
    }

    [Theory]
    [InlineData(StoreMode.TryRelease)]
    [InlineData(StoreMode.ForceRelease)]
    public async Task MemberCollectionOfCrystalIsNotClosedByAFailedWrite(StoreMode mode)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        Assert.True(TrySet(node.Items, 1, 1));
        await scope.WaitForFiler();
        Directory.Move(scope.DataDirectory, scope.DataDirectory + "-moved");
        await File.WriteAllTextAsync(scope.DataDirectory, "Blocks the directory", TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.Same(node, crystal.Data);
        Assert.True(TrySet(node.Items, 1, 2));

        File.Delete(scope.DataDirectory);
        Directory.Move(scope.DataDirectory + "-moved", scope.DataDirectory);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.NotSame(node, crystal.Data);
        Assert.Equal(2, crystal.Data.Items.TryGet(1)!.Value);
    }

    [Fact]
    public async Task MemberCollectionOfCrystalIsReleasedByForce()
    {
        await using var scope = new RecoveryScope { Options = new() { TimeoutUntilForcedRelease = TimeSpan.FromMilliseconds(300), }, };
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        var node = crystal.Data;
        Assert.True(TrySet(node.Items, 1, 1));
        using (var writer = node.Items.TryLock(1))
        {// Not disposed until the release has been completed
            Assert.NotNull(writer);
            await control.StoreAndRelease(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }

        Assert.NotSame(node, crystal.Data);
        Assert.Equal(1, crystal.Data.Items.TryGet(1)!.Value);
        Assert.True(TrySet(crystal.Data.Items, 1, 2));
    }

    [Theory]
    [InlineData(StoreMode.TryRelease)]
    [InlineData(StoreMode.ForceRelease)]
    public async Task ChangeDuringTheReleaseOfCrystalIsKept(StoreMode mode)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var crystal = control.GetCrystal<CallbackData>();
        var data = crystal.Data;
        data.Serialized = () =>
        {// After the serialization
            data.Serialized = null;
            data.Value = 2;
        };

        Assert.Equal(CrystalResult.Success, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.NotSame(data, crystal.Data);
        Assert.Equal(2, crystal.Data.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CollectionInAStoragePointIsReleasedByForce(bool isMember, bool isShutdown)
    {
        await using var scope = new RecoveryScope { Options = new() { TimeoutUntilForcedRelease = TimeSpan.FromMilliseconds(500), }, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var items = await GetItems(control, isMember);
        Assert.True(TrySet(items, 1, 1));
        using (var writer = items.TryLock(1))
        {// Not disposed until the release has been completed
            Assert.NotNull(writer);
            writer.Value = 2;
            var task = isShutdown ? scope.Stop() : control.StoreAndRelease(TestContext.Current.CancellationToken);
            await task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }

        if (!isShutdown)
        {
            Assert.Equal(0, control.StorageControl.MemoryUsage);
            items = await GetItems(control, isMember);
            Assert.True(TrySet(items, 2, 2));
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<ReleaseRoot>());
        items = await GetItems(control, isMember);
        Assert.Equal(1, items.TryGet(1)!.Value);
        Assert.Equal(isShutdown ? null : 2, items.TryGet(2)?.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionInAStoragePointAcceptsWritersAfterACancellation(bool isMember)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var items = await GetItems(control, isMember);
        using (var writer = items.TryLock(1, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            await CancelRelease(control);
            if (!isMember)
            {// The background task opens the collection. If it is a member of the data, this is only possible after the writer has finished.
                await WaitUntil(() => TrySet(items, 2, 2));
            }

            writer.Value = 1;
            Assert.NotNull(writer.Commit());
        }

        await WaitUntil(async () => TrySet(await GetItems(control, isMember), 2, 2));
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        items = await GetItems(control, isMember);
        Assert.Equal([1, 2], items.GetArray().Select(x => x.Value).Order());
    }

    /// <summary>
    /// Cancels <see cref="CrystalControl.StoreAndRelease(CancellationToken)"/> while it waits for a writer.
    /// </summary>
    private static async Task CancelRelease(CrystalControl control)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = control.StoreAndRelease(cancellation.Token);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private static bool IsReleaseSuspended(ICrystal crystal)
        => (bool)crystal.GetType().GetProperty("IsReleaseSuspended")!.GetValue(crystal)!;

    private static async Task<ReleaseItem.GoshujinClass> GetItems(CrystalControl control, bool isMember)
    {
        var root = control.GetCrystal<ReleaseRoot>().Data;
        if (isMember)
        {
            using var dataScope = await root.Node.TryLock();
            Assert.True(dataScope.IsValid);
            return dataScope.Data.Items;
        }
        else
        {
            using var dataScope = await root.Items.TryLock();
            Assert.True(dataScope.IsValid);
            return dataScope.Data;
        }
    }

    private static async Task<ReleaseNode> SetNode(StoragePoint<ReleaseNode> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        Assert.True(TrySet(dataScope.Data.Items, 1, value));
        return dataScope.Data;
    }

    private static bool TrySet(ReleaseItem.GoshujinClass items, int id, int value)
    {
        using var writer = items.TryLock(id, AcquisitionMode.GetOrCreate);
        writer?.Value = value;
        return writer?.Commit() is not null;
    }
}
