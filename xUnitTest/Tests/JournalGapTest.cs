// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that a journal file that has been lost for good affects only the changes in it, and those that depend on them.
/// </summary>
public class JournalGapTest
{
    private const int NumberOfFiles = 5;

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(NumberOfFiles - 2, false)]
    public async Task ChangesBeforeAMissingFileAreApplied(int missingFile, bool isPartial)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalFileLength = isPartial ? 1 : null, };
        var control = await scope.Start(Register, false);
        var points = control.GetCrystal<RecoveryPoints>().Data;
        points.Value = 1;
        await SetPoint(points.PointA, 1);
        await SetPoint(points.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = new List<string>(Directory.GetFiles(scope.JournalDirectory));
        for (var i = 0; i < NumberOfFiles; i++)
        {
            points.Value = i + 2;
            await SetPoint(points.PointA, i + 2);
            if (i == missingFile + 1)
            {// A snapshot and a storage file that do not depend on the missing file
                control.GetCrystal<RecoveryData2>().Data.Value = 10;
                Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData2>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                control.GetCrystal<RecoveryData2>().Data.Value = 11;
                await SetPoint(points.PointB, 12);
                Assert.True(await points.PointB.StoreData(StoreMode.StoreOnly));
            }

            await control.StoreJournal();
            files.Add(Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files)));
        }

        await scope.Crash();
        File.Delete(files[^(NumberOfFiles - missingFile)]);
        files.RemoveAt(files.Count - (NumberOfFiles - missingFile));
        scope.HasBackgroundTask = false;
        for (var i = 0; i < 2; i++)
        {// The recovery can be repeated, since the files are kept until the data has been saved.
            control = await scope.Start(Register);
            await AssertData(missingFile + 1, 11, 12);
            Assert.All(files, x => Assert.True(File.Exists(x)));
            Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, "KeepUnlistedFiles.txt"))); // The loss was found.
            await scope.Crash();
        }

        // New changes do not depend on the missing file after the data has been saved.
        control = await scope.Start(Register);
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryPoints>().Data.Value = 20;
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 20);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 21);
        await scope.Crash();
        control = await scope.Start(Register);
        await AssertData(20, 11, 21);

        // The files before the missing one are deleted when they are not necessary any more.
        await scope.Stop();
        control = await scope.Start(Register);
        await AssertData(20, 11, 21);
        await scope.WaitForFiler();
        Assert.All(files.Take(files.Count - (NumberOfFiles - missingFile - 1)), x => Assert.False(File.Exists(x)));
        Assert.True(File.Exists(files[^1]));

        async Task AssertData(int value, int value2, int pointB)
        {
            var points = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal((value, value, pointB), (points.Value, await GetPoint(points.PointA), await GetPoint(points.PointB)));
            Assert.Equal(value2, control.GetCrystal<RecoveryData2>().Data.Value);
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryPoints>();
            registration.Add<RecoveryData2>();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task JournalIsLimitedAfterAFileHasBeenLost(bool isMissing, bool isBackground, bool isDirectlyBeforeTheLastFile)
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i <= 5; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        await scope.Crash();
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        var lostFile = files[isDirectlyBeforeTheLastFile ? ^2 : ^3];
        if (isMissing)
        {
            File.Delete(lostFile);
        }
        else
        {
            Damage(lostFile);
        }

        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        var value = isDirectlyBeforeTheLastFile ? 3 : 2;
        Assert.Equal(value, data.First);

        // When the data has been saved, the files of the previous session are not necessary any more.
        data.Second = 6;
        if (isBackground)
        {
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            await control.StoreJournal();
            await scope.LimitJournal();
        }
        else
        {
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.WaitForFiler();
        Assert.All(files, x => Assert.False(File.Exists(x)));
        data.Second = 7;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((value, 7), (data.First, data.Second));
    }

    [Fact]
    public async Task FileThatIsCutOffIsSkipped()
    {// The last file was not written completely, and new files follow it.
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        for (var i = 1; i <= 3; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        await scope.Crash();
        var file = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Last();
        await File.WriteAllBytesAsync(file, (await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken))[..^1], TestContext.Current.CancellationToken);
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryData>());
            Assert.Equal((2, 0), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
            control.GetCrystal<RecoveryData>().Data.Second = 1; // Depends on the lost change, since no snapshot has been saved.
            await scope.Crash();
        }

        control = await scope.Start(x => x.Add<RecoveryData>());
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.False(File.Exists(file));
        control.GetCrystal<RecoveryData>().Data.Second = 4;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((2, 4), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task JournalContinuesAfterAnIncompleteFile(bool isEmpty, bool isSaved)
    {// The process ended while the last file was being written.
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.StoreJournal();
        var position = control.Journal!.GetCurrentPosition();
        data.First = 2;
        if (isSaved)
        {// The snapshot is newer than the remaining records.
            data.Second = 3;
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash();
        var file = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Last();
        var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        var length = isEmpty ? 0 : bytes.Length / 2;
        await File.WriteAllBytesAsync(file, bytes[..length], TestContext.Current.CancellationToken);

        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        var expected = isSaved ? (2, 3) : (1, 0);
        Assert.Equal(expected, (data.First, data.Second));
        Assert.True(control.Journal!.GetCurrentPosition() >= position + (ulong)length);
        await control.Store(TestContext.Current.CancellationToken);
        data.Second = 4;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((expected.Item1, 4), (data.First, data.Second));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task LostChangesAreFoundWhenTheCrystalIsLoadedLater(bool isMissing, bool hasEarlierChanges, bool hasLaterChanges)
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData2>(), false);
        var crystal = Create();
        crystal.Data.First = hasEarlierChanges ? 1 : 0;
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i <= 4; i++)
        {
            control.GetCrystal<RecoveryData2>().Data.Value = i;
            if (i switch { 2 => hasEarlierChanges, 4 => hasLaterChanges, _ => true, })
            {
                crystal.Data.First = i;
            }

            await control.StoreJournal();
        }

        await scope.Crash();
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        if (isMissing)
        {
            File.Delete(files[^2]);
        }
        else
        {
            Damage(files[^2]);
        }

        // The other data is saved. The files are still necessary for the crystal.
        control = await scope.Start(x => x.Add<RecoveryData2>());
        Assert.Equal(2, control.GetCrystal<RecoveryData2>().Data.Value);
        control.GetCrystal<RecoveryData2>().Data.Value = 5;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.True(File.Exists(files[hasEarlierChanges ? ^3 : ^1]));

        // The later changes depend on the lost one. The crystal is saved, so that new changes do not depend on it.
        var value = hasEarlierChanges ? 2 : 0;
        crystal = Create();
        Assert.Equal(value, crystal.Data.First);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        while (snapshots.SequenceEqual(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        crystal.Data.Second = 6;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        crystal = Create();
        Assert.Equal((value, 6), (crystal.Data.First, crystal.Data.Second));
        Assert.Equal(5, control.GetCrystal<RecoveryData2>().Data.Value);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.All(files, x => Assert.False(File.Exists(x)));

        ICrystal<RecoveryData> Create()
            => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>());
    }

    [Fact]
    public async Task ChangesAreNotAppliedWithoutAnEarlierMissingChange()
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<LargeDocument>());
        var data = control.GetCrystal<LargeDocument>().Data;
        data.Count = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.Text = new('a', 100_000); // The change is not in the journal, but in the next snapshot.
        data.Count = 2;
        await control.Store(TestContext.Current.CancellationToken);
        data.Text = new('b', 100_000);
        data.Count = 3;
        await scope.Crash();

        // The changes since the second large one are discarded, and new changes are based on the snapshot.
        control = await scope.Start(x => x.Add<LargeDocument>());
        data = control.GetCrystal<LargeDocument>().Data;
        Assert.Equal(('a', 2), (data.Text[0], data.Count));
        data.Count = 4;
        await control.StoreJournal();
        await scope.CopyTo("saved");
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<LargeDocument>());
        data = control.GetCrystal<LargeDocument>().Data;
        Assert.Equal(('a', 4), (data.Text[0], data.Count));
        await scope.Crash(false);

        // The previous snapshot does not contain the first large change, so the new changes cannot be applied to it, either.
        scope.RestoreFrom("saved");
        Damage(scope.GetSnapshots(scope.DataDirectory, nameof(LargeDocument))[^1]);
        control = await scope.Start(x => x.Add<LargeDocument>());
        data = control.GetCrystal<LargeDocument>().Data;
        Assert.Equal((string.Empty, 1), (data.Text, data.Count));
    }

    [Fact]
    public async Task ChangesAfterTheLostStartAreNotAppliedToACrystalThatIsLoadedLater()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData2>(), false);
        var crystal = Create();
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i <= 4; i++)
        {
            crystal.Data.First = i;
            await control.StoreJournal();
            control.GetCrystal<RecoveryData2>().Data.Value = i;
            await control.StoreJournal();
        }

        await scope.Crash();
        foreach (var x in Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Take(2))
        {// The files that contain the snapshots and the next change
            File.Delete(x);
        }

        control = await scope.Start(x => x.Add<RecoveryData2>());
        control.GetCrystal<RecoveryData2>().Data.Value = 5;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.LimitJournal();
        crystal = Create();
        Assert.Equal(1, crystal.Data.First);
        await control.Store(TestContext.Current.CancellationToken);
        crystal.Data.Second = 6;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        crystal = Create();
        Assert.Equal((1, 6), (crystal.Data.First, crystal.Data.Second));

        ICrystal<RecoveryData> Create()
            => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>());
    }

    [Fact]
    public async Task NewChangesOfPointsAreRestoredAfterTheLatestMapHasBeenLost()
    {// After a clean shutdown, the older map is used, since the records that follow it have been lost, too.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 2);
        await scope.Stop();
        Damage(scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName)[^1]);
        Array.ForEach(Directory.GetFiles(scope.JournalDirectory).Except(files).ToArray(), Damage);
        var snapshots = scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName)[..^1];

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((1, 0), (await GetPoint(points.PointA), await GetPoint(points.PointB)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (snapshots.SequenceEqual(scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName)))
        {// The map is saved as soon as possible, since new changes cannot be applied to the older one.
            await Task.Delay(20, timeout.Token);
        }

        await SetPoint(points.PointA, 3);
        await SetPoint(points.PointB, 4);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((3, 4), (await GetPoint(points.PointA), await GetPoint(points.PointB)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostRecordsThatAreNotNecessaryDoNotAffectLaterChanges(bool isDynamic)
    {// The files of the first session are damaged after the clean shutdown.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        var crystal = GetCrystal();
        await SetPoint(crystal.Data.PointA, 1);
        await SetPoint(crystal.Data.PointB, 2);
        control.GetCrystal<RecoveryData2>().Data.Value = 3;
        await scope.Stop();
        var storageFiles = scope.GetStorageFiles();
        Array.ForEach(Directory.GetFiles(scope.JournalDirectory), Damage);

        control = await scope.Start(Register, false);
        crystal = GetCrystal();
        await SetPoint(crystal.Data.PointA, 4);
        crystal.Data.Value = 5;
        control.GetCrystal<RecoveryData2>().Data.Value = 6;
        await scope.Crash();

        // The files of the points cannot be read during the replay.
        var locks = storageFiles.Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
        control = await scope.Start(Register);
        crystal = GetCrystal();
        Assert.Equal((5, 6), (crystal.Data.Value, control.GetCrystal<RecoveryData2>().Data.Value));
        Array.ForEach(locks, x => x.Dispose());
        Assert.Equal((4, 2), (await GetPoint(crystal.Data.PointA), await GetPoint(crystal.Data.PointB)));

        void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData2>();
            if (!isDynamic)
            {
                registration.Add<RecoveryPoints>();
            }
        }

        ICrystal<RecoveryPoints> GetCrystal()
            => control.GetOrCreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
    }

    [Fact]
    public async Task InterruptedDeletionIsNotALoss()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(Register, false);
        control.GetCrystal<RecoveryData2>().Data.Value = 1; // Not changed any more
        for (var i = 1; i <= 4; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.StoreJournal();
            if (i == 2)
            {// The snapshot is in the middle of the files.
                Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData2>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            }
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Select(x => (Path: x, Data: File.ReadAllBytes(x))).ToArray();

        scope.JournalCapacity = 0;
        control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.Second = 4;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();

        Assert.All(files, x => Assert.False(File.Exists(x.Path)));
        control.GetCrystal<RecoveryData>().Data.Second = 5;
        control.GetCrystal<RecoveryData2>().Data.Value = 6;
        await scope.Crash();

        // The files are not deleted in order, and the process ended before all of them were deleted.
        await File.WriteAllBytesAsync(files[1].Path, files[1].Data, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(files[2].Path, files[2].Data, TestContext.Current.CancellationToken);
        control = await scope.Start(Register);
        await scope.WaitForFiler();
        Assert.All(files, x => Assert.False(File.Exists(x.Path)));
        Assert.Equal((4, 5), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
        Assert.Equal(6, control.GetCrystal<RecoveryData2>().Data.Value);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryData2>();
        }
    }

    [Fact]
    public async Task FileThatReturnsAfterItsRecordsHaveBeenReplacedIsDeleted()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        for (var i = 1; i <= 2; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        var files = Directory.GetFiles(scope.JournalDirectory);
        data.First = 3;
        data.First = 1_000_000; // This record is longer, so the following files do not begin at the end of this one.
        await scope.Crash();
        var lostFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));
        var bytes = await File.ReadAllBytesAsync(lostFile, TestContext.Current.CancellationToken);
        File.Delete(lostFile);

        // The journal continues at the same position with other records.
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal(2, data.First);
        for (var i = 1; i <= 3; i++)
        {
            data.Second = i;
            await control.StoreJournal();
        }

        var position = control.Journal!.GetCurrentPosition();
        await scope.Crash();
        await File.WriteAllBytesAsync(lostFile, bytes, TestContext.Current.CancellationToken);

        // The records cannot be read across the overlapping files, but the earlier changes can be applied.
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(x => x.Add<RecoveryData>());
            Assert.Equal((2, 0), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
            Assert.Equal(position, control.Journal!.GetCurrentPosition());
            Assert.False(File.Exists(lostFile));
            await scope.Crash();
        }
    }

    private static async Task SetPoint(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }

    private static async Task<int> GetPoint(StoragePoint<RecoveryData> point)
        => (await point.TryGet())?.First ?? 0;
}
