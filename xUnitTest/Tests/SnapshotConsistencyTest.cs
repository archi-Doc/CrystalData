// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using CrystalData.UserInterface;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the latest data is found if one of its snapshots cannot be read, or if one of the two locations could not be written.
/// </summary>
public class SnapshotConsistencyTest
{
    private const string BackupName = "snapshot-backup"; // It does not contain the backup of the journal, which must not be blocked.

    [Fact]
    public async Task LockedLatestSnapshotIsNotReplacedWithAnOlderOne()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        using (Lock(snapshots[^1]))
        {// There is no journal, so the older snapshot does not contain all changes.
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
            Assert.Equal(CrystalResult.FileOperationError, await scope.Control.PrepareAndLoad(false));
            Assert.Throws<IOException>(() => scope.Control.GetCrystal<RecoveryData>().Data);
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal(2, scope.Control.GetCrystal<RecoveryData>().Data.First);
        await scope.Stop();
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
    }

    [Theory]
    [InlineData(AbortOrContinue.Abort)]
    [InlineData(AbortOrContinue.Continue)]
    public async Task OlderSnapshotIsUsedAfterConfirmation(AbortOrContinue answer)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        var query = new TestQuery(answer);
        scope.UseQuery = true;
        scope.Preparing = query.Register;
        var isContinued = answer == AbortOrContinue.Continue;
        using (Lock(snapshots[^1]))
        {
            Assert.Equal(isContinued ? CrystalResult.Success : CrystalResult.FileOperationError, await scope.TryStart(Register));
            Assert.Equal([CrystalResult.FileOperationError,], query.Failures);
            if (isContinued)
            {// The new snapshot is used from now on, although the other one still cannot be deleted.
                var data = scope.Control.GetCrystal<RecoveryData>().Data;
                Assert.Equal(1, data.First);
                data.Second = 3;
                await scope.Stop();
            }
        }

        if (!isContinued)
        {
            await scope.Crash();
        }

