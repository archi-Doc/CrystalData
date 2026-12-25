// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies which journal records are applied to an older snapshot, or to a crystal that gets another file.
/// </summary>
public class SnapshotRestoreTest : JournalCapacityTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataIsRestoredIfTheLatestTwoSnapshotsAreLost(bool isCrashed)
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 3, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(RegisterData);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var snapshot = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1];
        Assert.True(Waypoint.TryParse(Path.GetFileName(snapshot).Split('.')[1], out var waypoint));

        // The data does not change for a long time. The records that follow the snapshot are deleted because of the capacity.
        await AddFiles(control, 2 * Megabyte);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal!.GetStartingPosition() > waypoint.JournalPosition);
        for (var i = 2; i <= 3; i++)
        {
            data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        if (isCrashed)
        {
            data.Second = 4;
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.Equal(snapshot, snapshots[0]);
        Assert.Equal(3, snapshots.Length);
        File.Delete(snapshots[1]);
        File.Delete(snapshots[2]);
        control = await scope.Start(RegisterData);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((3, isCrashed ? 4 : 0), (data.First, data.Second));
    }

    [Fact]
    public async Task ChangesBeforeALostFileAreAppliedToTheOlderSnapshot()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(RegisterData);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await control.StoreJournal();
        var files = Directory.GetFiles(scope.JournalDirectory);
        data.Second = 2;
        await control.StoreJournal();
        var lostFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));
        data.First = 3;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();

        File.Delete(lostFile);
        File.Delete(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        control = await scope.Start(RegisterData);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((2, 0), (data.First, data.Second));
        await WaitForBackgroundSave(control); // New changes can be restored from now on.
        data.Second = 4;
        await scope.Crash();
        control = await scope.Start(RegisterData);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((2, 4), (data.First, data.Second));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)] // The journal is also lost.
    [InlineData(true, true)]
    public async Task LossOfASnapshotIsReportedOnce(bool hasJournal, bool isSaved)
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasJournal = hasJournal, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Stop();
        var snapshot = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1];
        if (hasJournal)
        {
            await File.WriteAllTextAsync(snapshot, "Damaged", TestContext.Current.CancellationToken);
            Directory.Delete(scope.JournalDirectory, true);
        }
        else
        {
            File.Delete(snapshot);
        }

        var count = 0;
        scope.Preparing = x =>
        {
            Func<Task> handler = () =>
            {
                count++;
                return Task.CompletedTask;
            };
            var crystal = x.GetCrystal<RecoveryData>();
            crystal.GetType().GetProperty("DataLossHandler")!.SetValue(crystal, handler);
        };
        control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        Assert.Equal((1, 1), (crystal.Data.First, count));
        if (isSaved)
        {
            crystal.Data.First = 3;
        }

        // The latest snapshot is complete when it is loaded again.
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
        Assert.Equal((isSaved ? 3 : 1, 1), (crystal.Data.First, count));
    }

    [Fact]
    public async Task JournalIsKeptUntilTheRestoredDataHasBeenSaved()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, HasBackgroundTask = false, };
        var control = await scope.Start(RegisterData);
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        File.Delete(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        control = await scope.Start(RegisterData);
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);

        // The older snapshot and the journal are the only copy of the data.
        await AddFiles(control, 2 * Megabyte);
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.LimitJournal();
        await scope.Crash();
        control = await scope.Start(RegisterData);
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);
    }

    [Fact]
    public async Task ChangesOfPointsThatWereRestoredFromTheJournalAreSavedInTheBackground()
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.StopBackgroundTask();
        var files = scope.GetStorageFiles();
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await scope.Crash();
        await scope.Start(Register); // Nobody uses the point.
        await WaitUntil(() => scope.GetStorageFiles().Except(files).Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapOfACleanShutdownIsRestored(bool isChanged)
    {// The journal before the clean shutdown is only necessary for the lost snapshot.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 3);
        await scope.Stop();

        control = await scope.Start(Register, false);
        control.GetCrystal<RecoveryPoints>().Data.Value = 4;
        if (isChanged)
        {
            await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 5);
        }

        await scope.Crash();
        var snapshots = scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName);
        Assert.Equal(2, snapshots.Length);
        File.Delete(snapshots[^1]);
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(Register);
            var data = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal((4, 2, isChanged ? 5 : 3), (data.Value, await GetPoint(data.PointA), await GetPoint(data.PointB)));
            await scope.Crash();
        }
    }

    [Fact]
    public async Task FilesInTheSavedMapAreNotReplacedByEarlierRecords()
    {
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await SetPoint(data.PointA, 1);
        await SetPoint(data.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);
        using (var dataScope = await data.PointB.TryLock())
        {// The replay starts here, since this change is not saved.
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            for (var i = 2; i <= 3; i++)
            {
                await SetPoint(data.PointA, i);
                Assert.True(await data.PointA.StoreData(StoreMode.StoreOnly));
            }

            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryPoints>().Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            await scope.Crash();
        }

        for (var i = 0; i < 3; i++)
        {
            control = await scope.Start(Register);
            data = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal((3, 2), (await GetPoint(data.PointA), await GetPoint(data.PointB)));
            await control.Store(TestContext.Current.CancellationToken); // Unused files are deleted.
            await control.Store(TestContext.Current.CancellationToken);
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsIncludedInTheStorageFileAreNotAppliedAgain(bool isMapSaved)
    {// Unlike the assignment of a value, these changes cannot be repeated.
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        var control = await scope.Start(RegisterCounter);
        control.GetCrystal<ReplayCounterRoot>().Data.Point.Set(new());
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        using (var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock())
        {// The replay starts here, since this change is not saved.
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            await Add(1);
            Assert.True(await control.GetCrystal<ReplayCounterRoot>().Data.Point.StoreData(StoreMode.StoreOnly));
            if (isMapSaved)
            {
                Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryPoints>().Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            }

            await Add(10);
            await scope.Crash();
        }

        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(RegisterCounter);
            Assert.Equal(2, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
            Assert.Equal(11, (await control.GetCrystal<ReplayCounterRoot>().Data.Point.TryGet())?.Counter.Count);
            await scope.Crash();
        }

        async Task Add(int value)
        {
            using var dataScope = await control.GetCrystal<ReplayCounterRoot>().Data.Point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.Counter.Add(value);
        }

        static void RegisterCounter(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryPoints>();
            registration.Add<ReplayCounterRoot>();
        }
    }

    [Fact]
    public async Task ChangesOfPointsSavedAfterALostFileAreApplied()
    {
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await SetPoint(data.PointA, 1);
        await SetPoint(data.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);
        string lostFile;
        using (var dataScope = await data.PointB.TryLock())
        {// The replay starts here, since this change is not saved.
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
            await control.StoreJournal();
            var files = Directory.GetFiles(scope.JournalDirectory);
            dataScope.Data.Second = 2;
            await SetPoint(data.PointA, 2);
            await control.StoreJournal();
            lostFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));

            // The file of the other point, and the metadata do not depend on the lost records.
            await SetPoint(data.PointA, 3);
            Assert.True(await data.PointA.StoreData(StoreMode.StoreOnly));
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryPoints>().Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            using (var dataScope2 = await data.PointA.TryLock())
            {
                Assert.True(dataScope2.IsValid);
                dataScope2.Data.Second = 4;
            }

            await scope.Crash();
        }

        File.Delete(lostFile);
        control = await scope.Start(Register);
        data = control.GetCrystal<RecoveryPoints>().Data;
        var point = (await data.PointA.TryGet())!;
        Assert.Equal((3, 4), (point.First, point.Second));
        point = (await data.PointB.TryGet())!;
        Assert.Equal((2, 0), (point.First, point.Second));
    }

    [Fact]
    public async Task SnapshotOfThisSessionIsNotSavedAgainWhenItIsLoaded()
    {// Its position is higher than the end of the journal at the start.
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryPoints>();
        for (var i = 1; i <= 2; i++)
        {
            crystal.Data.Value = i;
            Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
        Assert.Equal(2, crystal.Data.Value);
        await scope.WaitForFiler();
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
    }

    [Fact]
    public async Task ChangesAreRestoredIfTheJournalHasLostTheRecordsAfterAnUnchangedSnapshot()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        var control = await scope.Start(RegisterData);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);

        // The snapshot does not change, but the position up to which it is valid is updated.
        AddRecords(control.GetCrystal<CapacityData>().Data, 100_000);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        foreach (var x in Directory.GetFiles(scope.JournalDirectory).Except(files))
        {
            File.Delete(x);
        }

        control = await scope.Start(RegisterData);
        control.GetCrystal<RecoveryData>().Data.Second = 2; // The position of this record is lower than the previous one.
        await scope.Crash();
        control = await scope.Start(RegisterData);
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));
    }

    [Fact]
    public async Task ChangesAreRestoredIfTheCrystalGetsAnotherFile()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(_ => { });
        var first = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("first"));
        var second = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("second"));
        first.Data.First = 1;
        second.Data.First = 2;
        await control.Store(TestContext.Current.CancellationToken);
        second.Data.Second = 3; // Exists only in the journal.
        await scope.Crash();

        // The position up to which the first file includes the changes does not apply to the second file.
        control = await scope.Start(_ => { });
        var crystal = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("first"));
        crystal.Data.First = 4;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
        crystal.Configure(scope.GetConfiguration<RecoveryData>("second"));
        Assert.Equal((2, 3), (crystal.Data.First, crystal.Data.Second));
        crystal = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("first"));
        Assert.Equal((4, 0), (crystal.Data.First, crystal.Data.Second));
    }

    private static void RegisterData(RecoveryScope.Registration registration)
    {
        registration.Add<CapacityData>();
        registration.Add<RecoveryData>();
    }
}
