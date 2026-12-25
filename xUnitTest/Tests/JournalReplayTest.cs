// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
using CrystalData;
using CrystalData.Journal;
using Tinyhand;
using Tinyhand.IO;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class ReplayText
{
    [Key(0)]
    public partial string Text { get; set; } = string.Empty;

    [Key(1)]
    public string Unrecorded { get; set; } = string.Empty; // The changes are not recorded in the journal.
}

[TinyhandObject(Structural = true)]
public partial class ReplayRoot
{
    [Key(0, PropertyName = "Text", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReplayText> text = new();
}

/// <summary>
/// Records its changes by itself.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class ReplayCounter : ITinyhandCustomJournal
{
    [Key(0)]
    public int Count { get; set; }

    public void Add(int value)
    {
        this.Count += value;
        if (((IStructuralObject)this).TryGetJournalWriter(out var root, out var writer))
        {
            writer.Write(JournalRecordType.AddCustom);
            writer.Write(value);
            root.AddJournalAndDispose(ref writer);
        }
    }

    bool ITinyhandCustomJournal.ReadCustomRecord(ref TinyhandReader reader)
    {
        if (!reader.TryReadJournalRecord(out JournalRecordType record) || record != JournalRecordType.AddCustom)
        {
            return false;
        }

        this.Add(reader.ReadInt32());
        return true;
    }
}

/// <summary>
/// Records its changes in a format of its own, which starts with the same byte as the marks of missing changes.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class ReplayCustomFormat : ITinyhandCustomJournal
{
    [Key(0)]
    public int Value { get; set; }

    public void Set(int value)
    {
        this.Value = value;
        if (((IStructuralObject)this).TryGetJournalWriter(out var root, out var writer))
        {
            writer.WriteRawUInt8((byte)JournalRecordType.Invalid);
            writer.Write(value);
            root.AddJournalAndDispose(ref writer);
        }
    }

    bool ITinyhandCustomJournal.ReadCustomRecord(ref TinyhandReader reader)
    {
        if (!reader.TryReadJournalRecord(out var record) || record != JournalRecordType.Invalid)
        {
            return false;
        }

        this.Value = reader.ReadInt32();
        return true;
    }
}

[TinyhandObject(Structural = true)]
public partial class ReplayCounterOwner
{
    [Key(0)]
    public ReplayCounter Counter { get; set; } = new();
}

[TinyhandObject(Structural = true)]
public partial class ReplayCounterRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReplayCounterOwner> point = new();
}

/// <summary>
/// Verifies the replay of the journal: invalid, large, and lost records.
/// </summary>
public class JournalReplayTest
{
    [Fact]
    public async Task InvalidRecordsDoNotPreventTheReplay()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        data.First = 1;
        await Set(point, 1, 0);
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2;
        await Set(point, 2, 0);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(await control.TestAllJournals());

        var journal = control.Journal!;
        journal.GetWriter(JournalType.Record, out var writer); // No contents
        journal.Add(ref writer);
        AddRecord(data, JournalRecordType.AddItem); // Not a collection
        AddRecord((await point.TryGet())!, JournalRecordType.Value); // No value
        AddRecord((await point.TryGet())!, JournalRecordType.Key); // No key
        data.Second = 3;
        await Set(point, 2, 3);

        await scope.Crash();
        control = await scope.Start(Register);
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((2, 3), (data.First, data.Second));
        var restored = (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!;
        Assert.Equal((2, 3), (restored.First, restored.Second));

        // The records between the snapshots are invalid.
        await control.Store(TestContext.Current.CancellationToken);
        Assert.False(await control.TestAllJournals());

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryPoints>();
        }

        static void AddRecord(object data, JournalRecordType record)
        {
            var root = ((IStructuralObject)data).StructuralRoot!;
            Assert.True(root.TryGetJournalWriter(JournalType.Record, out var writer));
            writer.Write(record);
            root.AddJournalAndDispose(ref writer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesMadeByTheReplayAreNotRecorded(bool isPoint)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, StorageHistoryFiles = 2, };
        var control = await scope.Start(Register);
        await Add(1);
        await control.Store(TestContext.Current.CancellationToken);
        await Add(2);
        await Add(3);
        var position = control.Journal!.GetCurrentPosition();
        for (var i = 0; i < 2; i++)
        {// The records are replayed again, since the restored data was not saved.
            await scope.Crash();
            control = await scope.Start(Register);
            Assert.Equal(6, await GetCount());
            Assert.Equal(position, control.Journal!.GetCurrentPosition());
        }

        await control.Store(TestContext.Current.CancellationToken);
        position = control.Journal!.GetCurrentPosition();
        Assert.True(await control.TestAllJournals());
        Assert.Equal(position, control.Journal!.GetCurrentPosition());

        async Task Add(int value)
        {
            if (isPoint)
            {
                using var dataScope = await control.GetCrystal<ReplayCounterRoot>().Data.Point.TryLock();
                Assert.True(dataScope.IsValid);
                dataScope.Data.Counter.Add(value);
            }
            else
            {
                control.GetCrystal<ReplayCounter>().Data.Add(value);
            }
        }

        async Task<int> GetCount()
            => isPoint ? (await control.GetCrystal<ReplayCounterRoot>().Data.Point.TryGet())!.Counter.Count : control.GetCrystal<ReplayCounter>().Data.Count;

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<ReplayCounter>();
            registration.Add<ReplayCounterRoot>();
        }
    }

