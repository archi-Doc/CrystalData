// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that saved data remains available when files are obsolete, damaged, or temporarily unreadable.
/// </summary>
public class StorageRecoveryTest
{
    [Fact]
    public async Task PersistedMapRefersToExistingFilesWithoutJournal()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i < 5; i++)
        {// The storage map is not saved.
            await Set(point, i);
            Assert.True(await point.StoreData(StoreMode.StoreOnly));
        }

        await scope.WaitForFiler();
        Assert.Equal(2, scope.GetStorageFiles().Length); // The file referenced by the persisted map, and the latest file.
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        Assert.Equal(1, await Get(point));
        await Set(point, 5);
        await scope.Stop();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(5, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoleteFilesAreDeletedAfterTheMetadataIsSaved(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Set(crystal.Data.PointA, 1);
        await Set(crystal.Data.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(2, scope.GetStorageFiles().Length);
        var usage = control.StorageControl.StorageUsage;

        await Set(crystal.Data.PointA, 2);
        Assert.True(await crystal.Data.PointA.StoreData(StoreMode.StoreOnly));
        await crystal.Data.PointB.DeleteData();
        await scope.WaitForFiler();
        Assert.Equal(3, scope.GetStorageFiles().Length);
        Assert.Equal(usage / 2, control.StorageControl.StorageUsage); // Obsolete files are not included.

        if (journal)
        {
            await control.StoreJournal();
        }
        else
        {
            Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.WaitForFiler();
        Assert.Single(scope.GetStorageFiles());
        Assert.Equal(2, await Get(crystal.Data.PointA));
    }

    [Fact]
    public async Task UnsavedJournalDoesNotLoseThePreviousData()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(point, 2);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash(false); // The records of the change and the new file are lost.

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        Assert.Equal(1, await Get(point));
        await Set(point, 3);
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(3, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData("Map", false)]
    [InlineData("Map", true)]
    [InlineData("Simple", false)]
    [InlineData("Simple", true)]
    public async Task DamagedMetadataIsRestoredFromThePreviousSnapshot(string name, bool crash)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        await Set(data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(data.PointA, 2);
        await Set(data.PointB, 3);
        await control.Store(TestContext.Current.CancellationToken);
        if (crash)
        {
            await Set(data.PointB, 4);
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        var snapshots = scope.GetSnapshots(scope.StorageDirectory, name);
        Assert.Equal(2, snapshots.Length);
        await File.WriteAllTextAsync(snapshots[^1], "Damaged", TestContext.Current.CancellationToken);

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(2, await Get(data.PointA));
        Assert.Equal(crash ? 4 : 3, await Get(data.PointB));
        await Set(data.PointA, 5);
        await scope.Stop();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(5, await Get(data.PointA));
        Assert.Equal(crash ? 4 : 3, await Get(data.PointB));
        Assert.Equal(2, scope.GetStorageFiles().Length);
    }

    [Fact]
    public async Task UnreadableStorageFileIsNotTreatedAsLost()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        var file = Assert.Single(scope.GetStorageFiles());

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(async () => await point.TryGet());
            await Assert.ThrowsAsync<IOException>(async () => await point.TryLock());
        }

        Assert.Equal(1, await Get(point));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // Terminated normally
    [InlineData(2)] // Terminated without saving
    public async Task UnreadableStorageFileIsRestoredFromTheJournalLater(int restart)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(point, 2); // Exists only in the journal
        await scope.Crash();

        var file = Assert.Single(scope.GetStorageFiles());
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {// The change cannot be applied while the journal is being replayed.
            control = await scope.Start(x => x.Add<RecoveryPoints>());
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            await Assert.ThrowsAsync<IOException>(async () => await point.TryGet());
            if (restart == 1)
            {// The change still exists only in the journal.
                await scope.Stop(false);
            }
        }

        if (restart != 0)
        {
            if (restart == 2)
            {
                await scope.Crash();
            }

            control = await scope.Start(x => x.Add<RecoveryPoints>());
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        }

        Assert.Equal(2, await Get(point));
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData("Map")]
    [InlineData("Simple")]
    public async Task UnreadableMetadataIsNotReplaced(string name)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await Set(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await scope.Stop();

        var snapshots = scope.GetSnapshots(scope.StorageDirectory, name);
        Assert.NotEmpty(snapshots);
        var streams = snapshots.Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
        try
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryPoints>()));
        }
        finally
        {
            Array.ForEach(streams, x => x.Dispose());
        }

        await scope.Crash();
        Assert.Equal(snapshots, scope.GetSnapshots(scope.StorageDirectory, name));
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedFileIsReplacedWithTheBackup(bool hasBackup)
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackup = hasBackup, NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        var file = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        await File.WriteAllTextAsync(file, "Damaged", TestContext.Current.CancellationToken);

        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal(hasBackup ? 1 : 0, data.First);
        data.Second = 2;
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((hasBackup ? 1 : 0, 2), (data.First, data.Second));
    }

    [Fact]
    public async Task SnapshotInUseIsDeletedLater()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        await Store(1);
        var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        using (new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.None))
        {// The old snapshot cannot be deleted (on Windows), but the data is saved.
            await Store(2);
            await Store(3);
        }

        await Store(4);
        var latest = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        Assert.NotEqual(previous, latest);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(4, control.GetCrystal<RecoveryData>().Data.First);

        async Task Store(int value)
        {
            control.GetCrystal<RecoveryData>().Data.First = value;
            await control.Store(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task StorageIsPreparedAgainAfterAFailure()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var directory = Path.Combine(scope.RootDirectory, "storage2");
        await File.WriteAllTextAsync(directory, "Blocks the directory", TestContext.Current.CancellationToken);
        var crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>() with
        {
            StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(directory)),
        });
        ulong fileId = 0;
        Assert.Equal(CrystalResult.NotPrepared, await crystal.Storage.PutAsync(ref fileId, default));
        Assert.True((await crystal.PrepareAndLoad(false)).IsFailure());
        Assert.Throws<IOException>(() => crystal.Data);

        File.Delete(directory);
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await Set(crystal.Data.PointA, 1);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>() with
        {
            StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(directory)),
        });
        Assert.Equal(1, await Get(crystal.Data.PointA));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task UnreadableSnapshotIsNotReplaced(int histories)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = histories, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.NotEmpty(snapshots);
        var streams = snapshots.Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
        try
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        }
        finally
        {
            Array.ForEach(streams, x => x.Dispose());
        }

        await scope.Crash();
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Fact]
    public async Task LatestBackupSnapshotIsUsedWhenTheMainSnapshotIsDamaged()
    {
        await using var scope = new RecoveryScope { HasBackup = true, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryData>().Data.First = 2;
        await scope.Stop();

        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.Equal(2, snapshots.Length);
        var contents = await File.ReadAllBytesAsync(snapshots[^1], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(snapshots[^1], "Damaged", TestContext.Current.CancellationToken);

        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
        await scope.WaitForFiler();
        Assert.Equal(contents, await File.ReadAllBytesAsync(snapshots[^1], TestContext.Current.CancellationToken)); // Restored
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupStorageFileIsUsedWhenTheMainFileIsLost(bool delete)
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        var file = Assert.Single(scope.GetStorageFiles());
        var contents = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        Assert.Single(scope.GetStorageFiles(Path.Combine(scope.BackupDirectory, "storage")));

        if (delete)
        {
            File.Delete(file);
        }
        else
        {
            await File.WriteAllBytesAsync(file, new byte[contents.Length], TestContext.Current.CancellationToken);
        }

        Assert.Equal(1, await Get(point));
        await scope.WaitForFiler();
        Assert.Equal(contents, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken)); // Restored
    }

    private static async Task Set(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }

    private static async Task<int> Get(StoragePoint<RecoveryData> point)
        => (await point.TryGet())?.First ?? -1;
}
