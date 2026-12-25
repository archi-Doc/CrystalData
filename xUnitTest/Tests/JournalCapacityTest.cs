// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Supplement;
using Tinyhand;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class CapacityData
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;
}

/// <summary>
/// Provides the methods to fill a journal that has a small capacity.
/// </summary>
public abstract class JournalCapacityTestBase
{
    protected const int Megabyte = 1024 * 1024;
    protected const int FileLength = 1024 * 64;
    protected const int RecordLength = 10_000;

    protected static async Task WaitForBackgroundSave(CrystalControl control)
    {// The queues are processed when the system time changes.
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds >= time + 2);
    }

    protected static void AddRecords(CapacityData data, int length)
    {
        for (var i = 0; i < length; i += RecordLength)
        {
            data.Text = new((char)('a' + (i % 26)), RecordLength);
        }
    }

    protected static async Task AddFiles(CrystalControl control, int length)
    {
        var data = control.GetCrystal<CapacityData>().Data;
        for (var i = 0; i < length; i += FileLength)
        {// Without saving the journal, the records would be saved in one large file.
            AddRecords(data, FileLength);
            await control.StoreJournal();
        }
    }

    protected static int GetSize(CrystalControl control)
        => (int)(control.Journal!.GetCurrentPosition() - control.Journal.GetStartingPosition());

    protected static async Task SetPoint(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }

    protected static async Task<int> GetPoint(StoragePoint<RecoveryData> point)
        => (await point.TryGet())?.First ?? 0;

    private protected static void Register(RecoveryScope.Registration registration)
    {
        registration.Add<CapacityData>();
        registration.Add<RecoveryPoints>();
    }
}

