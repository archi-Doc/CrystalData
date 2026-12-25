// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using Tinyhand;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that an older storage file, which is used because the latest one has been lost, survives a crash and the replay of the journal.
/// </summary>
public class StorageFallbackTest : JournalCapacityTestBase
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task OlderFileIsNotDeletedByTheReplay(int histories, bool isChanged)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = histories, };
        var control = await scope.Start(x => x.Add<MigrationRoot>());
        var point = control.GetCrystal<MigrationRoot>().Data.Text;
        List<string> files = new();
        for (var i = 0; i < histories; i++)
        {
            point.Set(CreateText(i)); // Too large for the journal
            Assert.True(await point.StoreData(StoreMode.StoreOnly));
            await scope.WaitForFiler();
            files.Add(Assert.Single(scope.GetStorageFiles(), x => !files.Contains(x)));
        }

        await scope.Stop();
        File.Delete(files[^1]);
        control = await scope.Start(x => x.Add<MigrationRoot>());
        point = control.GetCrystal<MigrationRoot>().Data.Text;
        var expected = CreateText(histories - 2);
        Assert.Equal(expected, await point.TryGet());
        if (isChanged)
        {
            expected = CreateText(histories);
            point.Set(expected);
        }

        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash(); // The metadata of the storage has not been saved, and still refers to the lost file.

        control = await scope.Start(x => x.Add<MigrationRoot>());
        point = control.GetCrystal<MigrationRoot>().Data.Text;
        await control.StoreJournal(); // Obsolete files are deleted.
        await scope.WaitForFiler();
        Assert.All(files[..^1], x => Assert.True(File.Exists(x)));
        Assert.Equal(expected, await point.TryGet());

        await scope.Stop();
        control = await scope.Start(x => x.Add<MigrationRoot>());
        Assert.Equal(expected, await control.GetCrystal<MigrationRoot>().Data.Text.TryGet());

        static string CreateText(int index)
            => new((char)('a' + index), 30_000);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task ChangesAreRestoredAfterAllFilesHaveBeenLost(int histories, bool isDamaged)
    {// Neither the point nor the map is saved before the crash.
        await using var scope = new RecoveryScope { StorageHistoryFiles = histories, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        for (var i = 1; i <= histories; i++)
        {
            await Set(i);
            Assert.True(await point.StoreData(StoreMode.StoreOnly));
        }

        await scope.Stop();
        var files = scope.GetStorageFiles();
        Assert.Equal(histories, files.Length);
        foreach (var x in files)
        {
            File.Delete(x);
            if (isDamaged)
            {
                await File.WriteAllTextAsync(x, "Damaged", TestContext.Current.CancellationToken);
            }
        }

        for (var i = 10; i < 13; i++)
        {// The first change of the point is lost, but not the following ones.
            control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            Assert.Equal(i == 10 ? 0 : i - 1, (await point.TryGet())?.First ?? 0);
            await Set(i);
            await scope.Crash();
        }

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        Assert.Equal(12, (await point.TryGet())?.First);
        Assert.True(await control.TestAllJournals());
        await scope.Stop();
        Assert.Single(scope.GetStorageFiles());
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(12, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);

        async Task Set(int value)
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangesAfterTheOlderFileAreRestored(bool isSaved, bool isChanged)
    {// The changes between the older file and the lost file exist only in the journal.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1, 0);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.WaitForFiler();
        var previous = Assert.Single(scope.GetStorageFiles());
        await Set(point, 1, 2);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.WaitForFiler();
        var latest = Assert.Single(scope.GetStorageFiles(), x => x != previous);
        await scope.Stop();

        File.Delete(latest);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        var data = (await point.TryGet())!;
        Assert.Equal((1, 2), (data.First, data.Second));
        if (isSaved)
        {
            Assert.True(await point.StoreData(StoreMode.StoreOnly));
        }

        if (isChanged)
        {
            await Set(point, 3, 2);
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await control.StoreJournal();
        await scope.WaitForFiler();
        data = (await point.TryGet())!;
        Assert.Equal((isChanged ? 3 : 1, 2), (data.First, data.Second));
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
        Assert.Equal((isChanged ? 3 : 1, 2), (data.First, data.Second));

        static async Task Set(StoragePoint<RecoveryData> point, int first, int second)
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = first;
            dataScope.Data.Second = second;
        }
    }

    [Fact]
    public async Task ChangesAfterTheOlderFileAreNotMixed()
    {// Some of the changes between the older file and the lost file have been deleted from the journal, so none of them can be restored.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register, false);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        await Set(point, x => x.Second = 1);
        await AddFiles(control, Megabyte + (Megabyte / 4));
        await Set(point, x => x.First = 2);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal!.GetStartingPosition() > 1);
        await scope.Crash();
        File.Delete(Assert.Single(scope.GetStorageFiles(), x => x != previous));

        control = await scope.Start(Register, false);
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Check(1, 0);
        await Set(point, x => x.Second = 7); // Based on the older file
        await scope.Crash();
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(Register);
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            await Check(1, 7);
            await scope.Crash();
        }

        async Task Check(int first, int second)
        {
            var data = (await point.TryGet())!;
            Assert.Equal((first, second), (data.First, data.Second));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapWithTheOlderFileIsRecovered(bool isCrashed)
    {// The map is saved before the restored data, so it refers to the older file.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Set(crystal.Data.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        await Set(crystal.Data.PointA, x => x.Second = 1);
        if (isCrashed)
        {// The file is not available while the journal is applied to it.
            await control.Store(TestContext.Current.CancellationToken);
            await Set(crystal.Data.PointA, x => x.First = 2);
            await scope.Crash();
        }
        else
        {
            await Set(crystal.Data.PointA, x => x.First = 2);
            await scope.Stop();
        }

        File.Delete(Assert.Single(scope.GetStorageFiles(), x => x != previous));
        for (var i = 2; i < 6; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
            crystal = control.GetCrystal<RecoveryPoints>();
            var data = await crystal.Data.PointA.TryGet();
            Assert.Equal((i, 1), (data?.First, data?.Second));
            await Set(crystal.Data.PointA, x => x.First++);
            if (i < 4)
            {
                await SaveMap(crystal);
            }

            Assert.Equal(previous, Assert.Single(scope.GetStorageFiles()));
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task RestoredDataIsSavedAgainIfItsFileHasBeenLost(int histories, int action)
    {// The location of the file is only recorded in the journal, which also contains all changes of the data.
        await using var scope = new RecoveryScope { StorageHistoryFiles = histories, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var crystal = control.GetCrystal<RecoveryPoints>();
        string[] files = [];
        if (histories == 2)
        {
            await Set(crystal.Data.PointA, x => x.Second = 1);
            await control.Store(TestContext.Current.CancellationToken);
            files = scope.GetStorageFiles();
        }

        await Set(crystal.Data.PointA, x => x.First = 1);
        Assert.True(await crystal.Data.PointA.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        File.Delete(Assert.Single(scope.GetStorageFiles().Except(files)));
        for (var i = 0; i < 3; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
            crystal = control.GetCrystal<RecoveryPoints>();
            var data = await crystal.Data.PointA.TryGet();
            Assert.Equal((1, histories - 1), (data?.First, data?.Second));
            if (action == 0)
            {
                await scope.Stop();
                Assert.Equal(histories, scope.GetStorageFiles().Length);
                continue;
            }
            else if (action == 1)
            {
                await control.Store(TestContext.Current.CancellationToken);
            }
            else
            {
                await SaveMap(crystal);
            }

            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedFileIsNotLostIfTheBackupIsValid(bool isListed)
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Set(crystal.Data.PointA, x => x.Second = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        var content = await File.ReadAllBytesAsync(previous, TestContext.Current.CancellationToken);
        await Set(crystal.Data.PointA, x => x.First = 1);
        Assert.True(await crystal.Data.PointA.StoreData(StoreMode.StoreOnly));
        var file = Assert.Single(scope.GetStorageFiles(), x => x != previous);
        if (!isListed)
        {// As if the journal ended after the location of the file, and before the record that adds it to the list.
            var index = ((ICrystal<CrystalData.Storage.SimpleStorageData>)crystal.Storage.GetType().GetField("storageCrystal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(crystal.Storage)!).Data;
            Assert.True(index.Remove(Convert.ToUInt32(Path.GetFileName(Path.GetDirectoryName(file)) + Path.GetFileName(file), 16)));
        }

        await scope.Crash();
        await File.WriteAllBytesAsync(file, [], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(previous, content, TestContext.Current.CancellationToken); // It has not been deleted yet, so the data is in memory when the location of the new file is read from the journal.
        scope.AgeFiles();
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
            await control.StoreJournal();
            await scope.CleanStorages();
            Assert.Equal(file, Assert.Single(scope.GetStorageFiles())); // It has been restored from the backup, and the data is not written to another file.
            Assert.NotEqual(0, new FileInfo(file).Length);
            var data = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet();
            Assert.Equal((1, 1), (data?.First, data?.Second));
            await scope.Stop();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreviousFileIsUsedIfTheLatestOneIsIncomplete(bool isReplaced, bool isMapSaved)
    {// A power failure: the content of the file is lost, although its location has been recorded. The previous file has not been deleted yet.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var crystal = control.GetCrystal<RecoveryPoints>();
        await Set(crystal.Data.PointA, x => x.Second = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        var content = await File.ReadAllBytesAsync(previous, TestContext.Current.CancellationToken);
        if (isReplaced)
        {
            crystal.Data.PointA.Set(new() { Second = 1, });
        }

        await Set(crystal.Data.PointA, x => x.First = 1);
        Assert.True(await crystal.Data.PointA.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        await File.WriteAllBytesAsync(Assert.Single(scope.GetStorageFiles(), x => x != previous), [], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(previous, content, TestContext.Current.CancellationToken);
        for (var i = 1; i < 4; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
            crystal = control.GetCrystal<RecoveryPoints>();
            var data = await crystal.Data.PointA.TryGet();
            Assert.Equal((i, 1), (data?.First, data?.Second));
            await Set(crystal.Data.PointA, x => x.First++);
            if (isMapSaved)
            {
                await SaveMap(crystal);
            }

            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataRestoredFromAnOlderFileIsSavedImmediately(bool isCrashed)
    {// The save delay is 1 minute.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var files = await LoseLatestFile(scope, isCrashed);
        var control = await scope.Start(Register);
        Assert.Equal(2, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA)); // It is not changed.
        await WaitUntil(() => scope.GetStorageFiles().Except(files).Any());
        await scope.WaitForFiler();
        await scope.Crash();
        Directory.Delete(scope.JournalDirectory, true); // The new file contains the change.
        control = await scope.Start(Register);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Contains(scope.GetStorageFiles(), x => TinyhandSerializer.Deserialize<RecoveryData>(File.ReadAllBytes(x))?.First == 2);
    }

    [Fact]
    public async Task ChangesBeforeALostJournalFileAreAppliedToTheOlderFile()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        var storageFiles = scope.GetStorageFiles();
        await Set(point, x => x.First = 2);
        await control.StoreJournal();
        var files = Directory.GetFiles(scope.JournalDirectory);
        await Set(point, x => x.Second = 2);
        await control.StoreJournal();
        var lostFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));
        await Set(point, x => x.First = 3);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        File.Delete(lostFile);
        File.Delete(Assert.Single(scope.GetStorageFiles().Except(storageFiles)));

        control = await scope.Start(Register);
        await AssertPoint(2, 0);
        await WaitForBackgroundSave(control); // New changes can be restored from now on. The save delay is much longer.
        await Set(control.GetCrystal<RecoveryPoints>().Data.PointA, x => x.Second = 4);
        await scope.Crash();
        control = await scope.Start(Register);
        await AssertPoint(2, 4);

        async Task AssertPoint(int first, int second)
        {
            var data = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
            Assert.Equal((first, second), (data.First, data.Second));
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task RestoredDataIsNotLostIfOnlyTheMetadataIsSaved(bool isCrashed, int numberOfRestarts)
    {// The records that restore the data precede the clean shutdown, so they are only applied to the older file.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, HasBackgroundTask = false, };
        await LoseLatestFile(scope, isCrashed);
        var control = await scope.Start(Register);
        for (var i = 0; i < numberOfRestarts; i++)
        {// The older file is used, but neither the data nor the metadata is saved.
            Assert.Equal(2, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
            await scope.Crash();
            control = await scope.Start(Register);
        }

        var crystal = control.GetCrystal<RecoveryPoints>();
        using (var dataScope = await crystal.Data.PointA.TryLock())
        {// The data is not saved while it is locked.
            Assert.Equal(2, dataScope.Data?.First);
            dataScope.Data!.Second = 3;
            await AddFiles(control, 2 * Megabyte);
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            await scope.LimitJournal();
            await scope.Crash();
        }

        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(Register);
            var data = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
            Assert.Equal((2, 3), (data.First, data.Second));
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAreRestoredAfterTwoOfThreeFilesHaveBeenLost(bool isChanged)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 3, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        List<string> files = new();
        for (var i = 1; i <= 3; i++)
        {
            await Set(point, x => x.First = i);
            await control.Store(TestContext.Current.CancellationToken);
            await scope.WaitForFiler();
            files.Add(Assert.Single(scope.GetStorageFiles(), x => !files.Contains(x)));
        }

        await Set(point, x => x.Second = 4);
        await scope.Crash();
        File.Delete(files[1]);
        File.Delete(files[2]);

        // The metadata is not saved, so the next start replays the use of the oldest file.
        for (var i = 0; i < 3; i++)
        {
            control = await scope.Start(Register, false);
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            var data = (await point.TryGet())!;
            Assert.Equal((3, 4 + (isChanged ? i : 0)), (data.First, data.Second));
            Assert.True(File.Exists(files[0]));
            if (isChanged)
            {
                await Set(point, x => x.Second++);
            }

            await scope.Crash();
        }

        control = await scope.Start(Register);
        await scope.Stop();
        control = await scope.Start(Register);
        Assert.Equal(3, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!.First);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task NewDataIsRestoredAfterAllFilesHaveBeenLost(int histories, bool isSaved)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = histories, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        for (var i = 0; i < histories; i++)
        {
            await Set(point, x => (x.First, x.Second) = (i + 1, 1));
            await control.Store(TestContext.Current.CancellationToken);
        }

        await Set(point, x => x.First = 5); // Depends on the lost files
        await scope.Crash();
        var files = scope.GetStorageFiles();
        Assert.Equal(histories, files.Length);
        Array.ForEach(files, File.Delete);

        control = await scope.Start(Register, false);
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        Assert.Null(await point.TryGet());
        await Set(point, x => x.First = 7);
        if (isSaved)
        {
            Assert.True(await point.StoreData(StoreMode.StoreOnly));
            await Set(point, x => x.First = 8);
        }

        await scope.Crash();
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(Register);
            var data = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
            Assert.Equal((isSaved ? 8 : 7, 0), (data.First, data.Second));
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewDataIsNotMixedWithChangesOfTheLostData(bool isMapSaved)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register, false);
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await Set(points.PointA, x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Set(points.PointB, x => x.First = 1); // It is not saved, so the replay starts here.
        await Set(points.PointA, x => x.Second = 2);
        Assert.True(await points.PointA.StoreData(StoreMode.TryRelease));
        await scope.WaitForFiler();
        Array.ForEach(scope.GetStorageFiles(), File.Delete);
        Assert.Null(await points.PointA.TryGet());
        await Set(points.PointA, x => x.First = 7);
        if (isMapSaved)
        {
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryPoints>().Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash();
        control = await scope.Start(Register);
        points = control.GetCrystal<RecoveryPoints>().Data;
        var data = (await points.PointA.TryGet())!;
        Assert.Equal((7, 0), (data.First, data.Second));
        Assert.Equal(1, (await points.PointB.TryGet())!.First);
    }

    private static async Task SaveMap(ICrystal crystal)
        => Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));

    /// <summary>
    /// Saves two versions of a point, and deletes the file of the later one. The change is still in the journal.
    /// </summary>
    /// <returns>The remaining files.</returns>
    private static async Task<string[]> LoseLatestFile(RecoveryScope scope, bool isCrashed = false)
    {
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = scope.GetStorageFiles();
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);
        await (isCrashed ? scope.Crash() : scope.Stop());
        File.Delete(Assert.Single(scope.GetStorageFiles().Except(files)));
        return files;
    }

    private static async Task Set(StoragePoint<RecoveryData> point, Action<RecoveryData> action)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        action(dataScope.Data);
    }
}
