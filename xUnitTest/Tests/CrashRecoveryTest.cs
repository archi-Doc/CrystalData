// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class RecoveryData
{
    [Key(0)]
    public partial int First { get; set; }

    [Key(1)]
    public partial int Second { get; set; }
}

[TinyhandObject(Structural = true)]
public partial class RecoveryData2
{
    [Key(0)]
    public partial int Value { get; set; }
}

[TinyhandObject(Structural = true)]
public partial class RecoveryPoints
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "PointA", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> pointA = new();

    [Key(2, PropertyName = "PointB", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RecoveryData> pointB = new();
}

/// <summary>
/// Verifies that the changes in the journal survive a termination without a final save.
/// </summary>
public class CrashRecoveryTest
{
    [Fact]
    public async Task NewCrystalDoesNotPreventReplayOfOtherCrystals()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await scope.Crash();

        // A type is registered for the first time in the session that recovers the others.
        control = await scope.Start(x =>
        {
            x.Add<RecoveryData>();
            x.Add<RecoveryData2>();
        });
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
        Assert.Equal(0, control.GetCrystal<RecoveryData2>().Data.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAreKeptWhenTheStartFails(bool isTerminated)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        control.GetCrystal<RecoveryData2>().Data.Value = 1;
        await Modify(control.GetCrystal<RecoveryPoints>().Data.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);

        // These changes exist only in the journal.
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        control.GetCrystal<RecoveryData2>().Data.Value = 3;
        control.GetCrystal<RecoveryPoints>().Data.Value = 4;
        await Modify(control.GetCrystal<RecoveryPoints>().Data.PointA, x => x.Second = 5);
        await scope.Crash();
        foreach (var x in new[] { nameof(RecoveryData), nameof(RecoveryData2), nameof(RecoveryPoints), })
        {// One of the snapshots cannot be read, so the application saves the data that has been loaded, and exits.
            var path = Assert.Single(scope.GetSnapshots(scope.DataDirectory, x));
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
                if (isTerminated)
                {
                    await scope.Stop(false);
                }
                else
                {
                    await scope.Control.Store(TestContext.Current.CancellationToken);
                }
            }

            if (!isTerminated)
            {
                await scope.Crash();
            }
        }

        control = await scope.Start(Register);
        Assert.Equal((1, 2), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
        Assert.Equal(3, control.GetCrystal<RecoveryData2>().Data.Value);
        Assert.Equal(4, control.GetCrystal<RecoveryPoints>().Data.Value);
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1, 5);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryData2>();
            registration.Add<RecoveryPoints>();
        }
    }

    [Fact]
    public async Task DamagedSnapshotsAreRestoredWhenThereAreManyCrystals()
    {// The supplement contains only the positions of the last 100 crystals.
        const int Count = 120;
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => { });
        var crystals = Create();
        for (var i = 1; i <= 2; i++)
        {
            Array.ForEach(crystals, x => x.Data.First = i);
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Stop();
        for (var i = 0; i < Count; i++)
        {
            await File.WriteAllTextAsync(scope.GetSnapshots(scope.DataDirectory, $"data{i}")[^1], "Damaged", TestContext.Current.CancellationToken);
        }

        control = await scope.Start(x => { });
        Assert.All(Create(), x => Assert.Equal(2, x.Data.First));

        ICrystal<RecoveryData>[] Create()
            => Enumerable.Range(0, Count).Select(x => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>($"data{x}"))).ToArray();
    }

    [Fact]
    public async Task StoragePointSavedAfterTheMapSnapshotIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Modify(point, x =>
        {
            x.First = 1;
            x.Second = 1;
        });
        await control.Store(TestContext.Current.CancellationToken);

        // The point is saved again, and its previous file is deleted (NumberOfHistoryFiles is 1), but the storage map is not saved.
        await Modify(point, x => x.Second = 2);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1, 2);
        await control.StoreAndRip(TestContext.Current.CancellationToken);

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1, 2);
    }

    [Fact]
    public async Task StoragePointChangedAfterTheLastSaveIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Modify(point, x =>
        {
            x.First = 1;
            x.Second = 1;
        });
        await control.Store(TestContext.Current.CancellationToken);

        await Modify(point, x => x.First = 2);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await Modify(point, x => x.Second = 3); // Only in the journal.
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2, 3);
    }

    [Fact]
    public async Task ReplayedChangesAreNotRecordedAgain()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await Modify(data.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i <= 4; i++)
        {// If these changes were recorded again while they are replayed, the replay would never reach the end of the journal.
            data.Value = i;
            await Modify(data.PointA, x => x.First = i);
            await Modify(data.PointB, x => x.First = i);
        }

        var position = control.Journal!.GetCurrentPosition();
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(4, data.Value);
        await AssertPoint(data.PointA, 4, 0);
        await AssertPoint(data.PointB, 4, 0);
        Assert.Equal(position, control.Journal!.GetCurrentPosition());
    }

    [Fact]
    public async Task UnsavedStoragePointIsRecoveredWhenTheMapIsSaved()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Modify(crystal.Data.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);

        // The storage map is saved periodically, while the changed point waits in the save queue.
        await Modify(crystal.Data.PointA, x => x.First = 2);
        await Modify(crystal.Data.PointB, x => x.First = 3);
        Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2, 0);
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 3, 0);
    }

    [Fact]
    public async Task ChangeOfLockedPointIsRecoveredWhenTheMapIsSaved()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Modify(crystal.Data.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);

        using (var dataScope = await crystal.Data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            dataScope.Data.Second = 3;
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2, 3);
    }

    [Fact]
    public async Task DataCreatedByFactoryIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        using (var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, _ => new RecoveryData { First = 5, }))
        {
            Assert.True(dataScope.IsValid);
            Assert.Equal(DataScopeResult.Created, dataScope.Result);
            dataScope.Data.Second = 1;
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 5, 1);
    }

    [Fact]
    public async Task RevertedChangeIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Modify(point, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var file = Assert.Single(scope.GetStorageFiles());

        await Modify(point, x => x.First = 2);
        await Modify(point, x => x.First = 1);
        Assert.True(await point.StoreData(StoreMode.StoreOnly)); // Identical to the storage file.
        Assert.Equal(file, Assert.Single(scope.GetStorageFiles()));
        await Modify(point, x => x.Second = 3);
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1, 3);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(await control.TestAllJournals());
    }

    [Fact]
    public async Task DeletedPointIsNotRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await Modify(data.PointA, x => x.First = 1);
        await Modify(data.PointB, x => x.First = 2);
        await control.Store(TestContext.Current.CancellationToken);

        await Modify(data.PointA, x => x.First = 3);
        await data.PointA.DeleteData();
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Null(await data.PointA.TryGet());
        await AssertPoint(data.PointB, 2, 0);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Single(scope.GetStorageFiles());
    }

    [Fact]
    public async Task ChangeDuringTheSaveIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        crystal.Data.Value = 1;
        Task<CrystalResult> task;
        using (var dataScope = await crystal.Data.PointA.TryLock())
        {// The parent is serialized first, and then the save waits for the point.
            Assert.True(dataScope.IsValid);
            task = crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
            Assert.False(task.IsCompleted);
            crystal.Data.Value = 2;
        }

        Assert.Equal(CrystalResult.Success, await task);
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, control.GetCrystal<RecoveryPoints>().Data.Value);
    }

    [Fact]
    public async Task LostJournalBookDoesNotPreventReplayOfLaterChanges()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x =>
        {
            x.Add<RecoveryData>();
            x.Add<RecoveryData2>();
        });
        var crystal = control.GetCrystal<RecoveryData>();
        var crystal2 = control.GetCrystal<RecoveryData2>();
        crystal.Data.First = 1;
        await control.StoreJournal();
        crystal.Data.Second = 1;
        await control.StoreJournal();
        crystal2.Data.Value = 1;
        Assert.Equal(CrystalResult.Success, await crystal2.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        crystal2.Data.Value = 2;
        await scope.Crash();

        // The second book is lost, so the changes before it are applied, and the change in it is not.
        var books = Directory.GetFiles(scope.JournalDirectory, "*.incomplete").Order(StringComparer.Ordinal).ToArray();
        Assert.True(books.Length >= 3);
        File.Delete(books[1]);

        control = await scope.Start(x =>
        {
            x.Add<RecoveryData>();
            x.Add<RecoveryData2>();
        });
        Assert.Equal(2, control.GetCrystal<RecoveryData2>().Data.Value);
        Assert.Equal((1, 0), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
    }

    private static async Task Modify(StoragePoint<RecoveryData> point, Action<RecoveryData> action)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        action(dataScope.Data);
    }

    private static async Task AssertPoint(StoragePoint<RecoveryData> point, int first, int second)
    {
        var data = await point.TryGet();
        Assert.NotNull(data);
        Assert.Equal((first, second), (data.First, data.Second));
    }
}
