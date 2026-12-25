// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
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
    [InlineData("Map.", 1)]
    [InlineData("Map.", int.MaxValue)]
    [InlineData("Simple.", 1)]
    [InlineData("Simple.", int.MaxValue)]
    public async Task StorageIsNotUsedWithoutASnapshotOfItsMetadata(string name, int numberOfFailures)
    {
        // The storage is new, and the directory is writable, but the first snapshots of the metadata cannot be written.
        await using var scope = new RecoveryScope();
        ControlledFiler? filer = default;
        scope.Preparing = x =>
        {
            filer = new(x, work => Path.GetFileName(work.Path).StartsWith(name, StringComparison.Ordinal) && Interlocked.Decrement(ref numberOfFailures) >= 0);
            filer.Continue(ControlledFiler.WriteMode.Reject);
        };
        var isTemporary = numberOfFailures == 1;
        Assert.Equal(isTemporary ? CrystalResult.Success : CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryPoints>()));
        if (!isTemporary)
        {// The next attempt succeeds after the cause has been corrected.
            filer!.Continue(ControlledFiler.WriteMode.Write);
            Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        }

        // The location of the file is only recorded in the journal, which is applied to the snapshot.
        var point = scope.Control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        scope.Preparing = null;
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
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
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StorageFileInAnUnavailableDirectoryIsNotTreatedAsLost(bool journal, bool isBlocked)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await Set(points.PointA, 1);
        Assert.True(await points.PointA.StoreData(StoreMode.ForceRelease)); // The data exists only in the file.
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var file = Assert.Single(scope.GetStorageFiles());

        // The directory disappears (e.g. a removable disk or a network share that is disconnected), and returns later.
        var moved = scope.StorageDirectory + "-moved";
        Directory.Move(scope.StorageDirectory, moved);
        if (isBlocked)
        {// The directory cannot be created.
            await File.WriteAllTextAsync(scope.StorageDirectory, "Blocks the directory", TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<IOException>(async () => await points.PointA.TryGet());
        await Assert.ThrowsAsync<IOException>(async () => await points.PointA.TryLock());
        await Set(points.PointB, 2);
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await scope.WaitForFiler();
        if (isBlocked)
        {
            File.Delete(scope.StorageDirectory);
        }

        Assert.False(Directory.Exists(scope.StorageDirectory)); // New files in an empty directory would not match the files that return.
        Directory.Move(moved, scope.StorageDirectory);

        Assert.Equal(1, await Get(points.PointA));
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Contains(file, scope.GetStorageFiles());
        Assert.Equal(2, scope.GetStorageFiles().Length);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(1, await Get(points.PointA));
        Assert.Equal(2, await Get(points.PointB));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotInAnUnavailableDirectoryIsNotReplaced(bool isBlocked)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await control.StoreAndRelease(TestContext.Current.CancellationToken); // The data is loaded again at the next access.
        await scope.WaitForFiler();
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.NotEmpty(snapshots);

        var moved = scope.DataDirectory + "-moved";
        Directory.Move(scope.DataDirectory, moved);
        if (isBlocked)
        {
            await File.WriteAllTextAsync(scope.DataDirectory, "Blocks the directory", TestContext.Current.CancellationToken);
        }

        Assert.Throws<IOException>(() => crystal.Data); // Not new data with default values
        if (isBlocked)
        {
            File.Delete(scope.DataDirectory);
        }

        Assert.False(Directory.Exists(scope.DataDirectory));
        Directory.Move(moved, scope.DataDirectory);

        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        Assert.Equal(1, crystal.Data.First);
        crystal.Data.Second = 2;
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((1, 2), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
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

    [Fact]
    public async Task BackupStorageFileIsUsedWhileTheMainFileIsInUse()
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        var file = Assert.Single(scope.GetStorageFiles());
        var contents = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(1, await Get(point));
            Assert.True(await point.StoreData(StoreMode.ForceRelease));

            // The main file must not be regarded as lost if there is no backup, either.
            File.Delete(Assert.Single(scope.GetStorageFiles(Path.Combine(scope.BackupDirectory, "storage"))));
            await Assert.ThrowsAsync<IOException>(async () => await point.TryGet());
            await Assert.ThrowsAsync<IOException>(async () => await point.TryGet());
        }

        Assert.Equal(1, await Get(point));
        await scope.WaitForFiler();
        Assert.Equal(contents, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SizeOfAFileThatIsWrittenAgainIsRecovered()
    {
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var storage = control.GetCrystal<RecoveryPoints>().Storage;
        ulong fileId = 0;
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom([1, 2, 3,])));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom([1, 2, 3, 4, 5,])));
        Assert.Equal(5, storage.StorageUsage);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        storage = control.GetCrystal<RecoveryPoints>().Storage;
        Assert.Equal(5, storage.StorageUsage);
        var result = await storage.GetAsync(ref fileId);
        Assert.Equal([1, 2, 3, 4, 5,], result.Data.Span.ToArray());
        result.Return();

        var deletedId = fileId;
        Assert.Equal(CrystalResult.Success, await storage.DeleteAsync(ref fileId));
        Assert.Equal((0ul, 0), (fileId, storage.StorageUsage));
        Assert.Equal(CrystalResult.NotFound, await storage.DeleteAsync(ref deletedId));
        Assert.Equal(CrystalResult.NotFound, await storage.DeleteAsync(ref fileId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileReplacedDuringTheSaveIsKept(bool hasJournal)
    {// The journal or the map that is being written still refers to it.
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasBackgroundTask = false, };
        var isBlocked = false;
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => isBlocked && (hasJournal ? y.Path.Contains("journal", StringComparison.Ordinal) : Path.GetFileName(y.Path).StartsWith("Map.", StringComparison.Ordinal)));
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await Set(points.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var file = Assert.Single(scope.GetStorageFiles());

        await Set(points.PointB, 1);
        isBlocked = true;
        filer!.Block();
        var store = hasJournal ? control.StoreJournal() : control.Store(TestContext.Current.CancellationToken);
        try
        {
            await filer.WriteStarted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await Set(points.PointA, 2);
            Assert.True(await points.PointA.StoreData(StoreMode.StoreOnly));
        }
        finally
        {
            filer.Continue(ControlledFiler.WriteMode.Write);
        }

        await store;
        await scope.WaitForFiler();
        Assert.True(File.Exists(file));

        await scope.Crash(false);
        scope.Preparing = null;
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));
        await control.Store(TestContext.Current.CancellationToken);
        await Set(control.GetCrystal<RecoveryPoints>().Data.PointA, 3);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("Simple", false)]
    [InlineData("Simple", true)]
    [InlineData("Map", false)]
    [InlineData("Map", true)]
    public async Task FailedSaveOfTheMetadataIsReported(string name, bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasBackgroundTask = false, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => Path.GetFileName(y.Path).StartsWith($"{name}.", StringComparison.Ordinal));
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(point, 2);
        filer!.Continue(ControlledFiler.WriteMode.Reject);
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await scope.CopyTo("failed");

        // The next save succeeds.
        filer.Continue(ControlledFiler.WriteMode.Write);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, await Get(control.GetCrystal<RecoveryPoints>().Data.PointA));

        // The process ended after the failure. Without a journal, the file is not found, but the previous one still exists.
        await scope.Stop();
        scope.RestoreFrom("failed");
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.InRange(await Get(control.GetCrystal<RecoveryPoints>().Data.PointA), hasJournal ? 2 : 1, 2);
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