/// <summary>
/// Verifies that the oldest journal files are deleted when all data is saved.
/// </summary>
public class JournalCapacityTest : JournalCapacityTestBase
{
    [Fact]
    public async Task JournalIsLimitedByShortSessions()
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, };
        var position = 0ul;
        for (var i = 0; i < 8; i++)
        {
            var control = await scope.Start(Register);
            Assert.True(control.Journal!.GetCurrentPosition() >= position);
            var data = control.GetCrystal<CapacityData>().Data;
            var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            Assert.Equal((i, i), (data.Value, await GetPoint(point)));
            AddRecords(data, Megabyte / 3);
            data.Value = i + 1;
            await SetPoint(point, i + 1);
            position = control.Journal.GetCurrentPosition();
            await scope.Stop();
            Assert.InRange(scope.GetJournalSize(), Math.Min(Megabyte / 3 * i, Megabyte / 2), Megabyte);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderSnapshotIsRestoredIfTheDataHasNotBeenChangedForALongTime(bool isCrashed)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryPoints>();
        crystal.Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        Assert.True(Waypoint.TryParse(Path.GetFileName(snapshots[^1]).Split('.')[1], out var waypoint));

        // The records that follow the snapshot are deleted because of the capacity.
        await AddFiles(control, 2 * Megabyte);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal!.GetStartingPosition() > waypoint.JournalPosition);
        crystal.Data.Value = 2;
        await control.Store(TestContext.Current.CancellationToken);
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        // The journal still contains all changes since the older snapshot.
        snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        Assert.Equal(2, snapshots.Length);
        File.Delete(snapshots[^1]);
        control = await scope.Start(Register);
        Assert.Equal(2, control.GetCrystal<RecoveryPoints>().Data.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAreRestoredAfterACrashDuringTheFirstSave(bool isMap)
    {// The records before the clean shutdown have been deleted because of the capacity. They are not necessary for the previous snapshot.
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryPoints>().Data.Value = 1;
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        control.GetCrystal<CapacityData>().Data.Value = 1;
        await scope.Stop();

        control = await scope.Start(Register);
        var position = control.Journal!.GetCurrentPosition();
        var crystal = control.GetCrystal<RecoveryPoints>();
        crystal.Data.Value = 2;
        await SetPoint(crystal.Data.PointA, 2);
        await control.StoreJournal();
        await scope.LimitJournal();
        Assert.Equal(position, control.Journal.GetStartingPosition());
        var savedCrystal = isMap ? (IPersistable)crystal.Storage.GetType().GetField("mapCrystal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(crystal.Storage)! : crystal;
        Assert.Equal(CrystalResult.Success, await savedCrystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash(false);
        var snapshots = isMap ? scope.GetSnapshots(scope.StorageDirectory, StorageMap.FileName) : scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        using (var stream = new FileStream(snapshots[^1], FileMode.Open))
        {// The process ended while the snapshot was being written.
            stream.SetLength(stream.Length / 2);
        }

        control = await scope.Start(Register);
        Assert.Equal((2, 2), (control.GetCrystal<RecoveryPoints>().Data.Value, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA)));
    }

    [Fact]
    public async Task JournalIsLimitedWithoutCleanShutdown()
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, };
        for (var i = 0; i < 8; i++)
        {
            var control = await scope.Start(Register);
            var data = control.GetCrystal<CapacityData>().Data;
            var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            Assert.Equal((i, i), (data.Value, await GetPoint(point)));
            AddRecords(data, Megabyte / 3);
            await control.Store(TestContext.Current.CancellationToken);
            Assert.InRange(GetSize(control), 1, Megabyte);

            AddRecords(data, Megabyte / 3);
            data.Value = i + 1;
            await SetPoint(point, i + 1);
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrystalsThatAreNotLoadedAreNotLost(bool isLoadedLater)
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, LoadCrystals = false, };
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await scope.Stop();

        control = await scope.Start(Register);
        var data = control.GetCrystal<CapacityData>().Data;
        AddRecords(data, Megabyte * 2);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);
        data.Value = 2;
        if (isLoadedLater)
        {// The latest snapshot precedes the first record of the journal.
            control.GetCrystal<RecoveryPoints>().Data.Value = 3;
            await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, 4);
        }

        await scope.Crash();
        control = await scope.Start(Register);
        await AssertData(1);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 5);
        await scope.Crash();
        control = await scope.Start(Register);
        await AssertData(5);

        async Task AssertData(int value)
        {
            var points = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal(2, control.GetCrystal<CapacityData>().Data.Value);
            Assert.Equal((value, isLoadedLater ? 3 : 0, isLoadedLater ? 4 : 0), (await GetPoint(points.PointA), points.Value, await GetPoint(points.PointB)));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // The supplement is lost.
    [InlineData(2)] // The journal of the previous session is deleted.
    public async Task CrystalsBeyondTheLimitOfTheSupplementAreRecovered(int lostFile)
    {
        const int Count = 120;
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(x => x.Add<CapacityData>());
        if (lostFile == 2)
        {
            AddRecords(control.GetCrystal<CapacityData>().Data, Megabyte);
            await scope.Stop();
            Directory.Delete(scope.JournalDirectory, true);
            control = await scope.Start(x => x.Add<CapacityData>());
            Assert.True(control.Journal!.GetCurrentPosition() < Megabyte);
        }

        var crystals = Create();
        for (var i = 0; i < Count; i++)
        {
            crystals[i].Data.First = i + 1;
        }

        await control.Store(TestContext.Current.CancellationToken);
        var position = control.Journal!.GetCurrentPosition();
        for (var i = 1; i <= 3; i++)
        {
            control.GetCrystal<CapacityData>().Data.Value = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        Assert.True(control.Journal.GetStartingPosition() > position); // Only the last file remains.
        for (var i = 0; i < Count; i += 2)
        {
            crystals[i].Data.Second = i + 2;
        }

        await scope.Crash();
        if (lostFile == 1)
        {
            File.Delete(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName));
        }

        control = await scope.Start(x => x.Add<CapacityData>());
        crystals = Create();
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal((i + 1, i % 2 == 0 ? i + 2 : 0), (crystals[i].Data.First, crystals[i].Data.Second));
        }

        ICrystal<RecoveryData>[] Create()
            => Enumerable.Range(0, Count).Select(x => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>($"data{x}"))).ToArray();
    }

    [Theory]
    [InlineData("Deleted")]
    [InlineData("DeletedStorage")]
    [InlineData("DeletedAndChanged")] // The temporary data of the deleted crystal is changed.
    [InlineData("Replaced")] // No snapshot can be loaded, so new data is created.
    public async Task RecordsOfDeletedDataDoNotKeepFiles(string action)
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(x => x.Add<CapacityData>());
        var configuration = scope.GetConfiguration<RecoveryPoints>("Deleted");
        if (action == "DeletedStorage")
        {
            configuration = configuration with { StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(scope.StorageDirectory)), };
        }

        var crystal = control.CreateCrystal<RecoveryPoints>(configuration);
        crystal.Data.Value = 1;
        await SetPoint(crystal.Data.PointA, 1);
        if (action != "Replaced")
        {
            Assert.Equal(CrystalResult.Success, await crystal.Delete());
        }

        if (action == "DeletedAndChanged")
        {
            crystal.Data.Value = 2;
        }

        control.GetCrystal<CapacityData>().Data.Value = 1;
        await scope.Crash();
        if (action == "Replaced")
        {
            await File.WriteAllTextAsync(Assert.Single(scope.GetSnapshots(scope.DataDirectory, "Deleted")), "Damaged", TestContext.Current.CancellationToken);
            control = await scope.Start(x => x.Add<CapacityData>());
            Assert.Equal(0, control.CreateCrystal<RecoveryPoints>(configuration).Data.Value);
            await scope.Crash();
        }

        // Nobody loads the deleted data.
        control = await scope.Start(x => x.Add<CapacityData>());
        Assert.Equal(1, control.GetCrystal<CapacityData>().Data.Value);
        var position = control.Journal!.GetCurrentPosition();
        for (var i = 2; i <= 4; i++)
        {
            control.GetCrystal<CapacityData>().Data.Value = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        Assert.True(control.Journal.GetStartingPosition() >= position);
    }

    [Fact]
    public async Task JournalTestSkipsDeletedRecords()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 3, StorageHistoryFiles = 3, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        for (var i = 1; i < 10; i++)
        {
            control.GetCrystal<CapacityData>().Data.Value = i;
            await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, i);
            await control.StoreJournal();
            if (i % 2 == 0)
            {
                await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointB, i);
            }

            await control.Store(TestContext.Current.CancellationToken);
            Assert.True(await control.TestAllJournals());
        }

        Assert.True(control.Journal!.GetStartingPosition() > 1);
    }
}