        var control = await scope.Start(Register);
        Assert.Equal(isContinued ? (1, 3) : (2, 0), GetValues(control));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewDataIsLoadedInsteadOfASkippedSnapshot(bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasJournal = hasJournal, };
        var control = await scope.Start(Register);
        for (var i = 1; i <= 3; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        scope.UseQuery = true;
        scope.Preparing = new TestQuery(AbortOrContinue.Continue).Register;
        using (Lock(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)))))
        {
            Assert.Equal((0, 0), GetValues(await scope.Start(Register)));
            await scope.WaitForFiler();
        }

        // The user has confirmed that the data is replaced. It has not been changed or saved again since then.
        await scope.Crash();
        Assert.Equal((0, 0), GetValues(await scope.Start(Register)));
    }

    [Fact]
    public async Task SkippedSnapshotAheadOfTheJournalIsDeletedLater()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var journal = Directory.GetFiles(scope.JournalDirectory);
        for (var i = 2; i <= 50; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        foreach (var x in Directory.GetFiles(scope.JournalDirectory).Except(journal))
        {// The journal has lost its latest records.
            File.Delete(x);
        }

        var latest = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1];
        scope.UseQuery = true;
        ControlledFiler? filer = default;
        scope.Preparing = x =>
        {
            new TestQuery(AbortOrContinue.Continue).Register(x);
            filer = ControlledFiler.RejectDeletion(x, latest);
        };
        using (Lock(latest))
        {
            Assert.Equal((1, 0), GetValues(await scope.Start(Register)));
            scope.Control.GetCrystal<RecoveryData>().Data.Second = 1;
            await scope.Control.Store(TestContext.Current.CancellationToken);
        }

        filer!.Continue(ControlledFiler.WriteMode.Write);

        // The new snapshots have lower positions, so the old one would be loaded instead of them.
        Assert.Equal(latest, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        scope.Control.GetCrystal<RecoveryData>().Data.Second = 2;
        await scope.Control.Store(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(latest));
        await scope.Crash();
        Assert.Equal((1, 2), GetValues(await scope.Start(Register)));
    }

    [Fact]
    public async Task LockedLatestSnapshotIsRebuiltFromTheJournal()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        using (Lock(snapshots[^1]))
        {
            Assert.Equal((2, 0), GetValues(await scope.Start(Register)));
            await scope.Stop(); // The rebuilt data is saved. The new snapshot must not have the name of the locked one.
        }

        Assert.NotEqual(snapshots[^1], scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        Assert.Equal((2, 0), GetValues(await scope.Start(Register)));
    }

    [Fact]
    public async Task LockedSnapshotIsNotRebuiltFromAnIncompleteJournal()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        crystal.Data.First = 2;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Crash(false); // The last change is in the snapshot, but was not written to the journal.
        using (Lock(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal((2, 0), GetValues(scope.Control));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAreNotAppliedToAnOlderSnapshotIfTheJournalLacksEarlierOnes(bool isDamaged)
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(Register, false);
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        crystal.Data.Second = 1;
        await control.StoreJournal();
        crystal.Data.First = 2;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Crash(false); // The last change is in the snapshot, but was not written to the journal.

        control = await scope.Start(Register, false);
        Assert.Equal((2, 1), GetValues(control));
        control.GetCrystal<RecoveryData>().Data.Second = 3;
        await scope.Crash();
        if (isDamaged)
        {
            await File.WriteAllTextAsync(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1], "Damaged", TestContext.Current.CancellationToken);
        }

        Assert.Equal(isDamaged ? (1, 1) : (2, 3), GetValues(await scope.Start(Register)));
    }

    [Fact]
    public async Task RebuiltDataReplacesTheLockedSnapshot()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 1; // The rebuilt data is identical to the older snapshot.
        await scope.Crash();
        using (Lock(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]))
        {
            Assert.Equal((1, 0), GetValues(await scope.Start(Register)));
            await scope.Stop();
        }

        Assert.Equal((1, 0), GetValues(await scope.Start(Register))); // The snapshot can be read again, but the journal is not applied.
    }

    [Fact]
    public async Task LockedSnapshotWithChangesThatAreNotJournaledIsNotReplaced()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        for (var i = 1; i <= 2; i++)
        {
            var data = control.GetCrystal<RecoveryPoints>().Data;
            data.Value = i;
            using (var dataScope = await data.PointA.TryLock())
            {// Without a storage, the data of the storage point is a part of the crystal, and is not journaled.
                Assert.True(dataScope.IsValid);
                dataScope.Data.First = i;
            }

            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        using (Lock(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints))[^1]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryPoints>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        var restored = scope.Control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((2, 2), (restored.Value, (await restored.PointA.TryGet())?.First));
    }

    [Fact]
    public async Task RebuiltDataIsSavedImmediately()
    {// The save interval is 1 hour.
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        File.Delete(snapshots[^1]);
        await scope.Start(Register);
        Assert.Equal(2, scope.Control.GetCrystal<RecoveryData>().Data.First);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)).Length < 2)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedLatestSnapshotIsLoadedFromTheBackup(bool isBackupOlder)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, HasBackup = true, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        if (isBackupOlder)
        {
            File.Delete(scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData))[^1]);
        }

        using (Lock(snapshots[^1]))
        {
            Assert.Equal(isBackupOlder ? CrystalResult.FileOperationError : CrystalResult.Success, await scope.TryStart(Register));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal((2, 0), GetValues(scope.Control));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LockedSnapshotIsNotReplacedWithNewDataIfTheBackupIsDamaged(int histories)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, HasBackup = true, NumberOfHistoryFiles = histories, };
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        await File.WriteAllTextAsync(Assert.Single(scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData))), "{", TestContext.Current.CancellationToken);
        using (Lock(snapshot))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
            Assert.Throws<IOException>(() => scope.Control.GetCrystal<RecoveryData>().Data);
        }

        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))));
        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal((1, 0), GetValues(scope.Control));
    }

    [Fact]
    public async Task LockedLatestSnapshotIsNotReplacedIfTheOlderOneIsDamaged()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, NumberOfHistoryFiles = 2, };
        var snapshots = await CreateTwoSnapshots(scope);
        await File.WriteAllTextAsync(snapshots[0], "{", TestContext.Current.CancellationToken);
        using (Lock(snapshots[^1]))
        {// This is not the same as if both were damaged.
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal((2, 0), GetValues(scope.Control));
    }

    [Fact]
    public async Task OlderBackupIsNotUsedIfTheLaterOneIsDamaged()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, HasBackup = true, NumberOfHistoryFiles = 4, };
        var control = await scope.Start(Register);
        for (var i = 1; i <= 3; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Stop();
        File.Delete(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        var backups = scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData));
        await File.WriteAllTextAsync(backups[^1], "{", TestContext.Current.CancellationToken);
        File.Delete(backups[^2]);
        Assert.Equal((2, 0), GetValues(await scope.Start(Register))); // The main location contains the latest snapshot that is valid.
    }

    [Fact]
    public async Task NewDataIsNotReplacedByLockedBackups()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, HasBackup = true, NumberOfHistoryFiles = 4, };
        var control = await scope.Start(Register);
        for (var i = 1; i <= 4; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Stop();
        Array.ForEach(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^3..], File.Delete);
        scope.UseQuery = true;
        scope.Preparing = new TestQuery(AbortOrContinue.Continue).Register;
        var locks = scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData))[^3..].Select(Lock).ToArray();
        control = await scope.Start(Register);
        Assert.Equal((1, 0), GetValues(control));
        control.GetCrystal<RecoveryData>().Data.Second = 5;
        await scope.Stop(); // The locked files cannot be deleted, so the new snapshot must follow them.
        Array.ForEach(locks, x => x.Dispose());
        Assert.Equal((1, 5), GetValues(await scope.Start(Register)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedLatestStorageMapIsNotReplacedWithAnOlderOne(bool isCrashed)
    {// The metadata of a storage always has at least two snapshots.
        await using var scope = new RecoveryScope { HasJournal = isCrashed, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        for (var i = 1; i <= 3; i++)
        {
            using var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = i;
            dataScope.Dispose();
            await control.Store(TestContext.Current.CancellationToken);
        }

        await (isCrashed ? scope.Crash() : scope.Stop());
        var snapshots = scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName);
        Assert.True(snapshots.Length >= 2);
        using (Lock(snapshots[^1]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryPoints>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal(3, (await scope.Control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, "KeepUnlistedFiles.txt"))); // The metadata has not been lost.
    }

    [Theory]
    [InlineData(false, 1, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, 3, true)]
    [InlineData(false, 0, true)]
    [InlineData(true, 1, false)]
    [InlineData(false, 0, false)]
    public async Task UnchangedDataIsWrittenToANewBackupLocation(bool hasJournal, int histories, bool hadBackup)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasStorage = false, NumberOfHistoryFiles = histories, };
        var backupDirectory = Path.Combine(scope.RootDirectory, BackupName);
        var control = await scope.Start(x => RegisterBackup(x, scope, hadBackup ? backupDirectory : null));
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        Assert.Equal(hadBackup, Directory.Exists(backupDirectory));
        if (hadBackup)
        {// The backup disk is replaced with an empty one.
            Directory.Delete(backupDirectory, true);
        }

        control = await scope.Start(x => RegisterBackup(x, scope, backupDirectory));
        Assert.Equal((1, 0), GetValues(control));
        await control.Store(TestContext.Current.CancellationToken);
        var latest = Path.GetFileName(scope.GetSnapshots(backupDirectory, nameof(RecoveryData))[^1]);
        Assert.Equal(latest, Path.GetFileName(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]));
        await scope.Stop();

        // From now on, the unchanged data is not written again.
        control = await scope.Start(x => RegisterBackup(x, scope, backupDirectory));
        var time = File.GetLastWriteTimeUtc(Path.Combine(backupDirectory, latest));
        await scope.Stop();
        Assert.Equal(latest, Path.GetFileName(scope.GetSnapshots(backupDirectory, nameof(RecoveryData))[^1]));
        Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(backupDirectory, latest)));

        // The backup is sufficient to restore the data.
        Directory.Delete(scope.DataDirectory, true);
        Assert.Equal((1, 0), GetValues(await scope.Start(x => RegisterBackup(x, scope, backupDirectory))));
    }

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 0, false)]
    public async Task RevertedDataIsLoadedAfterAPartlyFailedSave(bool hasJournal, int histories, bool mainFails)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasStorage = false, NumberOfHistoryFiles = histories, };
        var backupDirectory = Path.Combine(scope.RootDirectory, BackupName);
        var control = await scope.Start(x => RegisterBackup(x, scope, backupDirectory));
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));

        // The snapshot is written to one location, and the save fails.
        var blocked = mainFails ? scope.DataDirectory : backupDirectory;
        Block(blocked);
        crystal.Data.First = 2;
        Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));

        // The change is reverted, for example because the save failed.
        crystal.Data.First = 1;
        Unblock(blocked);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Stop();
        Assert.Equal((1, 0), GetValues(await scope.Start(x => RegisterBackup(x, scope, backupDirectory))));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public async Task RepeatedFailuresOfOneLocationDoNotFillTheOther(bool hasJournal, bool mainFails, bool isChanged)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasStorage = false, };
        var backupDirectory = Path.Combine(scope.RootDirectory, BackupName);
        var control = await scope.Start(x =>
        {
            RegisterBackup(x, scope, backupDirectory);
            x.Add<RecoveryData2>();
        });
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));

        // The background task repeats the save after each SaveDelay, while this data or other data is changed.
        var (blocked, working) = mainFails ? (scope.DataDirectory, backupDirectory) : (backupDirectory, scope.DataDirectory);
        var confirmed = Path.GetFileName(Assert.Single(scope.GetSnapshots(working, nameof(RecoveryData))));
        Block(blocked);
        crystal.Data.First = 2;
        for (var i = 0; i < 5; i++)
        {
            crystal.Data.Second = isChanged ? i : 0;
            control.GetCrystal<RecoveryData2>().Data.Value++;
            Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            var names = scope.GetSnapshots(working, nameof(RecoveryData)).Select(x => Path.GetFileName(x)).ToArray();
            Assert.Equal(2, names.Length); // The last confirmed snapshot, and the latest one.
            Assert.Equal(confirmed, names[0]);
        }

        // The latest snapshot is valid.
        await scope.CopyTo("failed");
        Unblock(blocked);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        var snapshot = Path.GetFileName(Assert.Single(scope.GetSnapshots(working, nameof(RecoveryData))));
        Assert.Equal(snapshot, Path.GetFileName(Assert.Single(scope.GetSnapshots(blocked, nameof(RecoveryData)))));
        await scope.Crash();
        Assert.Equal((2, isChanged ? 4 : 0), GetValues(await scope.Start(x => RegisterBackup(x, scope, backupDirectory))));
        await scope.Stop();

        scope.RestoreFrom("failed");
        Unblock(Path.Combine(scope.RootDirectory, Path.GetFileName(blocked)));
        Assert.Equal((2, isChanged ? 4 : 0), GetValues(await scope.Start(x => RegisterBackup(x, scope, backupDirectory))));
    }

    [Fact]
    public async Task SnapshotOfAFailedSaveIsNotLoadedInsteadOfALaterOne()
    {// The connection is lost: the snapshot has been written, but this is not reported, and it cannot be deleted.
        UnreliableFiler? filer = default;
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        scope.Preparing = x => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(x, filer = new UnreliableFiler(x.Root));
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryData>();
        for (var i = 1; i <= 8; i++)
        {// Snapshots with the same position are ordered by their hash.
            filer!.IsDisconnected = true;
            crystal.Data.First = -i;
            Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            await scope.WaitForFiler();
            filer.IsDisconnected = false;
            crystal.Data.First = i;
            Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            var latest = await File.ReadAllBytesAsync(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1], TestContext.Current.CancellationToken);
            Assert.Equal(i, SerializeHelper.TryDeserialize<RecoveryData>(latest, SaveFormat.Utf8, false, default).Data!.First);
        }

        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal((8, 0), GetValues(control));

        // All of these snapshots are deleted with the crystal.
        crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.Second = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        filer!.IsDisconnected = true;
        for (var i = 9; i <= 11; i++)
        {
            crystal.Data.First = i;
            Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        }

        await scope.WaitForFiler();
        filer.IsDisconnected = false;
        Assert.Equal(4, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)).Length);
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
    }

    private static void Register(RecoveryScope.Registration registration)
        => registration.Add<RecoveryData>();

    private static void RegisterBackup(RecoveryScope.Registration registration, RecoveryScope scope, string? backupDirectory)
        => registration.Context.AddCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>() with
        {
            BackupFileConfiguration = backupDirectory is null ? null : new LocalFileConfiguration(Path.Combine(backupDirectory, $"{nameof(RecoveryData)}.tinyhand")),
        });

    private static async Task<string[]> CreateTwoSnapshots(RecoveryScope scope)
    {
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await scope.Stop();
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.Equal(2, snapshots.Length);
        return snapshots;
    }

    private static (int First, int Second) GetValues(CrystalControl control)
    {
        var data = control.GetCrystal<RecoveryData>().Data;
        return (data.First, data.Second);
    }

    private static FileStream Lock(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>
    /// Makes a directory unavailable, as if its disk was disconnected.
    /// </summary>
    private static void Block(string directory)
    {
        Directory.Move(directory, directory + "-moved");
        File.WriteAllText(directory, "Blocks the directory");
    }

    private static void Unblock(string directory)
    {
        File.Delete(directory);
        Directory.Move(directory + "-moved", directory);
    }

    /// <summary>
    /// Executes the write operations on snapshots, but reports failures, and does not delete files while it is disconnected.
    /// </summary>
    private sealed class UnreliableFiler(ExecutionRoot root) : LocalFiler(root)
    {
        public bool IsDisconnected { get; set; }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            var isFailure = this.IsDisconnected && work.Path.Contains(nameof(RecoveryData), StringComparison.Ordinal);
            if (!isFailure || work.Type == FilerWork.WorkType.Write)
            {
                await base.ProcessJobAsync(work, cancellationToken);
            }

            if (isFailure)
            {
                typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.FileOperationError);
            }
        }
    }
}

/// <summary>
/// Gives the same answer to each question about data that cannot be loaded, and records the questions.
/// </summary>
/// <param name="answer">The answer.</param>
internal sealed class TestQuery(AbortOrContinue answer) : ICrystalDataQuery
{
    private readonly List<CrystalResult> failures = new();

    public CrystalResult[] Failures
    {
        get
        {
            lock (this.failures)
            {
                return this.failures.ToArray();
            }
        }
    }

    public void Register(CrystalControl control)
        => typeof(CrystalControl).GetField("<Query>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);

    public Task<AbortOrContinue> FailedToLoad(FileConfiguration configuration, CrystalResult result)
    {
        lock (this.failures)
        {
            this.failures.Add(result);
        }

        return Task.FromResult(answer);
    }

    public Task<YesOrNo> LoadBackup(string path)
        => Task.FromResult(YesOrNo.Yes);
}