    [Fact]
    public async Task CustomRecordsAreNotMistakenForMissingChanges()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<ReplayCustomFormat>());
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<ReplayCustomFormat>().Data.Set(1_000_000);
        control.GetCrystal<ReplayCustomFormat>().Data.Set(2_000_000);
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReplayCustomFormat>());
        Assert.Equal(2_000_000, control.GetCrystal<ReplayCustomFormat>().Data.Value);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, null)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task CustomRecordsAreAppliedOnceIfTheLatestSnapshotIsDamaged(bool isRoot, bool isClean, bool? isMissing)
    {// The older snapshot is restored with the journal, which is read file by file. A later file can be missing or damaged.
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, HasStorage = false, JournalFileLength = 1, };
        var control = await scope.Start(Register, false);
        Add(1);
        await control.Store(TestContext.Current.CancellationToken);
        Add(10);
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory).ToHashSet();
        Add(100);
        await control.StoreJournal();
        files.UnionWith(Directory.GetFiles(scope.JournalDirectory));
        Add(1_000);
        await control.StoreJournal();
        var lostFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory), x => !files.Contains(x));
        Add(10_000);
        if (isClean)
        {// The snapshots of the shutdown are deleted, so the two latest ones that remain precede the last changes.
            var snapshots = Directory.GetFiles(scope.DataDirectory).ToDictionary(x => x, File.ReadAllBytes);
            await scope.Stop();
            foreach (var x in Directory.GetFiles(scope.DataDirectory))
            {
                File.Delete(x);
            }

            foreach (var x in snapshots)
            {
                await File.WriteAllBytesAsync(x.Key, x.Value, TestContext.Current.CancellationToken);
            }
        }
        else
        {
            await scope.Crash();
        }

        foreach (var x in (string[])[nameof(ReplayCounter), nameof(ReplayCounterOwner),])
        {
            await File.WriteAllTextAsync(scope.GetSnapshots(scope.DataDirectory, x)[^1], "Damaged", TestContext.Current.CancellationToken);
        }

        if (isMissing == true)
        {
            File.Delete(lostFile);
        }
        else if (isMissing == false)
        {
            await File.WriteAllBytesAsync(lostFile, new byte[new FileInfo(lostFile).Length], TestContext.Current.CancellationToken);
        }

        control = await scope.Start(Register);
        var expected = isMissing is null ? 11_111 : 111;
        Assert.Equal(expected, GetCount());

        // New changes can be restored after the data has been saved.
        await control.Store(TestContext.Current.CancellationToken);
        Add(5);
        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal(expected + 5, GetCount());

        ReplayCounter GetCounter()
            => isRoot ? control.GetCrystal<ReplayCounter>().Data : control.GetCrystal<ReplayCounterOwner>().Data.Counter;

        int GetCount()
            => GetCounter().Count;

        void Add(int value)
        {
            control.GetCrystal<ReplayCounter>().Data.Add(value);
            control.GetCrystal<ReplayCounterOwner>().Data.Counter.Add(value);
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<ReplayCounter>();
            registration.Add<ReplayCounterOwner>();
        }
    }

    [Theory]
    [InlineData(false, SaveFormat.Utf8)]
    [InlineData(false, SaveFormat.Binary)]
    [InlineData(true, SaveFormat.Utf8)]
    public async Task UnrecordedChangesAreDetected(bool isPoint, SaveFormat format)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 3, StorageHistoryFiles = 3, SaveFormat = format, };
        var control = await scope.Start(Register);
        ReplayText data;
        if (isPoint)
        {
            using var dataScope = await control.GetCrystal<ReplayRoot>().Data.Text.TryLock();
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
        }
        else
        {
            data = control.GetCrystal<ReplayText>().Data;
        }

        for (var i = 0; i < 3; i++)
        {
            data.Text = i.ToString();
            await control.Store(TestContext.Current.CancellationToken);
        }

        Assert.True(await control.TestAllJournals());
        data.Unrecorded = "a";
        data.Text = "b";
        await control.Store(TestContext.Current.CancellationToken);
        Assert.False(await control.TestAllJournals());
        Assert.Equal(("a", "b"), (data.Unrecorded, data.Text)); // The test does not change the data.

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<ReplayText>();
            registration.Add<ReplayRoot>();
        }
    }

    [Fact]
    public async Task DataIsKeptWhenTheFormatIsChanged()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 4, HasStorage = false, };
        SaveFormat[] formats = [SaveFormat.Utf8, SaveFormat.Binary, SaveFormat.Binary, SaveFormat.Utf8,];
        for (var i = 0; i < formats.Length; i++)
        {
            scope.SaveFormat = formats[i];
            var control = await scope.Start(x => x.Add<RecoveryData>());
            var data = control.GetCrystal<RecoveryData>().Data;
            Assert.Equal((i, i), (data.First, data.Second));
            data.First++;
            await control.Store(TestContext.Current.CancellationToken);
            Assert.True(await control.TestAllJournals());
            data.Second++;
            if (i % 2 == 0)
            {
                await scope.Crash();
            }
            else
            {
                await scope.Stop();
            }
        }
    }

    [Fact]
    public async Task DamagedSnapshotIsDetectedByTheTest()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        Assert.True(await control.TestAllJournals());
        Assert.True(await control.GetCrystal<RecoveryData>().TestJournal());
        await File.WriteAllTextAsync(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[0], "Damaged", TestContext.Current.CancellationToken);
        Assert.False(await control.TestAllJournals());
    }

    [Fact]
    public async Task RecordThatIsTooLargeIsNotAdded()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var journal = control.Journal!;
        var position = journal.GetCurrentPosition();
        Assert.Equal(0ul, Add(journal.MaxRecordLength - 3)); // The header has 4 bytes.
        Assert.Equal(position, journal.GetCurrentPosition());
        Assert.Equal(position + (ulong)journal.MaxRecordLength, Add(journal.MaxRecordLength - 4));

        ulong Add(int length)
        {
            journal.GetWriter(JournalType.Waypoint, out var writer);
            writer.WriteRaw(new byte[length]);
            return journal.Add(ref writer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeDataIsRecoveredOnceItIsSaved(bool isSaved)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        var text = new string('a', control.Journal!.MaxRecordLength);
        control.GetCrystal<ReplayText>().Data.Text = text; // The record exceeds the limit.
        using (var dataScope = await control.GetCrystal<ReplayRoot>().Data.Text.TryLock(factory: _ => new() { Text = text, }))
        {
            Assert.True(dataScope.IsValid);
        }

        if (isSaved)
        {
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Crash();
        control = await scope.Start(Register);
        AssertText(control.GetCrystal<ReplayText>().Data.Text);
        AssertText((await control.GetCrystal<ReplayRoot>().Data.Text.TryGet())?.Text ?? string.Empty);

        // Subsequent changes are recorded.
        control.GetCrystal<ReplayText>().Data.Text = "b";
        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal("b", control.GetCrystal<ReplayText>().Data.Text);

        void AssertText(string actual)
        {
            if (isSaved || actual.Length > 0)
            {// The background task saves large changes immediately, so they may also have been saved in the other case.
                Assert.Equal(text, actual);
            }
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<ReplayText>();
            registration.Add<ReplayRoot>();
        }
    }

    [Fact]
    public async Task RecordsLargerThanTheBufferAreRecovered()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<ReplayText>());
        var journal = control.Journal!;
        var data = control.GetCrystal<ReplayText>().Data;
        var start = journal.GetCurrentPosition();
        for (var i = 0; journal.GetCurrentPosition() - start < 3 * SimpleJournal.RecordBufferLength; i++)
        {
            data.Text = new string((char)('a' + (i % 26)), 10_000 + i);
        }

        // The records are read from the buffer, the memory, and the files.
        var text = data.Text;
        await AssertRecords();
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReplayText>());
        journal = control.Journal!;
        Assert.Equal(text, control.GetCrystal<ReplayText>().Data.Text);
        await AssertRecords();
        var end = journal.GetCurrentPosition();
        Assert.Equal(0ul, (await journal.ReadJournalAsync(end)).NextPosition); // No records

        async Task AssertRecords()
        {
            var length = 0;
            for (var position = start; position < journal.GetCurrentPosition();)
            {
                var result = await journal.ReadJournalAsync(position);
                Assert.True(result.NextPosition > position);
                Assert.Equal((int)(result.NextPosition - position), result.Data.Length);
                length += result.Data.Length;
                position = result.NextPosition;
                result.Data.Return();
            }

            Assert.True(length > 3 * SimpleJournal.RecordBufferLength);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataIsKeptWhenTheJournalIsLost(bool isCrashed)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        for (var i = 1; i <= 3; i++)
        {
            points.Value = i;
            await Set(points.PointA, i, i);
            await control.Store(TestContext.Current.CancellationToken);
        }

        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        Directory.Delete(scope.JournalDirectory, true);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        await AssertData(3, 3);

        // The changes are recorded in the new journal.
        points.Value = 4;
        await Set(points.PointA, 4, 3);
        await Set(points.PointB, 5, 5);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        await AssertData(4, 4);
        Assert.Equal(5, (await points.PointB.TryGet())!.First);
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        await AssertData(4, 4);
        Assert.Equal(5, (await points.PointB.TryGet())!.First);

        async Task AssertData(int value, int first)
        {
            Assert.Equal(value, points.Value);
            var data = (await points.PointA.TryGet())!;
            Assert.Equal((first, 3), (data.First, data.Second));
        }
    }

    [Fact]
    public async Task ResetDeletesTheBooks()
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        for (var i = 1; i <= 3; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        data.First = 4; // Not saved
        var journal = control.Journal!;
        journal.ResetJournal(1_000);
        Assert.Equal(1_000ul, journal.GetCurrentPosition());
        Assert.Equal(0ul, journal.GetStartingPosition()); // No books
        Assert.Equal(0ul, (await journal.ReadJournalAsync(1)).NextPosition);
        await scope.WaitForFiler();
        Assert.Empty(Directory.GetFiles(scope.JournalDirectory));
        Assert.Empty(Directory.GetFiles(scope.JournalBackupDirectory));

        data.Second = 5;
        await control.Store(TestContext.Current.CancellationToken);
        data.Second = 6;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((4, 6), (data.First, data.Second));
        Assert.True(control.Journal!.GetStartingPosition() >= 1_000);
    }

    [Fact]
    public async Task BooksAreMergedWhenThereAreMany()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        for (var i = 1; i <= 99; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        Assert.Equal(99, Directory.GetFiles(scope.JournalDirectory).Length);
        data.First = 100;
        await control.StoreJournal();
        await scope.WaitForFiler(); // The merged books are deleted in the background.
        Assert.Single(Directory.GetFiles(scope.JournalDirectory));
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(100, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedStorageFileIsRecovered(bool hasBackup)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var storage = control.GetCrystal<RecoveryData>().Storage;
        ulong fileId = 0;
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, Create(1, 2, 3)));
        Assert.NotEqual(0ul, fileId);
        var file = fileId;
        Assert.Equal(CrystalResult.Started, storage.PutAndForget(ref fileId, Create(4, 5, 6, 7)));
        Assert.Equal(file, fileId); // The same file
        await AssertFile(CrystalResult.Success, 4, 5, 6, 7);
        Assert.Equal(4, storage.StorageUsage);

        ulong deleted = 0;
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref deleted, Create(1)));
        var deletedFile = deleted;
        Assert.Equal(5, storage.StorageUsage);
        Assert.Equal(CrystalResult.Started, storage.DeleteAndForget(ref deleted));
        Assert.Equal(0ul, deleted);
        Assert.Equal(CrystalResult.NotFound, storage.DeleteAndForget(ref deleted));
        Assert.Equal(CrystalResult.NotFound, storage.DeleteAndForget(ref deletedFile));
        Assert.Equal(0ul, deletedFile);

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        storage = control.GetCrystal<RecoveryData>().Storage;
        Assert.Equal(4, storage.StorageUsage);
        await AssertFile(CrystalResult.Success, 4, 5, 6, 7);
        Assert.Equal(CrystalResult.Success, await storage.DeleteAsync(ref fileId));
        Assert.Equal(0ul, fileId);
        Assert.Equal(CrystalResult.NotFound, await storage.DeleteAsync(ref fileId));
        fileId = file;
        await AssertFile(CrystalResult.NotFound);
        Assert.Equal(0ul, fileId);
        fileId = file;
        Assert.Equal(CrystalResult.NotFound, await storage.DeleteAsync(ref fileId));
        Assert.Equal(0, storage.StorageUsage);
        await scope.WaitForFiler();
        Assert.Empty(scope.GetStorageFiles());

        async Task AssertFile(CrystalResult expected, params byte[] data)
        {
            var result = await storage.GetAsync(ref fileId);
            Assert.Equal(expected, result.Result);
            Assert.Equal(data, result.Data.Span.ToArray());
            result.Return();
        }

        static BytePool.RentedReadOnlyMemory Create(params byte[] data)
            => BytePool.RentedReadOnlyMemory.CreateFrom(data);
    }

    private static async Task Set(StoragePoint<RecoveryData> point, int first, int second)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = first;
        dataScope.Data.Second = second;
    }
}