/// <summary>
/// Verifies that the background task deletes the oldest journal files, and saves the data that is based on them first.
/// </summary>
public class JournalCapacityBackgroundTest : JournalCapacityTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalIsLimitedInTheBackground(bool hasBackup)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, JournalCapacity = 1, JournalFileLength = FileLength, JournalSaveInterval = 1_000, };
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.First = 1; // Not changed anymore.
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await SetPoint(points.PointA, 2);
        await SetPoint(points.PointB, 3);
        var data = control.GetCrystal<CapacityData>().Data;
        AddRecords(data, Megabyte * 4);

        // The data is saved before the normal save delay (1 minute), since the files cannot be deleted without it.
        await WaitUntil(() => GetSize(control) <= Megabyte);
        await scope.WaitForFiler();
        Assert.InRange(scope.GetJournalSize(), 1, Megabyte);
        if (hasBackup)
        {
            Assert.InRange(scope.GetJournalSize(scope.JournalBackupDirectory), 1, Megabyte);
        }

        AddRecords(data, Megabyte / 4);
        data.Value = 4;
        await SetPoint(points.PointB, 5);
        await scope.Crash();
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(Register);
            Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
            Assert.Equal(4, control.GetCrystal<CapacityData>().Data.Value);
            points = control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal((2, 5), (await GetPoint(points.PointA), await GetPoint(points.PointB)));
            await scope.Stop();
            Assert.InRange(scope.GetJournalSize(), 1, Megabyte);
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CapacityData>();
            registration.Add<RecoveryData>();
            registration.Add<RecoveryPoints>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingJournalIsLimited(bool isCrashed)
    {
        await using var scope = new RecoveryScope { JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<CapacityData>().Data;
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        AddRecords(data, Megabyte * 2);
        await control.Store(TestContext.Current.CancellationToken);
        await SetPoint(point, 1);
        AddRecords(data, Megabyte * 2);
        data.Value = 2;
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        Assert.True(scope.GetJournalSize() > Megabyte * 4);
        scope.JournalCapacity = 1;
        control = await scope.Start(Register);
        await WaitUntil(() => GetSize(control) <= Megabyte);
        await scope.Crash();
        Assert.InRange(scope.GetJournalSize(), 1, Megabyte);
        control = await scope.Start(Register);
        Assert.Equal(2, control.GetCrystal<CapacityData>().Data.Value);
        Assert.Equal(1, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesOfCrystalThatIsNotLoadedAreKept(bool isBackground)
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(x => x.Add<CapacityData>());
        var data = control.GetCrystal<CapacityData>().Data;
        var crystal = Create();
        AddRecords(data, Megabyte);
        crystal.Data.Value = 1;
        await SetPoint(crystal.Data.PointA, 1);
        await SetPoint(crystal.Data.PointB, 1);
        await control.Store(TestContext.Current.CancellationToken);

        var position = control.Journal!.GetCurrentPosition();
        await SetPoint(crystal.Data.PointA, 2);
        Assert.True(await crystal.Data.PointA.StoreData(StoreMode.StoreOnly)); // The previous file is deleted, but the storage map is not saved.
        crystal.Data.Value = 3;
        await SetPoint(crystal.Data.PointB, 4);
        await scope.Crash();

        // The crystal is created after a large number of changes.
        control = await scope.Start(x => x.Add<CapacityData>());
        data = control.GetCrystal<CapacityData>().Data;
        AddRecords(data, Megabyte * 3);
        await Limit();
        Assert.InRange(control.Journal!.GetStartingPosition(), 2ul, position);

        crystal = Create();
        Assert.Equal((3, 2, 4), (crystal.Data.Value, await GetPoint(crystal.Data.PointA), await GetPoint(crystal.Data.PointB)));

        // The changes are saved, and the files are deleted.
        await Limit();
        Assert.InRange(GetSize(control), 1, Megabyte);
        await SetPoint(crystal.Data.PointB, 5);
        await scope.Crash();
        control = await scope.Start(x => x.Add<CapacityData>());
        crystal = Create();
        Assert.Equal((3, 2, 5), (crystal.Data.Value, await GetPoint(crystal.Data.PointA), await GetPoint(crystal.Data.PointB)));

        ICrystal<RecoveryPoints> Create()
            => control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>() with
            {
                StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(scope.StorageDirectory + "2")),
            });

        async Task Limit()
        {
            if (!isBackground)
            {
                await control.Store(TestContext.Current.CancellationToken);
                return;
            }

            await control.StoreJournal();
            await scope.LimitJournal();
            await WaitForBackgroundSave(control); // The unsaved data was added to the queue.
            await scope.LimitJournal();
        }
    }
}

