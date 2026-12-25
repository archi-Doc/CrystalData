// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Journal;
using CrystalData.Storage;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the value types and helpers of the public API.
/// </summary>
public class ValueTypeTest
{
    [Fact]
    public void WaypointsAreOrderedByEveryField()
    {
        Waypoint[] ordered = [new(ulong.MaxValue, 0, 0), new(1, 2, 3), new(1, 2, 4), new(1, 3, 0), new(2, 0, 0),]; // The position is circular.
        for (var i = 0; i < ordered.Length; i++)
        {
            for (var j = 0; j < ordered.Length; j++)
            {
                var (x, y) = (ordered[i], ordered[j]);
                Assert.Equal(i.CompareTo(j), x.CompareTo(y));
                Assert.Equal(i > j, x > y);
                Assert.Equal(i < j, x < y);
                Assert.Equal(i == j, x.Equals(ref y));
            }
        }

        Assert.Equal(new Waypoint(1, 9, 3), ordered[1].WithHash(9));
        Assert.Contains("1", ordered[1].ToString());
        Assert.False(Waypoint.TryRead(new byte[Waypoint.Length - 1], out _));
    }

    [Fact]
    public void StorageIdsAreOrderedByEveryField()
    {
        StorageId[] ordered = [new(ulong.MaxValue, 0, 0), new(1, 2, 3), new(1, 2, 4), new(1, 3, 0), new(2, 0, 0),]; // The position is circular.
        for (var i = 0; i < ordered.Length; i++)
        {
            for (var j = 0; j < ordered.Length; j++)
            {
                var (x, y) = (ordered[i], ordered[j]);
                Assert.Equal(i.CompareTo(j), x.CompareTo(y));
                Assert.Equal(i > j, x > y);
                Assert.Equal(i < j, x < y);
                Assert.Equal(i == j, x.Equals(ref y));
                Assert.Equal(i == j, x.GetHashCode() == y.GetHashCode());
            }
        }

        Assert.Contains("2", ordered[1].ToString());
        Assert.False(StorageId.TryRead(new byte[StorageId.Length - 1], out _));
        Assert.False(default(StorageId).IsValid);
        Assert.Equal(StorageId.Invalid, new StorageId());
    }

    [Theory]
    [InlineData(0, "0B")]
    [InlineData(999_999, "999K")]
    [InlineData(12_345_678, "12M")]
    [InlineData(1_234_567_890, "1.2G")]
    [InlineData(123_456_789_012, "123G")]
    [InlineData(1_234_567_890_123, "1.2T")]
    [InlineData(12_345_678_901_234, "12T")]
    [InlineData(1_234_567_890_123_456, "1.2P")]
    [InlineData(123_456_789_012_345_678, "123P")]
    [InlineData(1_234_567_890_123_456_789, "1.2E")]
    public void ByteSizeIsFormattedWithAUnit(long size, string expected)
        => Assert.Equal(expected, StorageHelper.FormatByteSize(size));

