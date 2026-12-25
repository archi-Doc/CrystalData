// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Reflection;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class LockedPointData
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<byte[]> point = new();
}

/// <summary>
/// Verifies that a locked storage point does not delay the background saves of other data, and that the wait for it can be canceled.
/// </summary>
public class LockedPointTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherDataIsSavedInTheBackground(bool isUserWaiting)
    {
        await using var scope = CreateScope();
        var control = await scope.Start(Register);
        var root = control.GetCrystal<RandomRoot>().Data;
        AddItem(root, 0);
        AddItem(root, 1);
        await SetAll(root, 1);
        control.GetCrystal<RecoveryData2>().Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);

        // A point of the crystal is locked, and the child of another point.
        var lockedPoint = root.Point;
        var lockedChild = (await GetItem(root, 1).Point.TryGet())!.Child;
        List<Task> tasks = new();
        using (var dataScope = await lockedPoint.TryLock())
        using (var dataScope2 = await lockedChild.TryLock())
        {
            Assert.True(dataScope.IsValid && dataScope2.IsValid);
            dataScope.Data.Value = 2;
            dataScope2.Data.Value = 2;
            if (isUserWaiting)
            {
                tasks.Add(control.Store(TestContext.Current.CancellationToken));
                tasks.Add(control.GetCrystal<RandomRoot>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                tasks.Add(lockedPoint.StoreData(StoreMode.StoreOnly));
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            root.Value = 2;
            AddItem(root, 2);
            await SetPoint(GetItem(root, 0).Point, 2);
            await SetPoint((await GetItem(root, 0).Point.TryGet())!.Child, 2);
            await SetPoint(GetItem(root, 1).Point, 2);
            await SetPoint(GetItem(root, 2).Point, 2);
            control.GetCrystal<RecoveryData2>().Data.Value = 2;

            await WaitUntilSaved(control, GetItem(root, 0).Point, (await GetItem(root, 0).Point.TryGet())!.Child, GetItem(root, 1).Point, GetItem(root, 2).Point);
            Assert.Contains("2", File.ReadAllText(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2)))));
            Assert.False(IsSaved(control, lockedPoint));
            Assert.False(IsSaved(control, lockedChild));
            Assert.All(tasks, x => Assert.False(x.IsCompleted));
            await scope.CopyTo("locked");
        }

        await Task.WhenAll(tasks);
        await WaitUntilSaved(control, lockedPoint, lockedChild);
        await scope.Crash(false);

        // Without a journal, only the saved data is restored.
        control = await scope.Start(Register);
        Assert.Equal("2<2<1>>[0 0<2<2>>][1 0<2<2>>][2 0<2>]", await Describe(control.GetCrystal<RandomRoot>().Data));
        Assert.Equal(2, control.GetCrystal<RecoveryData2>().Data.Value);
        if (!isUserWaiting)
        {// The state while the points were locked. If a user saves the crystal, its snapshot is written after the unlock.
            await scope.Crash(false);
            scope.RestoreFrom("locked");
            control = await scope.Start(Register);
            Assert.Equal("2<1<1>>[0 0<2<2>>][1 0<2<1>>][2 0<2>]", await Describe(control.GetCrystal<RandomRoot>().Data));
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RandomRoot>();
            registration.Add<RecoveryData2>();
        }

        static async Task SetAll(RandomRoot root, int value)
        {
            root.Value = value;
            foreach (var x in root.Items.Select(x => x.Point).Append(root.Point).ToArray())
            {
                await SetPoint(x, value);
                await SetPoint((await x.TryGet())!.Child, value);
            }
        }
    }

    [Fact]
    public async Task PointIsSavedEvenIfItIsLockedAgainAndAgain()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await SetValue(point, 1);
        await control.Store(TestContext.Current.CancellationToken);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var workers = Enumerable.Range(0, 4).Select(x => Task.Run(async () =>
        {
            while (!cancellation.IsCancellationRequested)
            {// The point is locked almost all the time.
                using var dataScope = await ((IDataLocker<RecoveryData>)point).TryLock(AcquisitionMode.GetOrCreate, Timeout, CancellationToken.None, null);
                Assert.True(dataScope.IsValid);
                dataScope.Data.First++;
                Thread.Sleep(2);
            }
        })).ToArray();

        await Task.Delay(100, TestContext.Current.CancellationToken);
        var version = GetVersion(control, point);
        var stopwatch = Stopwatch.StartNew();
        while (GetVersion(control, point) == version && stopwatch.Elapsed < Timeout)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        cancellation.Cancel();
        await Task.WhenAll(workers);
        Assert.NotEqual(version, GetVersion(control, point));
    }

    [Fact]
    public async Task ChangeThatIsNotDetectedIsSavedAfterTheUnlock()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<LockedPointData>());
        var data = control.GetCrystal<LockedPointData>().Data;
        data.Point.Set([1, 2, 3]);
        await WaitUntilSaved(control, data.Point); // The save queue is empty now.
        using (var dataScope = await data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data[0] = 10;
            SaveQueueTest.SetSaveInterval(control.GetCrystal<LockedPointData>(), 0);
            data.Value = 1; // The crystal is saved with its storage points while the point is locked.
            var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(LockedPointData));
            var stopwatch = Stopwatch.StartNew();
            while (scope.GetSnapshots(scope.DataDirectory, nameof(LockedPointData)).SequenceEqual(snapshots))
            {
                Assert.True(stopwatch.Elapsed < Timeout);
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.False(IsSaved(control, data.Point));

            // The next save of the crystal with its storage points is not necessary.
            var time = control.SystemTimeInSeconds;
            SaveQueueTest.SetSaveInterval(control.GetCrystal<LockedPointData>(), 1_000);
            while (control.SystemTimeInSeconds == time)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            SaveQueueTest.SetSaveInterval(control.GetCrystal<LockedPointData>(), 1_000);
        }

        await WaitUntilSaved(control, data.Point);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreIsCanceledWhileItWaitsForThePoint(bool isConcurrent)
    {
        await using var scope = CreateScope(TimeSpan.FromMinutes(1));
        var control = await scope.Start(x =>
        {
            x.Add<RecoveryPoints>();
            x.Add<RecoveryData2>();
        });
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await SetValue(data.PointA, 1);
        await SetValue(data.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);

        var task = Task.CompletedTask;
        using (var dataScope = await data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            await SetValue(data.PointB, 2);
            data.Value = 2;
            control.GetCrystal<RecoveryData2>().Data.Value = 2;
            if (isConcurrent)
            {// Another call is waiting for the point.
                task = control.Store(TestContext.Current.CancellationToken);
            }

            await AssertCanceled(x => control.Store(x));
            if (!isConcurrent)
            {// The other data has been saved.
                Assert.Contains("2", File.ReadAllText(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2)))));
                Assert.Contains("2", File.ReadAllText(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)))));
                Assert.True(IsSaved(control, data.PointB));
            }

            Assert.False(IsSaved(control, data.PointA));
            await scope.CopyTo("canceled");
        }

        await task;
        await control.Store(TestContext.Current.CancellationToken);
        await AssertData(2);
        if (!isConcurrent)
        {// The metadata has also been saved. Otherwise, the storage file of the other point could not be found.
            await scope.Crash(false);
            scope.RestoreFrom("canceled");
            await AssertData(1);
        }

        async Task AssertData(int expected)
        {
            if (scope.HasStarted)
            {
                await scope.Crash(false);
            }

            control = await scope.Start(x =>
            {
                x.Add<RecoveryPoints>();
                x.Add<RecoveryData2>();
            });
            data = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal((2, expected, 2, 2), (data.Value, (await data.PointA.TryGet())!.First, (await data.PointB.TryGet())!.First, control.GetCrystal<RecoveryData2>().Data.Value));
        }
    }

    [Fact]
    public async Task CrystalSaveIsCanceledWhileItWaitsForThePoint()
    {
        await using var scope = CreateScope(TimeSpan.FromMinutes(1));
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var crystal = control.GetCrystal<RandomRoot>();
        await SetPoint(crystal.Data.Point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        using (var dataScope = await (await crystal.Data.Point.TryGet())!.Child.TryLock())
        {// The child of a storage point
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 2;
            await AssertCanceled(x => crystal.StoreData(StoreMode.StoreOnly, x));
            await SetPoint(crystal.Data.Point, 3); // The parent is not locked.
        }

        crystal.Data.Value = 4;
        AddItem(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RandomRoot>());
        Assert.Equal("4<3<2>>[1 0]", await Describe(control.GetCrystal<RandomRoot>().Data));
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(50)] // The release is forced before the cancellation.
    public async Task CollectionsAcceptChangesAfterACanceledRelease(int timeoutUntilForcedRelease)
    {
        await using var scope = new RecoveryScope
        {
            HasJournal = false,
            Options = new() { SaveDelay = TimeSpan.FromMinutes(1), TimeoutUntilForcedRelease = TimeSpan.FromMilliseconds(timeoutUntilForcedRelease), },
        };
        var control = await scope.Start(x => x.Add<ReleaseNode>());
        var crystal = control.GetCrystal<ReleaseNode>();
        SetItem(crystal.Data, 1);
        await SetValue(crystal.Data.Point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        using (var dataScope = await crystal.Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            await AssertCanceled(x => control.StoreAndRelease(x));
            SetItem(crystal.Data, 2);
            dataScope.Data.Second = 3;
        }

        SetItem(crystal.Data, 3);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<ReleaseNode>());
        var node = control.GetCrystal<ReleaseNode>().Data;
        Assert.Equal(3, node.Items.TryGet(1)?.Value);
        var data = await node.Point.TryGet();
        Assert.Equal((2, 3), (data?.First, data?.Second));

        static void SetItem(ReleaseNode node, int value)
        {
            using var writer = node.Items.TryLock(1, AcquisitionMode.GetOrCreate);
            Assert.NotNull(writer);
            writer.Value = value;
            Assert.NotNull(writer.Commit());
        }
    }

    [Fact]
    public async Task ParentIsSavedWhileTheDataThatWasMovedFromItIsLocked()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => Register(x, false));
        await SetPoint(control.GetCrystal<RandomRoot>().Data.Point, 1);
        await scope.Stop();

        // The data of the point is moved to the storage, and the previous snapshot is the only copy until it is written to a file.
        control = await scope.Start(x => Register(x, true));
        var root = control.GetCrystal<RandomRoot>().Data;
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RandomRoot));
        using (var dataScope = await root.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 2;
            root.Value = 2;
            await WaitUntilReplaced(scope, snapshots);
            await scope.Crash(false);
        }

        control = await scope.Start(x => Register(x, true));
        root = control.GetCrystal<RandomRoot>().Data;
        Assert.Equal("2<1>", await Describe(root));
        root.Value = 3;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => Register(x, true));
        Assert.Equal("3<1>", await Describe(control.GetCrystal<RandomRoot>().Data));

        void Register(RecoveryScope.Registration registration, bool hasStorage)
        {
            var configuration = scope.GetConfiguration<RandomRoot>();
            registration.Context.AddCrystal<RandomRoot>(hasStorage ? configuration : configuration with { StorageConfiguration = EmptyStorageConfiguration.Default, });
        }
    }

    [Fact]
    public async Task ParentIsNotSavedWithoutItsNewDataThatIsLocked()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<MigrationRoot>());
        await control.Store(TestContext.Current.CancellationToken);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot));

        // The data is stored in the point until the point belongs to a crystal.
        var point = new StoragePoint<string>();
        point.Set("1");
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            control.GetCrystal<MigrationRoot>().Data.Text = point;
            await Task.Delay(3_000, TestContext.Current.CancellationToken); // The background task tries to save the crystal.
            Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot)));
        }

        await WaitUntilReplaced(scope, snapshots);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<MigrationRoot>());
        Assert.Equal("1", await control.GetCrystal<MigrationRoot>().Data.Text.TryGet());
    }

    [Fact]
    public async Task ObjectThatCannotBeSavedDoesNotPreventTheOthers()
    {
        await using var scope = CreateScope(TimeSpan.FromMinutes(1));
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var root = control.GetCrystal<RandomRoot>().Data;
        for (var i = 0; i < 10; i++)
        {
            AddItem(root, i);
            await SetPoint(GetItem(root, i).Point, 1);
        }

        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < 10; i++)
        {
            await SetPoint(GetItem(root, i).Point, 2);
        }

        // The data of one point cannot be serialized.
        var storageObject = typeof(StoragePoint<RandomNode>).GetField("storageObject", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(GetItem(root, 5).Point)!;
        var typeField = storageObject.GetType().GetField("typeIdentifier", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var typeIdentifier = typeField.GetValue(storageObject);
        typeField.SetValue(storageObject, 12345u);
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(i != 5, IsSaved(control, GetItem(root, i).Point));
        }

        typeField.SetValue(storageObject, typeIdentifier);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(IsSaved(control, GetItem(root, 5).Point));
    }

    private static RecoveryScope CreateScope(TimeSpan? saveDelay = null)
        => new() { HasJournal = false, Options = new() { SaveDelay = saveDelay ?? TimeSpan.FromSeconds(1), }, };

    private static async Task AssertCanceled(Func<CancellationToken, Task> action)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = action(cancellation.Token);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout, TestContext.Current.CancellationToken));
    }

    private static async Task SetPoint(StoragePoint<RandomNode> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.Value = value;
    }

    private static void AddItem(RandomRoot root, int id)
    {
        using (root.Items.LockObject.EnterScope())
        {
            root.Items.Add(new(id));
        }
    }

    private static RandomItem GetItem(RandomRoot root, int id)
        => root.Items.IdChain.FindFirst(id)!;

    private static async Task<string> Describe(RandomRoot root)
    {
        var text = root.Value + await DescribePoint(root.Point);
        foreach (var x in root.Items.OrderBy(x => x.Id).ToArray())
        {
            text += $"[{x.Id} {x.Value}{await DescribePoint(x.Point)}]";
        }

        return text;

        static async Task<string> DescribePoint(StoragePoint<RandomNode> point)
            => await point.TryGet() is { } node ? $"<{node.Value}{await DescribePoint(node.Child)}>" : string.Empty;
    }

    /// <summary>
    /// Gets the identifiers of the storage files of a point.
    /// </summary>
    private static string GetVersion<TData>(CrystalControl control, StoragePoint<TData> point)
        where TData : class
        => GetMap(control).Dump().Split('\n').SingleOrDefault(x => x.StartsWith($"PointId={point.PointId},", StringComparison.Ordinal)) ?? string.Empty;

    /// <summary>
    /// Determines whether the latest storage file of a point contains its data.
    /// </summary>
    private static bool IsSaved<TData>(CrystalControl control, StoragePoint<TData> point)
        where TData : class
    {
        var storageObject = typeof(StoragePoint<TData>).GetField("storageObject", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(point)!;
        return (bool)storageObject.GetType().GetMethod("IsStored", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(storageObject, null)!;
    }

    private static StorageMap GetMap(CrystalControl control)
        => Assert.Single((StorageMap[])typeof(StorageControl).GetField("storageMaps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control.StorageControl)!);

    /// <summary>
    /// Waits until the background task has saved the crystal.
    /// </summary>
    private static async Task WaitUntilReplaced(RecoveryScope scope, string[] snapshots)
    {
        var name = Path.GetFileName(Assert.Single(snapshots)).Split('.')[0];
        var stopwatch = Stopwatch.StartNew();
        while (scope.GetSnapshots(scope.DataDirectory, name) is not [{ } snapshot,] || snapshot == snapshots[0])
        {
            Assert.True(stopwatch.Elapsed < Timeout);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Waits until the background task has saved the points, the crystals, and the metadata.
    /// </summary>
    private static async Task WaitUntilSaved<TData>(CrystalControl control, params StoragePoint<TData>[] points)
        where TData : class
    {
        var stopwatch = Stopwatch.StartNew();
        await WaitFor(() => points.All(x => IsSaved(control, x)));

        // The crystals and the metadata are saved within the save delay.
        var time = DateTime.UtcNow;
        var map = GetMap(control);
        var mapCrystal = typeof(StorageMap).GetProperty("CrystalObject", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(map)!;
        var lastSavedTime = mapCrystal.GetType().GetProperty("LastSavedTime")!;
        await WaitFor(() => (DateTime)lastSavedTime.GetValue(mapCrystal)! > time || stopwatch.Elapsed > TimeSpan.FromSeconds(4));
        await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);

        async Task WaitFor(Func<bool> condition)
        {
            while (!condition())
            {
                Assert.True(stopwatch.Elapsed < Timeout);
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }
    }
}
