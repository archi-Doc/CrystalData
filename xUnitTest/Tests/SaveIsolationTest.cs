// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that data that cannot be saved or released, or a large amount of data, does not prevent or delay the saves of other data.
/// </summary>
public class SaveIsolationTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OtherDataIsSavedIfSomeDataCannotBeSaved(bool isReleased, bool isPinned)
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { MaxConcurrentUnloads = 1, }, };
        var control = await scope.Start(Register);
        await Set(control, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(control, 2);
        var data = control.GetCrystal<CallbackData>().Data;
        var pointData = isPinned
            ? await control.GetCrystal<CallbackRoot>().Data.Point.PinData()
            : (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!; // The most recently used data
        data.Serialized = () => throw new InvalidOperationException("The data cannot be serialized.");
        pointData.Serialized = data.Serialized;
        await Assert.ThrowsAsync<IOException>(() => isReleased ? control.StoreAndRelease(TestContext.Current.CancellationToken) : control.Store(TestContext.Current.CancellationToken));
        Assert.Same(data, control.GetCrystal<CallbackData>().Data); // The data that could not be saved stays in memory.
        Assert.Same(pointData, await control.GetCrystal<CallbackRoot>().Data.Point.TryGet());

        await scope.Crash(false);
        control = await scope.Start(Register);
        var points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(
            (1, 1, 2, 2, 2, 2),
            (control.GetCrystal<CallbackData>().Data.Value,
            (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value,
            control.GetCrystal<RecoveryData2>().Data.Value,
            points.Value,
            (await points.PointA.TryGet())!.First,
            (await points.PointB.TryGet())!.First));

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CallbackData>();
            registration.Add<CallbackRoot>();
            registration.Add<RecoveryData2>();
            registration.Add<RecoveryPoints>();
        }

        static async Task Set(CrystalControl control, int value)
        {
            control.GetCrystal<CallbackData>().Data.Value = value;
            control.GetCrystal<RecoveryData2>().Data.Value = value;
            var points = control.GetCrystal<RecoveryPoints>().Data;
            points.Value = value;
            points.PointA.Set(new() { First = value, });
            points.PointB.Set(new() { First = value, });
            control.GetCrystal<CallbackRoot>().Data.Point.Set(new() { Value = value, });
        }
    }

    [Fact]
    public async Task JournalIsSavedIfTheStorageIsNotAvailable()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        point.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Directory.Move(scope.StorageDirectory, scope.StorageDirectory + "-moved");
        await File.WriteAllTextAsync(scope.StorageDirectory, "Blocks the directory", TestContext.Current.CancellationToken);
        point.Set(new() { First = 2, });
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await scope.Crash(false);

        File.Delete(scope.StorageDirectory);
        Directory.Move(scope.StorageDirectory + "-moved", scope.StorageDirectory);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!.First);
    }

    [Fact]
    public async Task CrystalIsSavedWhileTheJournalDoesNotRespond()
    {
        await using var scope = new RecoveryScope { Options = new() { FilerTimeout = TimeSpan.FromMinutes(1), }, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => y.Path.StartsWith(scope.JournalDirectory, StringComparison.Ordinal));
        var control = await scope.Start(x => x.Add<RandomRoot>(), false);
        var crystal = control.GetCrystal<RandomRoot>();
        AddItems(crystal.Data, 4);
        for (var i = 0; i < 4; i++)
        {
            GetPoint(crystal.Data, i).Set(new() { Value = 1, });
        }

        await control.Store(TestContext.Current.CancellationToken);
        filer!.Block();
        try
        {
            SetTimeout(TimeSpan.FromMilliseconds(50)); // Only for the journal, since the other filers have been created.
            await DeleteAndSave(0);
            SetTimeout(TimeSpan.FromMinutes(1)); // The next saves do not wait for the journal any more.
            await DeleteAndSave(1);
        }
        finally
        {
            filer.Continue(ControlledFiler.WriteMode.Write);
        }

        // As soon as the journal can be saved, it is saved before the snapshots again.
        await control.StoreJournal();
        var files = Directory.GetFiles(scope.JournalDirectory);
        await DeleteAndSave(2);
        Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));

        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RandomRoot>());
        Assert.Equal(1, (await GetPoint(control.GetCrystal<RandomRoot>().Data, 3).TryGet())!.Value);
        Assert.Single(control.GetCrystal<RandomRoot>().Data.Items);

        void SetTimeout(TimeSpan timeout)
            => typeof(CrystalOptions).GetProperty(nameof(CrystalOptions.FilerTimeout))!.SetValue(control.Options, timeout);

        async Task DeleteAndSave(int id)
        {
            await GetPoint(crystal.Data, id).DeleteData();
            using (crystal.Data.Items.LockObject.EnterScope())
            {
                crystal.Data.Items.IdChain.FindFirst(id)!.Goshujin = default;
            }

            Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData(false)] // Another object
    [InlineData(true)] // The object itself
    public async Task ChangesAreSavedWhileAnObjectCannotBeReleased(bool isParent)
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var root = control.GetCrystal<RandomRoot>().Data;
        AddItems(root, 1);
        var pinned = await root.Point.PinData(); // It is not released, so only the save queue saves it.
        pinned.Value = 1;
        DataScope<RandomNode> childScope;
        var parentPoint = GetPoint(root, 0);
        using (var dataScope = await parentPoint.TryLock())
        {// The parent cannot be released while its child is locked.
            Assert.True(dataScope.IsValid);
            childScope = await dataScope.Data.Child.TryLock();
        }

        using (childScope)
        {
            Assert.True(childScope.IsValid);
            await WaitUntil(() => IsSaved(root.Point) && IsSaved(parentPoint));
            var point = isParent ? parentPoint : root.Point;
            (await point.TryGet())!.Value = 2;
            Assert.False(IsSaved(point));
            await WaitUntil(() => IsSaved(point));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UrgentRequestDoesNotDelayOtherObjects(bool isRepeated)
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var core = (ExecutionCore)typeof(CrystalControl).GetField("crystalControlCore", PrivateFlags)!.GetValue(control)!;
        core.RequestTermination(); // This test calls the method of the background task.
        Assert.True(await core.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        var root = control.GetCrystal<RandomRoot>().Data;
        AddItems(root, 100); // Several batches
        for (var i = 0; i < 100; i++)
        {
            GetPoint(root, i).Set(new() { Value = 1, });
        }

        while (control.SystemTimeInSeconds == GetTime(GetPoint(root, 99)))
        {// The save delay
            typeof(CrystalControl).GetMethod("UpdateTime", PrivateFlags)!.Invoke(control, null);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        if (isRepeated)
        {// The object is already in the queue, and must not be postponed.
            AddUrgent(GetPoint(root, 99));
        }
        else
        {// E.g. an object that was locked during this second.
            root.Point.Set(new() { Value = 1, });
            AddUrgent(root.Point);
        }

        var method = typeof(StorageControl).GetMethod("ProcessSaveQueue", PrivateFlags)!;
        var array = Array.CreateInstance(GetStorageObject(GetPoint(root, 0)).GetType(), 32);
        while (await (Task<bool>)method.Invoke(control.StorageControl, [array, control, TestContext.Current.CancellationToken])!)
        {// The time of a call is limited.
        }

        Assert.All(Enumerable.Range(0, 100), x => Assert.True(IsSaved(GetPoint(root, x))));
        Assert.True(isRepeated || !IsSaved(root.Point)); // It is saved in the next second.

        void AddUrgent(StoragePoint<RandomNode> point)
            => typeof(StorageControl).GetMethod("AddToSaveQueue", PrivateFlags)!.Invoke(control.StorageControl, [GetStorageObject(point), true]);

        static int GetTime(StoragePoint<RandomNode> point)
            => (int)GetStorageObject(point).GetType().GetField("saveQueueTime", PrivateFlags)!.GetValue(GetStorageObject(point))!;
    }

    [Theory]
    [InlineData(false)] // Many storage points are saved.
    [InlineData(true)] // Many storage points are released.
    public async Task CrystalIsSavedWhileManyPointsAreProcessed(bool isReleased)
    {
        const int NumberOfPoints = 1_000; // Several seconds
        SlowFiler? filer = default;
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), MemoryUsageLimit = isReleased ? 1 : CrystalOptions.DefaultMemoryUsageLimit, }, };
        scope.Preparing = x => typeof(CrystalControl).GetField("localFiler", PrivateFlags)!.SetValue(x, filer = new SlowFiler(x.Root));
        var control = await scope.Start(x =>
        {
            x.Add<RandomRoot>();
            x.Add<RecoveryData2>();
        });
        var root = control.GetCrystal<RandomRoot>().Data;
        AddItems(root, NumberOfPoints);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2)));
        filer!.IsSlow = true;
        for (var i = 0; i < NumberOfPoints; i++)
        {
            GetPoint(root, i).Set(new() { Value = 1, });
        }

        control.GetCrystal<RecoveryData2>().Data.Value = 1;
        await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2)).Any(x => x != snapshot));
        filer.IsSlow = false;
        Assert.InRange(filer.NumberOfFiles, 1, NumberOfPoints - 1); // The crystal did not have to wait for all points.
    }

    private static void AddItems(RandomRoot root, int count)
    {
        using (root.Items.LockObject.EnterScope())
        {
            for (var i = 0; i < count; i++)
            {
                root.Items.Add(new(i));
            }
        }
    }

    private static object GetStorageObject(StoragePoint<RandomNode> point)
        => typeof(StoragePoint<RandomNode>).GetField("storageObject", PrivateFlags)!.GetValue(point) ?? throw new InvalidOperationException();

    private static bool IsSaved(StoragePoint<RandomNode> point)
        => (bool)GetStorageObject(point).GetType().GetMethod("IsStored", PrivateFlags)!.Invoke(GetStorageObject(point), null)!; // Whether the latest storage file contains the data.

    /// <summary>
    /// Writes the data of storage points slowly, as to a remote storage.
    /// </summary>
    private sealed class SlowFiler(ExecutionRoot root) : LocalFiler(root)
    {
        private int numberOfFiles;

        public int NumberOfFiles => Volatile.Read(ref this.numberOfFiles);

        public bool IsSlow { get; set; }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (this.IsSlow && work.Type == FilerWork.WorkType.Write && !Path.GetFileName(work.Path).Contains('.', StringComparison.Ordinal))
            {
                Interlocked.Increment(ref this.numberOfFiles);
                await Task.Delay(10, CancellationToken.None);
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