    [Fact]
    public async Task HelpersAccessTheFileSystem()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Helper-").FullName;
        try
        {
            var root = Path.GetPathRoot(directory)!;
            Assert.Equal("a/b", StorageHelper.GetPathWithoutRoot(root + "a/b"));
            Assert.Equal("a/b", StorageHelper.GetPathWithoutRoot("a/b"));

            var child = Directory.CreateDirectory(Path.Combine(directory, "a", "b")).FullName;
            Assert.True(StorageHelper.IsDirectoryWritable(child));
            Assert.False(StorageHelper.IsDirectoryWritable(Path.Combine(child, "missing")));
            Assert.False(StorageHelper.ContainsAnyFile(directory)); // Empty directories

            var path = Path.Combine(child, "data.tinyhand");
            Assert.True(await SerializeHelper.TrySerializeAndWrite(new Waypoint(1, 2, 3), path));
            Assert.Equal(new Waypoint(1, 2, 3), SerializeHelper.TryReadAndDeserialize<Waypoint>(path));
            Assert.True(StorageHelper.ContainsAnyFile(directory));

            Assert.False(await SerializeHelper.TrySerializeAndWrite(default(Waypoint), directory));
            Assert.Equal(default, SerializeHelper.TryReadAndDeserialize<Waypoint>(Path.Combine(directory, "missing")));
            await File.WriteAllTextAsync(path, "{", TestContext.Current.CancellationToken);
            Assert.Equal(default, SerializeHelper.TryReadAndDeserialize<Waypoint>(path));
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public void PathsAreCombinedWithoutChangingTheKind()
    {
        (DirectoryConfiguration Directory, Type FileType)[] configurations =
        [
            (new EmptyDirectoryConfiguration("dir"), typeof(EmptyFileConfiguration)),
            (new LocalDirectoryConfiguration("dir"), typeof(LocalFileConfiguration)),
            (new GlobalDirectoryConfiguration("dir"), typeof(GlobalFileConfiguration)),
            (new S3DirectoryConfiguration("bucket", "dir"), typeof(S3FileConfiguration)),
        ];
        foreach (var (directory, fileType) in configurations)
        {
            Assert.Equal("dir/", directory.Path);
            Assert.Equal(PathConfiguration.PathKind.Directory, directory.Kind);
            Assert.False(directory.IsPathRooted);

            var combined = directory.CombineDirectory(new LocalDirectoryConfiguration("sub"));
            Assert.Equal("dir/sub/", combined.Path);
            Assert.IsType(directory.GetType(), combined);

            var file = directory.CombineFile("/file"); // The root is removed.
            Assert.Equal("dir/file", file.Path);
            Assert.IsType(fileType, file);
            Assert.Equal(PathConfiguration.PathKind.File, file.Kind);
            Assert.Equal("dir", file.DirectoryName);
            Assert.Equal("file", file.FileName);

            var appended = file.AppendPath(".backup");
            Assert.Equal("dir/file.backup", appended.Path);
            Assert.IsType(fileType, appended);
            Assert.NotEqual(file, appended);
            Assert.Equal(file, directory.CombineFile("file"));

            if (directory is not EmptyDirectoryConfiguration)
            {
                Assert.Contains("dir/sub/", combined.ToString());
                Assert.Contains("dir/file", file.ToString());
            }

            // The kind is kept when the configuration is saved.
            Assert.Equal(directory, TinyhandSerializer.Deserialize<PathConfiguration>(TinyhandSerializer.Serialize<PathConfiguration>(directory)));
            Assert.Equal(file, TinyhandSerializer.Deserialize<PathConfiguration>(TinyhandSerializer.Serialize<PathConfiguration>(file)));
        }

        Assert.NotEqual<DirectoryConfiguration>(new S3DirectoryConfiguration("bucket", "dir"), new S3DirectoryConfiguration("bucket2", "dir"));
        Assert.Equal("Empty file", EmptyFileConfiguration.Default.ToString());
        Assert.Equal("Empty directory", EmptyDirectoryConfiguration.Default.ToString());
    }

    [Fact]
    public void StorageConfigurationsAreComparedByTheMainDirectory()
    {
        var comparer = StorageConfiguration.MainDirectoryComparer.Instance;
        StorageConfiguration main = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("a"));
        StorageConfiguration withBackup = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("a"), new LocalDirectoryConfiguration("b"));
        StorageConfiguration other = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("b"));
        Assert.NotEqual(main, withBackup);
        Assert.True(comparer.Equals(main, main));
        Assert.True(comparer.Equals(main, withBackup));
        Assert.Equal(comparer.GetHashCode(main), comparer.GetHashCode(withBackup));
        Assert.False(comparer.Equals(main, other));
        Assert.False(comparer.Equals(main, null));
        Assert.False(comparer.Equals(null, main));
    }

    [Fact]
    public void AccessKeysAreComparedAndParsed()
    {
        var pair = new AccessKeyPair("id", "dummy");
        Assert.True(pair.Equals(new("id", "dummy")));
        Assert.Equal(pair.GetHashCode(), new AccessKeyPair("id", "dummy").GetHashCode());
        Assert.False(pair.Equals(new("id", "other")));
        Assert.False(pair.Equals(new("other", "dummy")));
        Assert.True(AccessKeyPair.TryParse(pair.ToString(), out var parsed));
        Assert.Equal(pair, parsed);
        Assert.Equal(string.Empty, new AccessKeyPair().AccessKeyId);
        Assert.Equal(string.Empty, new AccessKeyPair().SecretAccessKey);
    }

    [Fact]
    public void JournalSettingsAreLimited()
    {
        var directory = new LocalDirectoryConfiguration("journal");
        var configuration = new SimpleJournalConfiguration(directory, 1, 1);
        Assert.Equal((256, 1_000), (configuration.JournalCapacityInMBs, configuration.SaveIntervalInMilliseconds));
        configuration = new(directory, int.MaxValue, int.MaxValue) { BackupDirectoryConfiguration = new GlobalDirectoryConfiguration("backup"), };
        Assert.Equal((int.MaxValue, int.MaxValue), (configuration.JournalCapacityInMBs, configuration.SaveIntervalInMilliseconds));
        var copy = TinyhandSerializer.DeserializeFromString<SimpleJournalConfiguration>(TinyhandSerializer.SerializeToString(configuration));
        Assert.Equal(configuration, copy);
        Assert.Equal(EmptyDirectoryConfiguration.Default, new SimpleJournalConfiguration().DirectoryConfiguration);
    }

    [Fact]
    public void FilerJobsAreComparedByTheOperation()
    {
        var write = CreateWrite("path", 1, [1, 2], true);
        var same = CreateWrite("path", 1, [1, 2], true);
        Assert.True(write.Equals(same));
        Assert.Equal(write.GetHashCode(), same.GetHashCode());
        Assert.Equal("Write:path", write.ToString());

        var read = new FilerWork();
        read.Initialize("path", 1, 2);
        var read2 = new FilerWork();
        read2.Initialize("path", 1, 3);
        var delete = new FilerWork();
        delete.Initialize(FilerWork.WorkType.Delete, "path");
        FilerWork?[] others =
        [
            null,
            CreateWrite("path2", 1, [1, 2], true),
            CreateWrite("path", 2, [1, 2], true),
            CreateWrite("path", 1, [1, 3], true),
            CreateWrite("path", 1, [1, 2], false),
            read,
            delete,
        ];
        Assert.All(others, x => Assert.False(write.Equals(x)));
        Assert.False(read.Equals(read2));

        // Every field is reset when a job is reused.
        write.Initialize(FilerWork.WorkType.Delete, "path");
        Assert.True(write.Equals(delete));
        Assert.Equal(CrystalResult.NotStarted, write.Result);

        static FilerWork CreateWrite(string path, long offset, byte[] data, bool truncate)
        {
            var work = new FilerWork();
            work.Initialize(path, offset, BytePool.RentedReadOnlyMemory.CreateFrom(data), truncate);
            return work;
        }
    }

    [Fact]
    public void ResultsContainTheStatusAndTheData()
    {
        var file = new PathInformation("file", 0, DateTime.UnixEpoch);
        Assert.True(file.IsFile);
        Assert.False(file.IsDirectory);
        Assert.Equal(DateTime.UnixEpoch, file.LastWriteTime);
        Assert.Contains("file", file.ToString());
        var directory = new PathInformation("directory");
        Assert.True(directory.IsDirectory);
        Assert.False(directory.IsFile);

        var owner = new CrystalMemoryOwnerResult(CrystalResult.Success, BytePool.RentedReadOnlyMemory.CreateFrom([1, 2, 3, 4]));
        Assert.True(owner.IsSuccess);
        Assert.Contains("4", owner.ToString());
        owner.Return();
        Assert.True(new CrystalMemoryOwnerResult(CrystalResult.NotFound).IsFailure);

        Assert.True(new CrystalObjectResult<string>(CrystalResult.Success, "a").IsSuccess);
        Assert.True(new CrystalObjectResult<string>(CrystalResult.NotFound).IsFailure);
    }

    [Fact]
    public void StorageIndexIsValidatedWhenItIsRestored()
    {
        var data = new SimpleStorageData();
        uint file = 0;
        data.Put(ref file, 10);
        data.Put(ref file, 5); // Replaced
        var file2 = data.NewFileInternal(3);
        Assert.Equal((8, 2), (data.StorageUsage, data.Count));
        Assert.Equal(new[] { file, file2, }.Order(), data.GetFileArray().Order());

        var restored = Clone(data)!;
        Assert.True(data.EqualsForTest(restored));
        restored.Put(ref file, 6);
        Assert.False(data.EqualsForTest(restored)); // Another usage
        restored.Put(ref file2, 2);
        Assert.False(data.EqualsForTest(restored)); // The same usage
        Assert.True(restored.Remove(file));
        Assert.False(restored.Remove(file));
        Assert.False(data.EqualsForTest(restored));
        Assert.False(data.EqualsForTest(null));
        Assert.Null(Clone(null));

        // Usage, number of files, and pairs of file and size
        Assert.Equal(1, TinyhandSerializer.Deserialize<SimpleStorageData>([1, 0x81, 5, 1])!.StorageUsage);
        byte[][] invalidData = [[2, 0x81, 5, 1], [0, 0x81, 0, 0], [0xFF, 0x81, 5, 0xFF], [2, 0x82, 5, 1, 5, 1],];
        Assert.All(invalidData, x => Assert.ThrowsAny<TinyhandException>(() => TinyhandSerializer.Deserialize<SimpleStorageData>(x)));

        static SimpleStorageData? Clone(SimpleStorageData? data)
            => TinyhandSerializer.Deserialize<SimpleStorageData>(TinyhandSerializer.Serialize(data));
    }

    [Fact]
    public void MonoDataRemovesEntries()
    {
        var data = new MonoData<int, string>(2);
        data.Set(1, "one");
        data.Set(2, "two");
        Assert.True(data.Remove(1));
        Assert.False(data.Remove(1));
        Assert.False(data.TryGet(1, out _));
        Assert.Equal(1, data.Count);
        data.Set(3, "three");
        Assert.True(data.TryGet(2, out _)); // The capacity is not exceeded.

        data = new();
        data.Set(1, "one"); // No capacity
        Assert.Equal(0, data.Count);
        Assert.Null(TinyhandSerializer.Deserialize<MonoData<int, string>>(TinyhandSerializer.Serialize<MonoData<int, string>?>(null)));
    }

    [Fact]
    public async Task EmptyJournalDiscardsRecords()
    {
        IJournal journal = EmptyJournal.Default;
        Assert.Equal(typeof(EmptyJournal), journal.DataType);
        Assert.Equal(CrystalResult.Success, await journal.Prepare(default));
        Assert.Equal(0, journal.MaxRecordLength);
        journal.GetWriter(JournalType.Record, out var writer);
        Assert.Equal(0ul, journal.Add(ref writer));
        Assert.Equal(0ul, journal.AddWaypoint());
        journal.ResetJournal(10);
        Assert.Equal(journal.GetStartingPosition(), journal.GetCurrentPosition());
        var result = await journal.ReadJournalAsync(1);
        Assert.Equal(0ul, result.NextPosition);
        Assert.True(result.Data.IsEmpty);
        Assert.Equal(CrystalResult.Success, await journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(await journal.TestJournal());
        await journal.Terminate();
    }
}
