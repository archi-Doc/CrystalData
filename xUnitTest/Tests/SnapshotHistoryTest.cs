// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Collections;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the data is kept when <see cref="CrystalConfiguration.NumberOfHistoryFiles"/> is changed.
/// </summary>
public class SnapshotHistoryTest
{
    private const string FileName = $"{nameof(RecoveryData)}.tinyhand";
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DataIsKeptWhenTheNumberOfFilesIsChanged(bool hasBackup, bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, HasJournal = hasJournal, HasStorage = false, };
        var value = 0;
        foreach (var number in (int[])[0, 2, 0, 0, 1, 3, 0,])
        {
            scope.NumberOfHistoryFiles = number;
            var control = await scope.Start(x => x.Add<RecoveryData>());
            var data = control.GetCrystal<RecoveryData>().Data;
            Assert.Equal(value, data.First);
            data.First = ++value;
            await control.Store(TestContext.Current.CancellationToken);
            data.First = ++value;
            await scope.Stop();

            // The files of the previous setting must not be loaded later.
            AssertFiles(scope.DataDirectory, number);
            if (hasBackup)
            {
                AssertFiles(scope.BackupDirectory, number);
            }
        }

        static void AssertFiles(string directory, int number)
        {
            var files = Directory.GetFiles(directory, $"{nameof(RecoveryData)}.*").Select(x => Path.GetFileName(x)).ToArray();
            if (number == 0)
            {
                Assert.Equal(FileName, Assert.Single(files));
            }
            else
            {
                Assert.InRange(files.Length, 1, number);
                Assert.DoesNotContain(FileName, files);
            }
        }
    }

    [Fact]
    public async Task OldestSnapshotsAreDeleted()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 5, HasJournal = false, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 4; i++)
        {
            await Save(i);
        }

        await scope.Stop();
        var snapshots = GetSnapshots();
        Assert.Equal(5, snapshots.Length); // Including the default data

        scope.NumberOfHistoryFiles = 2;
        control = await scope.Start(x => x.Add<RecoveryData>());
        using (new FileStream(snapshots[0], FileMode.Open, FileAccess.Read, FileShare.None))
        {// The oldest snapshot cannot be deleted on Windows. This must not affect the others.
            await Save(5);
            string[] expected = OperatingSystem.IsWindows() ? [snapshots[0], snapshots[^1]] : [snapshots[^1]];
            Assert.Equal(expected, GetSnapshots()[..^1]);
        }

        var latest = GetSnapshots()[^1];
        await Save(6);
        snapshots = GetSnapshots();
        Assert.Equal((2, latest), (snapshots.Length, snapshots[0]));

        async Task Save(int value)
        {
            control.GetCrystal<RecoveryData>().Data.First = value;
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
        }

        string[] GetSnapshots()
            => scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotsThatWouldBeLoadedInsteadAreDeleted(bool hasBackup)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 10, HasBackup = hasBackup, HasJournal = false, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken);
        var first = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));

        var filer = (CrystalFiler)crystal.GetType().GetField("crystalFiler", PrivateFlags)!.GetValue(crystal)!;
        Waypoint[] waypoints = [new(1_030, 2, 1), new(1_010, 1, 1), new(1_020, 5, 1), new(1_020, 1, 1), new(1_020, 9, 1), new(1_040, 1, 1), new(1_020, 5, 1),];
        foreach (var x in waypoints)
        {
            Assert.Equal(CrystalResult.Success, await filer.Save(BytePool.RentedReadOnlyMemory.CreateFrom([1,]), x));
        }

        Assert.Equal(waypoints[5], typeof(CrystalFiler).GetMethod("GetLatestWaypoint", PrivateFlags)!.Invoke(filer, null));
        Assert.Equal(CrystalResult.Success, await (Task<CrystalResult>)typeof(CrystalFiler).GetMethod("DeleteAfter", PrivateFlags)!.Invoke(filer, [waypoints[2], waypoints[2].JournalPosition,])!);
        Assert.Equal(waypoints[2], typeof(CrystalFiler).GetMethod("GetLatestWaypoint", PrivateFlags)!.Invoke(filer, null));
        string[] expected = [first, Path.Combine(scope.DataDirectory, $"{nameof(RecoveryData)}.{waypoints[1].ToBase32()}.tinyhand"), Path.Combine(scope.DataDirectory, $"{nameof(RecoveryData)}.{waypoints[2].ToBase32()}.tinyhand"),];
        Assert.Equal(expected, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        if (hasBackup)
        {
            Assert.Equal(expected.Select(Path.GetFileName), scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData)).Select(Path.GetFileName));
        }
    }

    [Fact]
    public async Task ChangesAfterHistoriesAreEnabledAreJournaled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        scope.NumberOfHistoryFiles = 1;
        control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal(1, data.First);
        Assert.Equal(2, data.Second);
    }

    [Fact]
    public async Task BackupIsLoadedWhenHistoriesAreEnabled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        File.Delete(Path.Combine(scope.DataDirectory, FileName));

        scope.NumberOfHistoryFiles = 1;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        await scope.Stop();
        var file = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        var backupFile = Assert.Single(scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData)));
        Assert.NotEqual(FileName, Path.GetFileName(file));
        Assert.Equal(Path.GetFileName(file), Path.GetFileName(backupFile));
    }

    [Fact]
    public async Task UnreadableFileIsNotReplacedWhenHistoriesAreEnabled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        scope.NumberOfHistoryFiles = 1;
        var path = Path.Combine(scope.DataDirectory, FileName);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        }

        Assert.Equal(path, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FileWithoutHistoryIsLoadedIfTheFirstSnapshotIsIncomplete(bool hasJournal, bool isEmpty)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, HasStorage = false, HasJournal = hasJournal, };
        await RunSession(scope, 0, 1);
        var plain = Read(scope.DataDirectory);

        // The first session with histories is terminated while the snapshot is being written.
        scope.NumberOfHistoryFiles = 1;
        await RunSession(scope, 1, 1);
        Assert.NotEqual(FileName, Path.GetFileName(Truncate(scope.DataDirectory, isEmpty)));
        await File.WriteAllBytesAsync(plain.Path, plain.Contents, TestContext.Current.CancellationToken);
        await RunSession(scope, 1, 2);
        await RunSession(scope, 2, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotIsLoadedIfTheFirstFileWithoutHistoryIsIncomplete(bool isEmpty)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 1, HasStorage = false, SaveFormat = SaveFormat.Binary, };
        await RunSession(scope, 0, 0x12345678);
        var snapshot = Read(scope.DataDirectory);

        // The first save without histories is interrupted.
        scope.NumberOfHistoryFiles = 0;
        await RunSession(scope, 0x12345678, 0x23456789);
        Assert.Equal(FileName, Path.GetFileName(Truncate(scope.DataDirectory, isEmpty)));
        await File.WriteAllBytesAsync(snapshot.Path, snapshot.Contents, TestContext.Current.CancellationToken);
        await RunSession(scope, 0x12345678, 1);
        await RunSession(scope, 1, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupIsPreferredToAnEmptyFileAndToOlderSnapshots(bool hasOlderSnapshot)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 1, HasStorage = false, HasBackup = true, SaveFormat = SaveFormat.Binary, };
        await RunSession(scope, 0, 1);
        var snapshot = Read(scope.DataDirectory);
        scope.NumberOfHistoryFiles = 0;
        await RunSession(scope, 1, 2);

        // The save of the main file is interrupted, and a snapshot of the previous setting may be left.
        Truncate(scope.DataDirectory, true);
        if (hasOlderSnapshot)
        {
            await File.WriteAllBytesAsync(snapshot.Path, snapshot.Contents, TestContext.Current.CancellationToken);
        }

        await RunSession(scope, 2, 2);
        Assert.Equal(Read(scope.BackupDirectory).Contents, Read(scope.DataDirectory).Contents); // Restored, and the snapshot is deleted.
    }

    [Theory]
    [InlineData(1, 0, false, false)]
    [InlineData(1, 0, true, false)]
    [InlineData(1, 0, false, true)]
    [InlineData(0, 1, false, false)]
    [InlineData(0, 1, true, false)]
    public async Task FilesLeftByThePreviousSettingAreDeletedLater(int previousNumber, int number, bool hasBackup, bool isUnchanged)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = previousNumber, HasStorage = false, HasBackup = hasBackup, };
        await RunSession(scope, 0, 1);
        string[] directories = hasBackup ? [scope.DataDirectory, scope.BackupDirectory] : [scope.DataDirectory];
        var files = directories.Select(Read).ToArray();

        // The data is saved with the new setting, but the process is terminated before the files are deleted, or they are in use.
        scope.NumberOfHistoryFiles = number;
        await RunSession(scope, 1, 2);
        Array.ForEach(files, x => File.WriteAllBytes(x.Path, x.Contents));
        await RunSession(scope, 2, isUnchanged ? 2 : 3);
        foreach (var x in directories)
        {
            Assert.Equal(number == 0, Path.GetFileName(Read(x).Path) == FileName);
        }

        scope.NumberOfHistoryFiles = previousNumber;
        await RunSession(scope, isUnchanged ? 2 : 3, 4);
    }

    [Fact]
    public async Task OlderSnapshotIsNotUsedWhileTheBackupIsInUse()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 1, HasJournal = false, HasStorage = false, HasBackup = true, };
        await RunSession(scope, 0, 1);
        var snapshot = Read(scope.DataDirectory);
        scope.NumberOfHistoryFiles = 0;
        await RunSession(scope, 1, 2);

        // Only the backup contains the latest data.
        File.Delete(Read(scope.DataDirectory).Path);
        await File.WriteAllBytesAsync(snapshot.Path, snapshot.Contents, TestContext.Current.CancellationToken);
        using (new FileStream(Path.Combine(scope.BackupDirectory, FileName), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal(2, scope.Control.GetCrystal<RecoveryData>().Data.First);
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, 1, false)]
    public async Task FailedDeletionOfPreviousFilesIsRepeated(int previousNumber, int number, bool isBackup)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = previousNumber, HasStorage = false, HasBackup = isBackup, };
        var directory = isBackup ? scope.BackupDirectory : scope.DataDirectory;
        await RunSession(scope, 0, 1);
        var snapshot = Read(directory).Path;
        scope.NumberOfHistoryFiles = number;
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = ControlledFiler.RejectDeletion(x, snapshot);
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        control.GetCrystal<RecoveryData>().Data.First = 2;
        await control.Store(TestContext.Current.CancellationToken); // The data is saved, although the previous file cannot be deleted.
        Assert.True(File.Exists(snapshot));
        filer!.Continue(ControlledFiler.WriteMode.Write);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(number == 0, Path.GetFileName(Read(directory).Path) == FileName);
        Assert.False(File.Exists(snapshot));
    }

    [Fact]
    public async Task FilesLeftByThePreviousSettingAreDeletedWithTheCrystal()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 1, HasStorage = false, };
        await RunSession(scope, 0, 1);
        var snapshot = Read(scope.DataDirectory);
        scope.NumberOfHistoryFiles = 0;
        await RunSession(scope, 1, 2);
        await File.WriteAllBytesAsync(snapshot.Path, snapshot.Contents, TestContext.Current.CancellationToken);

        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().Delete());
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
    }

    [Fact]
    public async Task UnchangedDataIsSavedSoonIfHistoriesAreDisabledAfterACrash()
    {// Until then, each start requires the journal.
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        scope.NumberOfHistoryFiles = 0;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        for (var i = 0; !scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)).Select(Path.GetFileName).SequenceEqual([$"{nameof(RecoveryData)}.tinyhand",]); i++)
        {// The save interval is much longer.
            Assert.True(i < 1_000);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalIsAppliedIfHistoriesAreDisabledAfterACrash(bool isCrashedAgain)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 1, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);

        // These changes exist only in the journal. The crystal refers to the new storage point.
        data.Value = 2;
        using (var dataScope = await data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 3;
        }

        await scope.Crash();
        scope.NumberOfHistoryFiles = 0;
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertData(2);
        if (isCrashedAgain)
        {// Nothing may have been saved.
            await scope.Crash();
            control = await scope.Start(x => x.Add<RecoveryPoints>());
            await AssertData(2);
        }

        // The restored data is saved even if it is not changed again.
        await scope.Stop();
        Assert.Equal($"{nameof(RecoveryPoints)}.tinyhand", Path.GetFileName(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)))));
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertData(2);

        // The histories are enabled again.
        control.GetCrystal<RecoveryPoints>().Data.Value = 4;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        scope.NumberOfHistoryFiles = 1;
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertData(4);

        async Task AssertData(int value)
        {
            var data = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal(value, data.Value);
            Assert.Equal(3, (await data.PointA.TryGet())?.First);
        }
    }

    private static async Task RunSession(RecoveryScope scope, int expected, int value)
    {
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal(expected, data.First);
        data.First = value;
        await scope.Stop();
    }

    private static (string Path, byte[] Contents) Read(string directory)
    {
        var path = Assert.Single(Directory.GetFiles(directory, $"{nameof(RecoveryData)}.*"));
        return (path, File.ReadAllBytes(path));
    }

    /// <summary>
    /// Shortens the only file, as if the process had been terminated while the file was being created.
    /// </summary>
    private static string Truncate(string directory, bool isEmpty)
    {
        var (path, contents) = Read(directory);
        File.WriteAllBytes(path, isEmpty ? [] : contents[..^2]);
        return path;
    }
}
