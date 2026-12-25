// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// A member that calls an action while it is being connected to its parent.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class ConnectionProbe : StoragePoint<RecoveryData2>, IStructuralObject
{
    public static AsyncLocal<Action?> Connecting { get; } = new();

    void IStructuralObject.SetupStructure(IStructuralObject? parent, int key)
    {
        if (parent?.StructuralRoot is not null)
        {// The data has been deserialized.
            Connecting.Value?.Invoke();
        }

        ((IStructuralObject)this).SetParentAndKey(parent, key);
    }
}

[TinyhandObject(Structural = true)]
public partial class ConnectionNode
{
    [Key(0, PropertyName = "Probe", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ConnectionProbe probe = new();

    [Key(1, PropertyName = "Child", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> child = new();
}

[TinyhandObject(Structural = true)]
public partial class ConnectionRoot
{
    [Key(0, PropertyName = "Node", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ConnectionNode> node = new();
}

/// <summary>
/// Verifies that data is not lost without notice if a storage point is used while the object that contains it is loaded or released by another thread.
/// </summary>
public class ReleasedParentTest
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NewPointIsRejectedAfterTheReleaseOfItsParent(bool isCrystal, bool hasJournal)
    {// A thread has got the parent, but has not used the point yet.
        await using var scope = new RecoveryScope { HasJournal = hasJournal, };
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var root = control.GetCrystal<ReleaseRoot>().Data;
        var node = await root.Node.PinData();
        using (var dataScope = await root.Node.TryLock())
        {
            dataScope.SetControlState(DataControlState.None);
        }

        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        if (isCrystal)
        {
            await CheckRejected(root.Items);
            Assert.NotNull(await root.Node.TryGet()); // A point that has been used before does not depend on the parent.
        }
        else
        {
            await CheckRejected(node.Point);
        }

        // The current parent accepts the data.
        root = control.GetCrystal<ReleaseRoot>().Data;
        if (isCrystal)
        {
            using var dataScope = await root.Items.TryLock();
            Assert.True(dataScope.IsValid);
            using var writer = dataScope.Data.TryLock(1, AcquisitionMode.GetOrCreate)!;
            writer.Value = 1;
            Assert.NotNull(writer.Commit());
        }
        else
        {
            using var dataScope = await (await root.Node.TryGet())!.Point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 1;
        }

        await (hasJournal ? scope.Crash() : scope.Stop());
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        root = control.GetCrystal<ReleaseRoot>().Data;
        Assert.Equal(1, isCrystal ? (await root.Items.TryGet())?.TryGet(1)?.Value : (await (await root.Node.TryGet())!.Point.TryGet())?.First);

        static async Task CheckRejected<TData>(StoragePoint<TData> point)
            where TData : class
        {
            Assert.Equal(0ul, point.PointId);
            for (var i = 0; i < 2; i++)
            {
                using var dataScope = await point.TryLock();
                Assert.Equal(DataScopeResult.Obsolete, dataScope.Result);
                Assert.Null(await point.TryGet());
                Assert.False(point.IsEnabled);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await point.PinData());
            await point.DeleteData();
            Assert.Equal(0ul, point.PointId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PointAccessedBeforeItsParentWasAddedIsRejectedAfterTheRelease(bool hasData)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<MigrationRoot>());
        var crystal = control.GetCrystal<MigrationRoot>();
        await control.Store(TestContext.Current.CancellationToken);
        var root = crystal.Data;
        await control.StoreAndRelease(TestContext.Current.CancellationToken);

        StoragePoint<string> point = new();
        Assert.False(point.IsEnabled);
        if (hasData)
        {
            point.Set("a");
        }

        root.Text = point; // A change of the old object is not saved.
        using (var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, _ => "b"))
        {
            Assert.Equal(hasData ? DataScopeResult.Retrieved : DataScopeResult.Obsolete, dataScope.Result);
        }

        Assert.Equal((0ul, false), (point.PointId, point.IsEnabled)); // The data is not moved to the storage, where nothing would refer to it.
        await point.DeleteData();
        Assert.Null(await point.TryGet());
        Assert.Null(await crystal.Data.Text.TryGet());
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Empty(scope.GetStorageFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PointUsedDuringTheReleaseOfItsParentIsSaved(bool isCrystal)
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        ControlledFiler? filer = null;
        var isReleased = false;
        scope.Preparing = x => filer = new(x, work => isReleased && (isCrystal ? work.Path.Contains(nameof(ReleaseRoot), StringComparison.Ordinal) : ControlledFiler.IsStorageFile(work)));
        var control = await scope.Start(x => x.Add<ReleaseRoot>());
        var crystal = control.GetCrystal<ReleaseRoot>();
        var root = crystal.Data;
        using (var dataScope = await root.Node.TryLock())
        {
            using var writer = dataScope.Data!.Items.TryLock(1, AcquisitionMode.GetOrCreate)!;
            Assert.NotNull(writer.Commit());
        }

        var node = (await root.Node.TryGet())!;
        filer!.Block();
        Volatile.Write(ref isReleased, true);
        var release = isCrystal ? crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken) : (Task)root.Node.StoreData(StoreMode.TryRelease);
        await filer.WriteStarted;

        // The parent has been serialized without the identifiers of these points.
        if (isCrystal)
        {
            using var dataScope = await root.Items.TryLock();
            Assert.True(dataScope.IsValid);
            using var writer = dataScope.Data.TryLock(2, AcquisitionMode.GetOrCreate)!;
            Assert.NotNull(writer.Commit());
        }
        else
        {
            using var dataScope = await node.Point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
        }

        filer.Continue(ControlledFiler.WriteMode.Write);
        await release;
        await scope.Stop();
        control = await scope.Start(x => x.Add<ReleaseRoot>());
        root = control.GetCrystal<ReleaseRoot>().Data;
        if (isCrystal)
        {
            Assert.NotNull((await root.Items.TryGet())?.TryGet(2));
        }
        else
        {
            Assert.Equal(2, (await (await root.Node.TryGet())!.Point.TryGet())?.First);
        }
    }

    [Fact]
    public async Task DataIsConnectedBeforeOtherThreadsCanUseIt()
    {// Otherwise, a storage point in the data does not find its own data, and new data replaces it.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<ConnectionRoot>());
        var point = control.GetCrystal<ConnectionRoot>().Data.Node;
        using (var dataScope = await point.TryLock())
        {
            using var childScope = await dataScope.Data!.Child.TryLock();
            childScope.Data!.First = 1;
        }

        Assert.True(await point.StoreData(StoreMode.TryRelease));
        Task<ConnectionNode?>? task = null;
        ConnectionProbe.Connecting.Value = () =>
        {
            task ??= Task.Run(async () =>
            {
                var node = await point.TryGet();
                using var childScope = await node!.Child.TryLock();
                childScope.Data!.First++;
                return (ConnectionNode?)node;
            });

            task.Wait(TimeSpan.FromMilliseconds(100)); // The other thread waits until the data is connected.
        };
        Assert.NotNull(await point.TryGet());
        Assert.NotNull(task);
        var node = await task;
        Assert.Equal(2, (await node!.Child.TryGet())!.First);
        await scope.Stop();
        control = await scope.Start(x => x.Add<ConnectionRoot>());
        Assert.Equal(2, (await (await control.GetCrystal<ConnectionRoot>().Data.Node.TryGet())!.Child.TryGet())!.First);
    }
}
