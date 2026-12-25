// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Journal;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

public class SimpleJournalTest
{
    private const int DefaultCompleteBookLength = 1024 * 1024 * 16;

    [Fact]
    public async Task MissingBookKeepsPositionAfterFollowingBooks()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            var bookEnds = new ulong[4];
            for (var i = 0; i < bookEnds.Length; i++)
            {// Books with different lengths: 40, 80, 120, 160 bytes.
                AddWaypoints(journal, 10 * (i + 1));
                Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
                bookEnds[i] = journal.GetCurrentPosition();
            }

            await control.StoreAndRip(TestContext.Current.CancellationToken);
            var files = GetBookFiles(directory);
            Assert.Equal(bookEnds.Length, files.Length);
            File.Delete(files[1]); // Gap between the first and the third book.

            control = await Start(directory, DefaultCompleteBookLength);
            journal = control.Journal!;
            Assert.Equal(bookEnds[^1], journal.GetCurrentPosition());
            await AssertReadable(journal, bookEnds[1], bookEnds[^1]);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task MergedBooksStayContiguousAcrossRestart()
    {
        const int completeBookLength = 1_000;
        const int numberOfBooks = 40;
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, completeBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            for (var i = 0; i < numberOfBooks; i++)
            {// Books of 40 and 120 bytes, so that merged ranges are not multiples of one book length.
                AddWaypoints(journal, i % 2 == 0 ? 10 : 30);
                Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            }

            var end = journal.GetCurrentPosition();
            Assert.Equal((ulong)(numberOfBooks / 2 * 160), end - start);
            await AssertReadable(journal, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            var files = GetBookFiles(directory);
            Assert.InRange(files.Length, 1, numberOfBooks - 1); // Books were merged.
            Assert.Equal((long)(end - start), files.Sum(x => new FileInfo(x).Length)); // No unused merged book is left.

            control = await Start(directory, completeBookLength);
            journal = control.Journal!;
            Assert.Equal(end, journal.GetCurrentPosition());
            await AssertReadable(journal, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CorruptedBookIsNotRead()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            AddWaypoints(journal, 10);
            Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            var file = Assert.Single(GetBookFiles(directory));
            var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
            bytes[1] ^= 0xFF; // Same length, different content.
            await File.WriteAllBytesAsync(file, bytes, TestContext.Current.CancellationToken);

            control = await Start(directory, DefaultCompleteBookLength);
            var result = await control.Journal!.ReadJournalAsync(start);
            using var data = result.Data;
            Assert.Equal(0ul, result.NextPosition);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task MergeSkipsBookThatCannotBeMerged()
    {
        const int completeBookLength = 1_000;
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, completeBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            for (var i = 0; i < 22; i++)
            {// Two books of 600 bytes (which cannot be merged together), then books of 40 bytes.
                AddWaypoints(journal, i < 2 ? 150 : 10);
                Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            }

            var end = journal.GetCurrentPosition();
            await AssertReadable(journal, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            var files = GetBookFiles(directory);
            Assert.InRange(files.Length, 1, 10); // The books after the first one are merged (22 books if not).
            Assert.Equal((long)(end - start), files.Sum(x => new FileInfo(x).Length));

            control = await Start(directory, completeBookLength);
            Assert.Equal(end, control.Journal!.GetCurrentPosition());
            await AssertReadable(control.Journal!, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LengthOfALargeRecordIsWritten()
    {
        const int length = 100_000; // 0x0186A0
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            typeof(SimpleJournalConfiguration).GetProperty(nameof(SimpleJournalConfiguration.MaxRecordLength))!.SetValue(control.JournalConfiguration, SimpleJournal.RecordBufferLength);
            var start = journal.GetCurrentPosition();
            journal.GetWriter(JournalType.Record, out var writer);
            writer.WriteRaw(new byte[length]);
            Assert.Equal(start + 4 + length, journal.Add(ref writer));
            var result = await journal.ReadJournalAsync(start);
            using var data = result.Data;
            Assert.Equal([0x01, 0x86, 0xA0, (byte)JournalType.Record, 0], data.Span[..5].ToArray());
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task OtherFilesInTheDirectoryAreIgnored()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var start = control.Journal!.GetCurrentPosition();
            AddWaypoints(control.Journal, 10);
            var end = control.Journal.GetCurrentPosition();
            await control.StoreAndRip(TestContext.Current.CancellationToken);
            var book = Assert.Single(GetBookFiles(directory));
            (string Name, int Length)[] others =
            [
                ("notes.txt", 4),
                ("notes.complete", 4),
                (new string('-', Path.GetFileNameWithoutExtension(book).Length) + ".complete", 4), // Invalid characters
                (GetName(0), 4), // Positions start at 1.
                (GetName(ulong.MaxValue), 4), // The file would end after the last position.
                (GetName(end), 0), // The process ended when the file was created.
                (GetName(start), 0),
            ];
            Array.ForEach(others, x => File.WriteAllBytes(GetPath(x.Name), new byte[x.Length]));

            control = await Start(directory, DefaultCompleteBookLength);
            Assert.Equal((start, end), (control.Journal!.GetStartingPosition(), control.Journal.GetCurrentPosition()));
            await AssertReadable(control.Journal, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
            Assert.All(others.Where(x => x.Length > 0), x => Assert.Equal(x.Length, new FileInfo(GetPath(x.Name)).Length));
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }

        string GetPath(string name)
            => Path.Combine(directory, "journal", name);

        static string GetName(ulong position)
        {
            var title = new byte[20];
            BinaryPrimitives.WriteUInt64BigEndian(title, position);
            return Base32Sort.Default.FromBytesToString(title) + SimpleJournal.CompleteSuffix;
        }
    }

    [Fact]
    public async Task FilesOfThePreviousSessionAreMergedAtTheStart()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var start = control.Journal!.GetCurrentPosition();
            for (var i = 0; i < 4; i++)
            {// 300 bytes
                AddWaypoints(control.Journal, 75);
                await control.StoreJournal();
            }

            var end = control.Journal.GetCurrentPosition();
            await control.StoreAndRip(TestContext.Current.CancellationToken);
            Assert.Equal(4, GetBookFiles(directory).Length);

            control = await Start(directory, 1_000);
            await control.ResolveFiler(new LocalDirectoryConfiguration(directory)).RawFiler.FlushAsync(false); // The original files are deleted in the background.
            Assert.Equal([900, 300], GetBookFiles(directory).Select(x => new FileInfo(x).Length));
            Assert.Equal([SimpleJournal.CompleteSuffix, SimpleJournal.IncompleteSuffix], GetBookFiles(directory).Select(x => Path.GetExtension(x))); // The first file is not merged again.
            Assert.Equal((start, end), (control.Journal!.GetStartingPosition(), control.Journal.GetCurrentPosition()));
            await AssertReadable(control.Journal, start, end);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(new int[] { 400, 400, 400, 40, 40, 40, }, new long[] { 800, 400, 40, 40, 40, })]
    [InlineData(new int[] { 600, 300, 200, }, new long[] { 900, 200, })]
    public async Task FilesAreMergedWhenTheTotalSizeExceedsTheLimit(int[] lengths, long[] expected)
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, 1_000);
            foreach (var x in lengths)
            {
                AddWaypoints(control.Journal!, x / 4);
                Assert.Equal(CrystalResult.Success, await control.Journal!.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            }

            // The first two files were merged. The size of the others is less than the limit.
            await control.ResolveFiler(new LocalDirectoryConfiguration(directory)).RawFiler.FlushAsync(false);
            Assert.Equal(expected, GetBookFiles(directory).Select(x => new FileInfo(x).Length));
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task RecordsAreSavedWhenTheJournalIsTerminated()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            AddWaypoints(control.Journal!, 10);
            await control.Journal!.Terminate();
            Assert.Equal(40, new FileInfo(Assert.Single(GetBookFiles(directory))).Length);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task MemoryOfRecordsIsReleasedAfterTheyHaveBeenRead()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            typeof(SimpleJournalConfiguration).GetProperty(nameof(SimpleJournalConfiguration.MaxMemoryCapacity))!.SetValue(control.JournalConfiguration, 0);
            var start = journal.GetCurrentPosition();
            AddWaypoints(journal, 10);
            for (var i = 0; i < 2; i++)
            {
                await AssertReadable(journal, start, journal.GetCurrentPosition());
                Assert.Equal(40, GetMemoryUsage()); // The records are written, or read again.
                await control.StoreJournal();
                Assert.Equal(0, GetMemoryUsage());
            }

            await control.StoreAndRip(TestContext.Current.CancellationToken);

            int GetMemoryUsage()
                => (int)typeof(SimpleJournal).GetField("memoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(journal)!;
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task RecordsAddedDuringASaveAreSavedLater()
    {// They can refer to storage files that have not been written yet.
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            AddWaypoints(journal, 1);
            await AssertReadable(journal, 1, journal.GetCurrentPosition()); // Reading moves the records from the buffer to a book.
            var position = journal.GetCurrentPosition();
            AddWaypoints(journal, 2);
            await AssertReadable(journal, position, journal.GetCurrentPosition());
            var store = typeof(SimpleJournal).GetMethod("StoreBooks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(CrystalResult.Success, await (Task<CrystalResult>)store.Invoke(journal, [false, position, TestContext.Current.CancellationToken])!);
            Assert.Equal(4, new FileInfo(Assert.Single(GetBookFiles(directory))).Length);
            await control.StoreJournal();
            Assert.Equal([4, 8], GetBookFiles(directory).Select(x => new FileInfo(x).Length));
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LaterFilesAreNotWrittenBeforeAFileThatCannotBeWritten()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        string? firstPath = default;
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => y.Path.Contains("journal", StringComparison.Ordinal) && (firstPath ??= y.Path) == y.Path);
        var control = await scope.Start(x => x.Add<RecoveryData>());
        filer!.Continue(ControlledFiler.WriteMode.Reject);
        for (var i = 1; i <= 3; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.StoreJournal();
            Assert.Empty(Directory.GetFiles(scope.JournalDirectory)); // The changes in a file cannot be applied without the ones before it.
        }

        filer.Continue(ControlledFiler.WriteMode.Write);
        await scope.Crash();
        Assert.Equal(3, Directory.GetFiles(scope.JournalDirectory).Length);
        scope.Preparing = null;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(3, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Fact]
    public async Task BufferIsSavedWhenItIsFull()
    {
        const int count = (SimpleJournal.RecordBufferLength / 4) + 10; // The records exceed the size of the buffer.
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            for (var i = 1; i <= count; i++)
            {
                if (journal.AddWaypoint() != start + (4 * (ulong)i))
                {
                    Assert.Fail($"The position of the waypoint {i} is wrong.");
                }
            }

            var end = journal.GetCurrentPosition();
            await control.StoreJournal();
            Assert.Equal([SimpleJournal.RecordBufferLength, 40], GetBookFiles(directory).Select(x => new FileInfo(x).Length));
            var result = await journal.ReadJournalAsync(start);
            using var data = result.Data;
            Assert.Equal(end, result.NextPosition);
            Assert.Equal(count * 4, data.Length);
            for (var i = 0; i < data.Length; i += 4)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(data.Span[i..]) != (uint)JournalType.Waypoint)
                {
                    Assert.Fail($"The record at {i} is wrong.");
                }
            }

            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task RecordsAreSavedInTheBackgroundAfterAnException()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength, 10);
            var filer = FailingFiler.Replace(control);
            control.Journal!.AddWaypoint();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (filer.IsFailing)
            {
                await Task.Delay(5, timeout.Token);
            }

            while (GetBookFiles(directory).Length == 0)
            {
                await Task.Delay(5, timeout.Token);
            }

            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task ReadIsLimitedToTheSizeOfAFile()
    {
        const int completeBookLength = 1_000;
        const int bookLength = 600;
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, completeBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            for (var i = 0; i < 5; i++)
            {// The last file is larger than the limit.
                AddWaypoints(journal, (i < 4 ? bookLength : completeBookLength * 2) / 4);
                Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            }

            var end = journal.GetCurrentPosition();
            var lengths = new List<int>();
            for (var position = start; position != end;)
            {
                var result = await journal.ReadJournalAsync(position);
                using var data = result.Data;
                Assert.Equal((int)(result.NextPosition - position), data.Memory.Length);
                lengths.Add(data.Memory.Length);
                position = result.NextPosition;
            }

            Assert.Equal([bookLength, bookLength, bookLength, bookLength, completeBookLength * 2], lengths);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task RecordsAreWrittenWhileAnotherOneIsBeingWritten()
    {// E.g. a storage point is moved to the storage while the object that contains it is written to a record.
        var directory = Directory.CreateTempSubdirectory("CrystalData-Journal-").FullName;
        try
        {
            var control = await Start(directory, DefaultCompleteBookLength);
            var journal = control.Journal!;
            var start = journal.GetCurrentPosition();
            for (var i = 0; i < 2; i++)
            {
                AddNestedRecords(journal);
            }

            Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            var result = await journal.ReadJournalAsync(start);
            using var data = result.Data;
            Assert.Equal(journal.GetCurrentPosition(), result.NextPosition);
            byte[] expected = [.. CreateRecord(3, 10_000), .. CreateRecord(2, 1_500), .. CreateRecord(1, 3_000), .. CreateRecord(4, 10),];
            Assert.Equal([.. expected, .. expected], data.Span.ToArray());
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }

        static void AddNestedRecords(IJournal journal)
        {
            var position = journal.GetCurrentPosition();
            journal.GetWriter(JournalType.Record, out var writer);
            writer.WriteRaw(CreateContent(1, 1_000));
            journal.GetWriter(JournalType.Record, out var writer2);
            writer2.WriteRaw(CreateContent(2, 500));
            writer.WriteRaw(CreateContent(1, 1_000));
            journal.GetWriter(JournalType.Record, out var writer3);
            writer3.WriteRaw(CreateContent(3, 10_000));
            Assert.Equal(CreateContent(5, 100), TinyhandSerializer.Deserialize<byte[]>(TinyhandSerializer.Serialize(CreateContent(5, 100)))); // The serializer uses the same buffers.
            writer2.WriteRaw(CreateContent(2, 1_000));
            Assert.Equal(position + 10_004, journal.Add(ref writer3));
            Assert.Equal(position + 10_004 + 1_504, journal.Add(ref writer2));
            writer.WriteRaw(CreateContent(1, 1_000));
            Assert.Equal(position + 10_004 + 1_504 + 3_004, journal.Add(ref writer));
            journal.GetWriter(JournalType.Record, out writer);
            writer.WriteRaw(CreateContent(4, 10));
            Assert.Equal(position + 10_004 + 1_504 + 3_004 + 14, journal.Add(ref writer));
        }

        static byte[] CreateRecord(byte value, int length)
            => [(byte)(length >> 16), (byte)(length >> 8), (byte)length, (byte)JournalType.Record, .. CreateContent(value, length)];

        static byte[] CreateContent(byte value, int length)
        {
            var content = new byte[length];
            Array.Fill(content, value);
            return content;
        }
    }

    private static void AddWaypoints(IJournal journal, int count)
    {
        for (var i = 0; i < count; i++)
        {
            journal.AddWaypoint();
        }
    }

    private static async Task AssertReadable(IJournal journal, ulong start, ulong end)
    {
        var position = start;
        while (position != end)
        {
            var result = await journal.ReadJournalAsync(position);
            using var data = result.Data;
            Assert.InRange(result.NextPosition, position + 1, end);
            Assert.Equal((int)(result.NextPosition - position), data.Memory.Length);
            position = result.NextPosition;
        }
    }

    private static string[] GetBookFiles(string directory)
        => Directory.GetFiles(Path.Combine(directory, "journal")).Order(StringComparer.Ordinal).ToArray();

    private static async Task<CrystalControl> Start(string directory, int completeBookLength, int saveInterval = int.MaxValue)
    {
        var product = new CrystalUnit.Builder().ConfigureCrystal(context =>
        {
            context.SetCrystalOptions(new CrystalOptions { DataDirectory = directory, });
            context.SetJournal(new TestJournalConfiguration(Path.Combine(directory, "journal"), completeBookLength, saveInterval));
        }).Build();
        var control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        return control;
    }

    private sealed record TestJournalConfiguration : SimpleJournalConfiguration
    {
        public TestJournalConfiguration(string directory, int completeBookLength, int saveInterval)
            : base(new LocalDirectoryConfiguration(directory))
        {
            this.CompleteBookLength = completeBookLength;
            this.SaveIntervalInMilliseconds = saveInterval; // Not limited to the minimum
        }
    }

    /// <summary>
    /// Throws an exception instead of returning the result of the first write.
    /// </summary>
    public class FailingFiler : DispatchProxy
    {
        private IFiler filer = default!;

        public bool IsFailing { get; private set; } = true;

        public static FailingFiler Replace(CrystalControl control)
        {
            var field = typeof(SimpleJournal).GetField("rawFiler", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var proxy = Create<IFiler, FailingFiler>();
            var failingFiler = (FailingFiler)proxy;
            failingFiler.filer = (IFiler)field.GetValue(control.Journal)!;
            field.SetValue(control.Journal, proxy);
            return failingFiler;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (this.IsFailing && targetMethod!.Name == nameof(IFiler.WriteAsync))
            {
                this.IsFailing = false;
                throw new InvalidOperationException("Test");
            }

            return targetMethod!.Invoke(this.filer, args);
        }
    }
}