/// <summary>
/// Verifies that changes are not lost or mixed when some data cannot be saved or loaded.
/// </summary>
public class JournalCapacityRecoveryTest : JournalCapacityTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesThatCannotBeSavedAreKept(bool isPoint)
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, JournalSaveInterval = 500, };
        var control = await scope.Start(Register);
        var broken = control.GetCrystal<CallbackData>().Data;
        if (isPoint)
        {
            using var dataScope = await control.GetCrystal<CallbackRoot>().Data.Point.TryLock();
            Assert.True(dataScope.IsValid);
            broken = dataScope.Data;
        }

        broken.Value = 1;
        await AddFiles(control, Megabyte);
        await control.Store(TestContext.Current.CancellationToken);
        var count = 0;
        broken.Serialized = Fail;
        broken.Value = 2;
        var position = control.Journal!.GetCurrentPosition();
        await AddFiles(control, Megabyte * 2);
        await WaitUntil(() => count >= 2); // The save is tried again.
        Assert.InRange(control.Journal.GetStartingPosition(), 2ul, position);
        await scope.Crash();

        // The change is restored and saved, and the files are deleted.
        control = await scope.Start(Register);
        Assert.Equal(2, await GetValue());
        await WaitUntil(() => GetSize(control) <= Megabyte);
        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal(2, await GetValue());

        async Task<int> GetValue()
            => isPoint ? (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value : control.GetCrystal<CallbackData>().Data.Value;

        void Fail()
        {
            Interlocked.Increment(ref count);
            throw new InvalidOperationException("The data cannot be serialized.");
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CapacityData>();
            registration.Add<CallbackData>();
            registration.Add<CallbackRoot>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviousSnapshotIsUsedAfterItsRecordsAreDeleted(bool isCrashed)
    {// The latest snapshot is damaged, and the records after the previous snapshot have been deleted.
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = 2, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await control.Store(TestContext.Current.CancellationToken);
        var position = control.Journal!.GetCurrentPosition();
        control.GetCrystal<CapacityData>().Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal.GetStartingPosition() >= position);
        if (isCrashed)
        {
            data.Second = 3;
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        // The remaining changes are not applied to the previous data, since they depend on the lost ones.
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.Equal(2, snapshots.Length);
        await File.WriteAllTextAsync(snapshots[1], "Damaged", TestContext.Current.CancellationToken);
        control = await scope.Start(Register);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 0), (data.First, data.Second));
        Assert.Equal(1, control.GetCrystal<CapacityData>().Data.Value);
        await WaitForBackgroundSave(control); // New changes can be restored from now on.
        data.Second = 4;
        await scope.Crash();
        control = await scope.Start(Register);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 4), (data.First, data.Second));

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CapacityData>();
            registration.Add<RecoveryData>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviousStorageFileIsUsedAfterItsRecordsAreDeleted(bool isCrashed)
    {// The latest file is damaged, and the records after the previous file have been deleted.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalCapacity = 0, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);
        var latest = Assert.Single(scope.GetStorageFiles(), x => x != previous);
        var position = control.Journal!.GetCurrentPosition();
        control.GetCrystal<CapacityData>().Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal.GetStartingPosition() >= position);

        if (isCrashed)
        {
            using (var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock())
            {
                Assert.True(dataScope.IsValid);
                dataScope.Data.Second = 3;
            }

            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        // The remaining changes are not applied to the previous data, since they depend on the lost ones.
        await File.WriteAllTextAsync(latest, "Damaged", TestContext.Current.CancellationToken);
        scope.HasBackgroundTask = false;
        for (var i = 0; i < 3; i++)
        {// The result is the same if the process ends again before the data has been saved.
            control = await scope.Start(Register);
            await AssertPoint(1, 0);
            await scope.Crash();
        }

        scope.HasBackgroundTask = true;
        control = await scope.Start(Register);
        await AssertPoint(1, 0);
        await WaitForBackgroundSave(control); // New changes can be restored from now on.
        using (var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Second = 4;
        }

        await scope.Crash();
        control = await scope.Start(Register);
        await AssertPoint(1, 4);
        await scope.Stop();
        control = await scope.Start(Register);
        await AssertPoint(1, 4);

        async Task AssertPoint(int first, int second)
        {
            var data = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet();
            Assert.NotNull(data);
            Assert.Equal((first, second), (data.First, data.Second));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderStorageFileIsRestoredIfTheDataHasNotBeenChangedForALongTime(bool isCrashed)
    {// The records that follow the older file have been deleted, but none of them changed the data.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register, false);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        await AddFiles(control, 2 * Megabyte);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(control.Journal!.GetStartingPosition() > 1);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        File.Delete(Assert.Single(scope.GetStorageFiles(), x => x != previous));
        for (var i = 2; i < 5; i++)
        {
            control = await scope.Start(Register, false);
            Assert.Equal(i, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
            await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, i + 1);
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsAfterTheOlderStorageFileAreKept(bool isMapSaved)
    {// The latest file has been lost, so the changes in it only exist in the journal until the restored data has been saved.
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register, false);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = Assert.Single(scope.GetStorageFiles());
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await scope.Stop();
        File.Delete(Assert.Single(scope.GetStorageFiles(), x => x != previous));

        control = await scope.Start(Register, false);
        var crystal = control.GetCrystal<RecoveryPoints>();
        using (var dataScope = await crystal.Data.PointA.TryLock())
        {
            Assert.Equal(2, dataScope.Data!.First);
            dataScope.Data.Second = 3;
        }

        await AddFiles(control, 2 * Megabyte);
        await scope.LimitJournal();
        Assert.True(GetSize(control) > Megabyte);
        if (isMapSaved)
        {
            Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash();
        control = await scope.Start(Register, false);
        var data = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet();
        Assert.Equal((2, 3), (data?.First, data?.Second));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);
    }

    [Fact]
    public async Task UnreadableStorageFileIsRestoredAfterItsRecordsAreDeleted()
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await AddFiles(control, Megabyte * 2);
        await control.Store(TestContext.Current.CancellationToken);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2); // Exists only in the journal.
        await scope.Crash();

        StoragePoint<RecoveryData> point;
        using (new FileStream(Assert.Single(scope.GetStorageFiles()), FileMode.Open, FileAccess.Read, FileShare.None))
        {// The change cannot be applied while the journal is being replayed.
            control = await scope.Start(Register, false); // The background task would also limit the journal.
            point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            await Assert.ThrowsAsync<IOException>(async () => await point.TryGet());

            // Files that contain only records before the change are deleted.
            var position = control.Journal!.GetStartingPosition();
            Assert.True(position > 1);
            await AddFiles(control, Megabyte / 2);
            await scope.LimitJournal();
            Assert.True(control.Journal.GetStartingPosition() > position);
        }

        Assert.Equal(2, await GetPoint(point));
        await scope.Stop();
        control = await scope.Start(Register);
        Assert.Equal(2, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task ChangesFollowingLostRecordsAreNotMerged(int firstLostFile)
    {// The supplement and a part of the journal have been lost. The first file has not been deleted because of the capacity, since the journal is small.
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await control.StoreJournal();
        data.Second = 3;
        await scope.Crash();
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, files.Length);
        foreach (var x in files[firstLostFile..2])
        {
            File.Delete(x);
        }

        File.Delete(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName));
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 0), (data.First, data.Second));
        await WaitForBackgroundSave(control); // New changes can be restored from now on.
        data.First = 4;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((4, 0), (data.First, data.Second));
    }
}
