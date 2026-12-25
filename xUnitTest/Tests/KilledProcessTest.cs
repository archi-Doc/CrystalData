// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record KilledRecord
{
    public KilledRecord()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "First")]
    private int first;

    [Key(2, PropertyName = "Second")]
    private int second;
}

/// <summary>
/// Reproduces states that were found by terminating real processes at random times: files that were created but not written, and files that were written while the journal or the metadata was older.<br/>
/// No data may be lost, and no unnecessary files may remain.
/// </summary>
public class KilledProcessTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string KeepFilename = "KeepUnlistedFiles.txt";
    private const int NumberOfItems = 3;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)] // Only the backup is empty.
    public async Task EmptyJournalFileIsDeleted(bool hasBackup, bool isBackupEmpty)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.StoreJournal();
        var books = Directory.GetFiles(scope.JournalDirectory);
        control.GetCrystal<RecoveryData>().Data.First = 2;
        await scope.Crash();

        // The process ended after the file had been created, but before the data was written.
        var book = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(books));
        var backup = Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(book));
        if (isBackupEmpty)
        {
            book = backup;
        }
        else if (hasBackup)
        {
            File.Delete(backup);
        }

        File.WriteAllBytes(book, []);
        control = await scope.Start(x => x.Add<RecoveryData>(), false);
        await scope.WaitForFiler();
        Assert.False(File.Exists(book));
        Assert.Equal(isBackupEmpty ? 2 : 1, control.GetCrystal<RecoveryData>().Data.First);
        control.GetCrystal<RecoveryData>().Data.Second = 3;
        await scope.Crash();
        Assert.All(Directory.GetFiles(scope.RootDirectory, "*.incomplete", SearchOption.AllDirectories), x => Assert.NotEqual(0, new FileInfo(x).Length));
        if (hasBackup)
        {
            Assert.Equal(Directory.GetFiles(scope.JournalDirectory).Select(Path.GetFileName).Order(), Directory.GetFiles(scope.JournalBackupDirectory).Select(Path.GetFileName).Order());
        }

        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((isBackupEmpty ? 2 : 1, 3), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedJournalFileIsDeleted(bool hasBackup)
    {// Linux leaves complete pages of a file if the process is terminated while it is being written.
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var control = await scope.Start(Register, false);
        var data = control.GetCrystal<DeletionData>().Data;
        data.Value = 1;
        control.GetCrystal<RecoveryPoints>().Data.PointA.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        data.Value = 2;
        await control.StoreJournal();
        var books = Directory.GetFiles(scope.JournalDirectory);
        for (var i = 0; i < 3; i++)
        {
            data.Text = new((char)('a' + i), 6_000);
        }

        await scope.Crash();
        var book = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(books));
        var bytes = await File.ReadAllBytesAsync(book, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(book, bytes[..(3 * 4_096)], TestContext.Current.CancellationToken);
        if (hasBackup)
        {// The backup is written after the main file.
            File.Delete(Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(book)));
        }

        for (var i = 0; i < 3; i++)
        {// New changes are restored, although nothing is saved in the meantime.
            control = await scope.Start(Register, false);
            await scope.WaitForFiler();
            Assert.False(File.Exists(book));
            data = control.GetCrystal<DeletionData>().Data;
            Assert.Equal((2 + i, null), (data.Value, data.Text));
            Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
            data.Value++;
            await scope.Crash();
        }

        Assert.Empty(Directory.GetFiles(scope.RootDirectory, "KeepUnlistedFiles.txt", SearchOption.AllDirectories));

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<DeletionData>();
            registration.Add<RecoveryPoints>();
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)] // The main file could not be written before, so both files are unfinished.
    [InlineData(true, 4)]
    public async Task NewChangesFollowASnapshotThatIsNewerThanTheUnfinishedJournalFile(bool hasBackup, int backupPages)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var control = await scope.Start(x => x.Add<DeletionData>(), false);
        var data = control.GetCrystal<DeletionData>().Data;
        data.Value = 1;
        await control.StoreJournal();
        var books = Directory.GetFiles(scope.JournalDirectory);
        for (var i = 0; i < 3; i++)
        {
            data.Text = new((char)('a' + i), 6_000);
        }

        data.Value = 2;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<DeletionData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.Equal(books, Directory.GetFiles(scope.JournalDirectory));
        data.Value = 3;
        await scope.Crash();
        var book = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(books));
        var backup = Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(book));
        var bytes = await File.ReadAllBytesAsync(book, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(book, bytes[..(3 * 4_096)], TestContext.Current.CancellationToken);
        if (backupPages > 0)
        {
            await File.WriteAllBytesAsync(backup, bytes[..(backupPages * 4_096)], TestContext.Current.CancellationToken);
        }
        else if (hasBackup)
        {
            File.Delete(backup);
        }

        for (var i = 0; i < 3; i++)
        {
            control = await scope.Start(x => x.Add<DeletionData>(), false);
            await scope.WaitForFiler();
            Assert.False(File.Exists(book));
            Assert.False(File.Exists(backup));
            data = control.GetCrystal<DeletionData>().Data;
            Assert.Equal((2 + i, new string('c', 6_000)), (data.Value, data.Text));
            data.Value++;
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(6_000)] // The unfinished file is shorter than the first original.
    public async Task UnfinishedMergedJournalFileIsDeleted(int length)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<DeletionData>(), false);
        var data = control.GetCrystal<DeletionData>().Data;
        for (var i = 0; i < 100; i++)
        {
            data.Text = new((char)('a' + (i % 20)), length);
            if (i % 10 == 0)
            {
                await control.StoreJournal();
            }
        }

        data.Value = 1;
        await control.StoreJournal();
        await scope.CopyTo("originals");
        await control.MergeJournalForTest();
        await scope.Crash(false);
        var merged = Assert.Single(Directory.GetFiles(scope.JournalDirectory));
        var bytes = await File.ReadAllBytesAsync(merged, TestContext.Current.CancellationToken);
        scope.RestoreFrom("originals");
        await File.WriteAllBytesAsync(merged, bytes[..4_096], TestContext.Current.CancellationToken);
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(x => x.Add<DeletionData>(), false);
            await scope.WaitForFiler();
            Assert.False(File.Exists(merged));
            data = control.GetCrystal<DeletionData>().Data;
            Assert.Equal((1 + i, length), (data.Value, data.Text?.Length));
            data.Value++;
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedJournalFileOfTheFirstProcessIsDeletedAsSoonAsItCanBeRead(bool hasBackup)
    {// It is the only file, so the journal begins again.
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var control = await scope.Start(x => x.Add<DeletionData>(), false);
        control.GetCrystal<DeletionData>().Data.Text = new('a', 6_000);
        await scope.Crash();
        var book = Assert.Single(Directory.GetFiles(scope.JournalDirectory));
        var bytes = await File.ReadAllBytesAsync(book, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(book, bytes[..4_096], TestContext.Current.CancellationToken);
        if (hasBackup)
        {
            File.Delete(Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(book)));
        }

        using (new FileStream(book, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<DeletionData>(), false));
        }

        Assert.True(File.Exists(book));
        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        var data = scope.Control.GetCrystal<DeletionData>().Data;
        Assert.Null(data.Text);
        data.Value = 1;
        await scope.Crash();
        Assert.False(File.Exists(book));
        control = await scope.Start(x => x.Add<DeletionData>());
        Assert.Equal((1, null), (control.GetCrystal<DeletionData>().Data.Value, control.GetCrystal<DeletionData>().Data.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteBackupIsWrittenAgain(bool isEmpty)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasBackup = true, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        var backup = scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData))[^1];
        var bytes = File.ReadAllBytes(backup);
        File.WriteAllBytes(backup, isEmpty ? [] : bytes[..(bytes.Length / 2)]);

        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
        await control.Store(TestContext.Current.CancellationToken); // The data has not been changed, but must exist in both locations.
        await scope.Crash();
        Assert.False(File.Exists(backup));
        Assert.All(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)), File.Delete);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Theory]
    [InlineData(StorageMap.FileName, false, true)]
    [InlineData(StorageMap.FileName, false, false)]
    [InlineData("Simple", false, true)]
    [InlineData("Simple", false, false)]
    [InlineData("Simple", true, true)]
    [InlineData("Simple", true, false)]
    public async Task UnfinishedMetadataDoesNotPreventTheCleanup(string name, bool hasJournal, bool isEmpty)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, };
        var control = await scope.Start(Register, false);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        await SetAll(data, 2);
        if (hasJournal)
        {// The snapshots of the metadata are newer than the journal.
            await StoreAll(data);
            await control.StoreJournal();
            data.Value = 1;
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RandomRoot>().Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }
        else
        {
            await control.Store(TestContext.Current.CancellationToken);
        }

        await SetAll(data, 3);
        await StoreAll(data); // Not listed
        await scope.Crash(false);
        Assert.True(scope.GetStorageFiles().Length > NumberOfItems);

        // The process ended while the next snapshot was being written, so the previous ones have not been deleted.
        var snapshots = scope.GetSnapshots(scope.StorageDirectory, name);
        Assert.Equal(2, snapshots.Length);
        Assert.True(Waypoint.TryParse(Path.GetFileName(snapshots[^1]).Split('.')[1], out var waypoint));
        waypoint = new(waypoint.JournalPosition + 100, waypoint.Hash + 1, waypoint.Plane);
        var bytes = File.ReadAllBytes(snapshots[^1]);
        File.WriteAllBytes(Path.Combine(scope.StorageDirectory, $"{name}.{waypoint.ToBase32()}{Path.GetExtension(snapshots[^1])}"), isEmpty ? [] : bytes[..(bytes.Length / 2)]);

        control = await StartAndClean(scope);
        await AssertAll(control, 2);
        AssertFiles(scope, control, NumberOfItems);
    }

    [Fact]
    public async Task FilesOfTheFirstProcessAreDeletedIfItEndedBeforeTheJournalWasSaved()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register, false);
        await StoreAll(await Create(control));
        await scope.Crash(false);
        Assert.Equal(NumberOfItems, scope.GetStorageFiles().Length);
        Assert.Empty(Directory.GetFiles(scope.JournalDirectory));

        control = await StartAndClean(scope);
        Assert.Empty(control.GetCrystal<RandomRoot>().Data.Items);
        AssertFiles(scope, control, 0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FileIsNotListedBeforeItIsUsed(bool hasJournal, bool isIndexSaved)
    {// The process ends after a storage file has been written, but before its location is recorded.
        EndingFiler? filer = default;
        await using var scope = new RecoveryScope { HasJournal = hasJournal, Preparing = x => filer = new(x), };
        var control = await scope.Start(Register, false);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        await SetValue(GetPoint(data, 0), 2);
        filer!.FileWritten = async () =>
        {
            if (isIndexSaved)
            {
                Assert.Equal(CrystalResult.Success, await GetMetadata(control, "storageCrystal").StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            }

            await control.StoreJournal();
        };
        await GetPoint(data, 0).StoreData(StoreMode.StoreOnly);
        Assert.True(filer.IsEnded);
        await scope.Crash(false);
        Assert.Equal(NumberOfItems + 1, scope.GetStorageFiles().Length);

        control = await StartAndClean(scope);
        Assert.Equal(hasJournal ? 2 : 1, (await GetPoint(control.GetCrystal<RandomRoot>().Data, 0).TryGet())?.Value);
        AssertFiles(scope, control, NumberOfItems);
    }

    [Fact]
    public async Task UnlistedFileInTheBackupIsDeleted()
    {// The process ended after the backup had been written, but before the main file was created.
        await using var scope = new RecoveryScope { HasBackup = true, };
        var backupDirectory = Path.Combine(scope.BackupDirectory, "storage");
        var control = await scope.Start(Register, false);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        var files = scope.GetStorageFiles();
        await SetAll(data, 2);
        await StoreAll(data);
        await scope.Crash(false);
        Assert.All(scope.GetStorageFiles().Except(files), File.Delete);
        Assert.Equal(NumberOfItems * 2, scope.GetStorageFiles(backupDirectory).Length);

        control = await StartAndClean(scope);
        await AssertAll(control, 1);
        AssertFiles(scope, control, NumberOfItems);
        Assert.Equal(NumberOfItems, scope.GetStorageFiles(backupDirectory).Length);
    }

    [Theory]
    [InlineData("Delete")] // The crystal does not contain the point any more.
    [InlineData("Add")] // The map contains the point.
    [InlineData("Save")] // The index contains the new file.
    public async Task PointsOfNewerSnapshotsDoNotRemain(string operation)
    {// The process ends after a snapshot has been saved, but before the journal is saved in the background.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register, false);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        ICrystal crystal = control.GetCrystal<RandomRoot>();
        var expected = NumberOfItems;
        if (operation == "Delete")
        {
            await GetPoint(data, 0).DeleteData();
            using (data.Items.LockObject.EnterScope())
            {
                data.Items.IdChain.FindFirst(0)!.Goshujin = default;
            }

            expected--;
        }
        else if (operation == "Add")
        {
            await AddItem(data, NumberOfItems);
            Assert.True(await GetPoint(data, NumberOfItems).StoreData(StoreMode.StoreOnly));
            crystal = GetMetadata(control, "mapCrystal");
            expected++;
        }
        else
        {
            await SetValue(GetPoint(data, 0), 1);
            await SetValue(GetPoint(data, 0), 2);
            Assert.True(await GetPoint(data, 0).StoreData(StoreMode.StoreOnly));
            crystal = GetMetadata(control, "storageCrystal");
        }

        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash(false);

        control = await StartAndClean(scope);
        Assert.Equal(expected, control.GetCrystal<RandomRoot>().Data.Items.Count);
        AssertFiles(scope, control, expected);
    }

    [Fact]
    public async Task CrystalIsSavedWithoutTheJournalIfOnlyTheDataOfItsPointsHasChanged()
    {// The crystal and the metadata refer to the same points, and the new file is not listed yet.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register, false);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);
        await SetAll(data, 2);
        await StoreAll(data);
        data.Value = 2;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<RandomRoot>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.Equal(NumberOfItems * 2, scope.GetStorageFiles().Length);
        Assert.Equal(files, Directory.GetFiles(scope.JournalDirectory));
        await scope.Crash(false);

        control = await StartAndClean(scope);
        Assert.Equal(2, control.GetCrystal<RandomRoot>().Data.Value);
        await AssertAll(control, 1);
        AssertFiles(scope, control, NumberOfItems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesInOneScopeAreRestoredInTheirOrder(bool isSaved)
    {// README: the journal records each property separately, but a file contains all or none of the changes.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Change(1);
        await control.Store(TestContext.Current.CancellationToken);
        await Change(2);
        if (isSaved)
        {
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
        Assert.Equal((2, isSaved ? 2 : 1), (data.First, data.Second));

        async Task Change(int value)
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
            await control.StoreJournal(); // The background task saves the journal at any time.
            dataScope.Data.Second = value;
        }
    }

    [Fact]
    public async Task CommitIsOneRecord()
    {// README: the changes of a commit are restored together.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<KilledRecord.GoshujinClass>());
        var records = control.GetCrystal<KilledRecord.GoshujinClass>().Data;
        var journal = control.Journal!;
        using (var writer = records.TryLock(1, AcquisitionMode.GetOrCreate)!)
        {
            Assert.NotNull(writer.Commit());
            var position = journal.GetCurrentPosition();
            writer.First = 1;
            writer.Second = 2;
            Assert.NotNull(writer.Commit());
            var (nextPosition, data) = await journal.ReadJournalAsync(position);
            Assert.Equal(journal.GetCurrentPosition(), nextPosition);
            Assert.Equal(data.Span.Length, 4 + (data.Span[0] << 16) + (data.Span[1] << 8) + data.Span[2]); // The header contains the length.
            data.Return();
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<KilledRecord.GoshujinClass>());
        var record = control.GetCrystal<KilledRecord.GoshujinClass>().Data.TryGet(1)!;
        Assert.Equal((1, 2), (record.First, record.Second));
    }

    private static void Register(RecoveryScope.Registration registration)
        => registration.Add<RandomRoot>();

    /// <summary>
    /// Starts the next session a long time after the crash, and deletes the unnecessary files as the background task does.
    /// </summary>
    private static async Task<CrystalControl> StartAndClean(RecoveryScope scope)
    {
        scope.AgeFiles();
        var control = await scope.Start(Register, false);
        await control.StoreJournal(); // Deletes the files that have been replaced according to the journal.
        await scope.CleanStorages();
        return control;
    }

    private static async Task<RandomRoot> Create(CrystalControl control)
    {
        var data = control.GetCrystal<RandomRoot>().Data;
        for (var i = 0; i < NumberOfItems; i++)
        {
            await AddItem(data, i);
        }

        return data;
    }

    private static async Task AddItem(RandomRoot data, int id)
    {
        using (data.Items.LockObject.EnterScope())
        {
            data.Items.Add(new(id));
        }

        await SetValue(GetPoint(data, id), 1);
    }

    private static async Task SetAll(RandomRoot data, int value)
    {
        for (var i = 0; i < NumberOfItems; i++)
        {
            await SetValue(GetPoint(data, i), value);
        }
    }

    private static async Task StoreAll(RandomRoot data)
    {
        for (var i = 0; i < NumberOfItems; i++)
        {
            Assert.True(await GetPoint(data, i).StoreData(StoreMode.StoreOnly));
        }
    }

    private static async Task AssertAll(CrystalControl control, int value)
    {
        for (var i = 0; i < NumberOfItems; i++)
        {
            Assert.Equal(value, (await GetPoint(control.GetCrystal<RandomRoot>().Data, i).TryGet())?.Value);
        }
    }

    /// <summary>
    /// Verifies that each file is used by a storage point, and that unnecessary files will also be deleted after the next crash.
    /// </summary>
    private static void AssertFiles(RecoveryScope scope, CrystalControl control, int numberOfPoints)
    {
        var map = control.GetCrystal<RandomRoot>().Storage.StorageMap;
        var files = (uint[])typeof(StorageMap).GetMethod("GetReferencedFiles", PrivateFlags)!.Invoke(map, [null])!;
        Assert.Equal(numberOfPoints, files.Length);
        Assert.Equal(numberOfPoints, scope.GetStorageFiles().Length);
        Assert.All(files, x => Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, (x >> 24).ToString("x2"), (x & 0xFF_FFFF).ToString("x6")))));
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
    }

    private static ICrystal GetMetadata(CrystalControl control, string name)
    {
        var storage = control.GetCrystal<RandomRoot>().Storage;
        return (ICrystal)storage.GetType().GetField(name, PrivateFlags)!.GetValue(storage)!;
    }

    /// <summary>
    /// A local filer that calls a function when a storage file has been written, and does not change any files afterwards.
    /// </summary>
    private sealed class EndingFiler : LocalFiler
    {
        public EndingFiler(CrystalControl control)
            : base(control.Root)
        {
            typeof(CrystalControl).GetField("localFiler", PrivateFlags)!.SetValue(control, this);
        }

        public Func<Task>? FileWritten { get; set; }

        public bool IsEnded { get; private set; }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type is FilerWork.WorkType.Read or FilerWork.WorkType.List)
            {
                await base.ProcessJobAsync(work, cancellationToken);
                return;
            }
            else if (this.IsEnded)
            {
                typeof(FilerWork).GetMethod("ReturnWriteData", PrivateFlags)!.Invoke(work, null);
                typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.Success); // Nobody can notice it.
                return;
            }

            await base.ProcessJobAsync(work, cancellationToken);
            if (this.FileWritten is { } action && Path.GetFileName(work.Path).Length == 6)
            {
                this.FileWritten = default;
                await action();
                this.IsEnded = true;
            }
        }
    }
}
