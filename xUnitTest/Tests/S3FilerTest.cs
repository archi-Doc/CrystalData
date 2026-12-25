// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using System.Xml.Linq;
using Arc.Collections;
using CrystalData;
using CrystalData.Filer;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the S3 filer with a server in the test process and dummy keys.
/// </summary>
public sealed class S3FilerTest : IClassFixture<S3TestServer>, IAsyncDisposable
{
    private const string Bucket = "bucket";
    private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-S3-").FullName;
    private readonly S3TestServer server;
    private CrystalControl? control;

    public S3FilerTest(S3TestServer server)
    {
        this.server = server;
        this.server.Reset();
        this.server.Restore(Bucket, []);
    }

    [Fact]
    public async Task ObjectsAreWrittenReadAndDeleted()
    {
        var filer = await this.CreateFiler("dir/");
        byte[] data = [1, 2, 3, 4, 5];
        Assert.False(filer.SupportsPartialWrite);
        Assert.Contains(Bucket, filer.ToString());

        Assert.Equal(CrystalResult.Success, await filer.WriteAsync("dir/a b+c", 0, BytePool.RentedReadOnlyMemory.CreateFrom(data)));
        Assert.Equal(data, this.server.Get(Bucket, "dir/a b+c"));
        await AssertRead(CrystalResult.Success, data, 0, -1);
        await AssertRead(CrystalResult.Success, [3, 4], 2, 2);
        await AssertRead(CrystalResult.Success, [], 2, 0);
        await AssertRead(CrystalResult.CorruptedData, [], 3, 5); // Shorter than requested
        await AssertRead(CrystalResult.CorruptedData, [], 5, 1); // Outside the object

        // Objects cannot be modified partially.
        Assert.Equal(CrystalResult.NoPartialWriteSupport, await filer.WriteAsync("dir/a b+c", 1, BytePool.RentedReadOnlyMemory.CreateFrom(data)));
        Assert.Equal(CrystalResult.NoPartialWriteSupport, await filer.WriteAsync("dir/a b+c", 0, BytePool.RentedReadOnlyMemory.CreateFrom(data), false));
        Assert.Equal(CrystalResult.NoPartialWriteSupport, filer.WriteAndForget("dir/a b+c", 1, BytePool.RentedReadOnlyMemory.CreateFrom(data)));
        Assert.Equal(CrystalResult.NoPartialWriteSupport, filer.WriteAndForget("dir/a b+c", 0, BytePool.RentedReadOnlyMemory.CreateFrom(data), false));

        Assert.Equal(CrystalResult.Success, await filer.WriteAsync("dir/empty", 0, default));
        Assert.Equal(0, this.server.Get(Bucket, "dir/empty")?.Length);
        Assert.Equal(CrystalResult.Success, await filer.DeleteAsync("dir/a b+c"));
        Assert.Equal(CrystalResult.Success, await filer.DeleteAsync("dir/a b+c")); // Already deleted
        Assert.Equal(["dir/empty"], this.server.GetKeys(Bucket));
        await AssertRead(CrystalResult.NotFound, [], 0, -1);
        await AssertRead(CrystalResult.NotFound, [], 0, 1);
        await AssertRead(CrystalResult.Success, [], 0, 0); // No request is sent.

        async Task AssertRead(CrystalResult expected, byte[] expectedData, long offset, int length)
        {
            var result = await filer.ReadAsync("dir/a b+c", offset, length);
            Assert.Equal(expected, result.Result);
            Assert.Equal(expectedData, result.Data.Span.ToArray());
            result.Return();
        }
    }

    [Fact]
    public async Task ListAndDeletionCoverSeveralPages()
    {
        var filer = await this.CreateFiler("dir/");
        this.server.PageSize = 2;
        string[] keys = ["dir/a1", "dir/a2", "dir/a3", "dir/b", "dir/sub/1", "dir/sub/2", "dir/sub2/1", "directory"];
        foreach (var x in keys)
        {
            this.server.Put(Bucket, x, new byte[x.Length]);
        }

        var list = await filer.ListAsync("dir/");
        Assert.Equal(["dir/a1", "dir/a2", "dir/a3", "dir/b"], list.Where(x => x.IsFile && !x.Path.EndsWith("Write.test")).Select(x => x.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["dir/sub/", "dir/sub2/"], list.Where(x => x.IsDirectory).Select(x => x.Path).Order(StringComparer.Ordinal));
        Assert.All(list.Where(x => x.Path.StartsWith("dir/a")), x => Assert.Equal(x.Path.Length, x.Length));
        list = await filer.ListAsync("dir/a");
        Assert.Equal(["dir/a1", "dir/a2", "dir/a3"], list.Select(x => x.Path).Order(StringComparer.Ordinal));
        Assert.Empty(await filer.ListAsync("missing/"));

        Assert.Equal(CrystalResult.Success, await filer.DeleteDirectoryAsync("dir", false)); // Directories do not exist in S3.
        Assert.Equal(keys, this.server.GetKeys(Bucket));
        Assert.Equal(CrystalResult.Success, await filer.DeleteDirectoryAsync("dir", true));
        Assert.Equal(["directory"], this.server.GetKeys(Bucket));
    }

    [Fact]
    public async Task FailedWriteIsRepeatedOnce()
    {
        var filer = await this.CreateFiler("dir/");
        var remaining = 1;
        this.server.Intercept = x => x.Method == "PUT" && Interlocked.Decrement(ref remaining) >= 0 ? S3TestServer.Error(500, "InternalError") : null;
        Assert.Equal(CrystalResult.Success, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([1])));
        Assert.Equal([1], this.server.Get(Bucket, "dir/a"));
        Assert.Equal(2, this.server.Requests.Length);

        remaining = int.MaxValue;
        Assert.Equal(CrystalResult.FileOperationError, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([2])));
        Assert.Equal([1], this.server.Get(Bucket, "dir/a"));
        Assert.Equal(4, this.server.Requests.Length);
    }

    [Theory]
    [InlineData(403, "AccessDenied")]
    [InlineData(404, "NoSuchBucket")]
    [InlineData(500, "InternalError")]
    public async Task FailuresAreDistinguishedFromMissingObjects(int statusCode, string code)
    {
        var filer = await this.CreateFiler("dir/");
        this.server.Put(Bucket, "dir/a", [1]);
        this.server.Intercept = _ => S3TestServer.Error(statusCode, code);
        var result = await filer.ReadAsync("dir/a", 0, -1);
        Assert.Equal(CrystalResult.FileOperationError, result.Result);
        result.Return();
        Assert.Equal((CrystalResult.FileOperationError, 0), await List());
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteAsync("dir/a"));
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteDirectoryAsync("dir", true));

        // Some of the objects cannot be deleted.
        this.server.Intercept = x => x.Method == "POST" ? new(200, new XElement("DeleteResult", new XElement("Error", new XElement("Key", "dir/a"), new XElement("Code", code)))) : null;
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteDirectoryAsync("dir", true));
        this.server.Intercept = null;
        Assert.Equal([1], this.server.Get(Bucket, "dir/a"));
        Assert.Equal(CrystalResult.Success, (await List()).Result);

        async Task<(CrystalResult Result, int Count)> List()
        {
            var list = await filer.TryListAsync("dir/");
            return (list.Result, list.List.Count);
        }
    }

    [Fact]
    public async Task UnexpectedResponsesAreFailures()
    {
        var filer = await this.CreateFiler("dir/");
        this.server.Put(Bucket, "dir/a", [1, 2, 3]);
        this.server.Intercept = _ => new(202);
        Assert.Equal(CrystalResult.FileOperationError, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([4])));
        Assert.Equal(2, this.server.Requests.Length);
        Assert.Equal(CrystalResult.FileOperationError, (await filer.ReadAsync("dir/a", 0, -1)).Result);
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteDirectoryAsync("dir", true));
        Assert.Null((await this.control!.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new S3DirectoryConfiguration(Bucket, "dir2"))).Filer);

        // The server ignores the range.
        this.server.Intercept = x => x.Method == "GET" ? new(200, [1, 2, 3]) : null;
        Assert.Equal(CrystalResult.FileOperationError, (await filer.ReadAsync("dir/a", 1, 1)).Result);

        // The objects are not deleted.
        this.server.Intercept = x => x.Method == "POST" ? new(202) : null;
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteDirectoryAsync("dir", true));
        Assert.Equal([1, 2, 3], this.server.Get(Bucket, "dir/a"));

        this.server.Intercept = null;
    }

    [Fact]
    public async Task RequestsAreCanceledWhenTheFilerIsTerminated()
    {
        var filer = await this.CreateFiler("dir/");
        this.server.Put(Bucket, "dir/a", [1]);
        using var release = new ManualResetEventSlim();
        this.server.Intercept = _ =>
        {// The server does not respond.
            release.Wait(TestContext.Current.CancellationToken);
            return null;
        };
        try
        {
            ((FilerBase)filer).MaxConcurrentTasks = 5;
            Task<CrystalResult>[] tasks =
            [
                filer.DeleteDirectoryAsync("dir/sub", true), // Waits for the operations that were queued before.
                filer.WriteAsync("dir/write", 0, BytePool.RentedReadOnlyMemory.CreateFrom([1])),
                Read(),
                filer.DeleteAsync("dir/delete"),
                List(),
            ];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (this.server.Requests.Length < tasks.Length)
            {
                await Task.Delay(5, timeout.Token);
            }

            ((FilerBase)filer).RequestTermination();
            Assert.All(await Task.WhenAll(tasks).WaitAsync(timeout.Token), x => Assert.Equal(CrystalResult.Aborted, x)); // Not NotFound, or an empty list
        }
        finally
        {
            release.Set();
        }

        async Task<CrystalResult> Read()
            => (await filer.ReadAsync("dir/a", 0, -1)).Result;

        async Task<CrystalResult> List()
            => (await filer.TryListAsync("dir/")).Result;
    }

    [Fact]
    public async Task AccessIsCheckedUntilItSucceeds()
    {
        var control = this.CreateControl(supplementFile: new LocalFileConfiguration("supplement"));
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        var filer = control.ResolveFiler(new S3DirectoryConfiguration(Bucket, "dir")).RawFiler;
        Assert.Equal(CrystalResult.NotPrepared, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([1])));

        var crystal = control.CreateCrystal<RecoveryData>(new(new S3FileConfiguration(Bucket, "dir/data")));
        Assert.Equal(CrystalResult.NoAccess, await crystal.PrepareAndLoad(false)); // The key is not registered.
        Assert.Empty(this.server.WriteTests);

        Assert.True(control.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret")));
        this.server.Intercept = _ => S3TestServer.Error(403, "AccessDenied");
        Assert.Equal(CrystalResult.NoAccess, await crystal.PrepareAndLoad(false));
        this.server.Intercept = null;
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        Assert.Equal(2, this.server.WriteTests.Length);

        // A successful check is not repeated for the same directory.
        Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new S3FileConfiguration(Bucket, "dir/data2"))).Filer);
        Assert.Equal(2, this.server.WriteTests.Length);
        Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new S3DirectoryConfiguration(Bucket, "dir2"))).Filer);
        Assert.Equal(["dir/Write.test", "dir/Write.test", "dir2/Write.test"], this.server.WriteTests.Select(x => x.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalIsPreparedAgainAfterTheKeyHasBeenAdded(bool isBackup)
    {
        var directory = new S3DirectoryConfiguration(Bucket, "journal");
        var control = this.CreateControl(
            x => x.SetJournal(isBackup ? new SimpleJournalConfiguration(new LocalDirectoryConfiguration("journal")) { BackupDirectoryConfiguration = directory, } : new SimpleJournalConfiguration(directory)),
            new LocalFileConfiguration("supplement"));
        Assert.Equal(CrystalResult.NoAccess, await control.PrepareAndLoad(false));
        Assert.True(control.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret")));
        this.server.Intercept = x => x.Method == "GET" ? S3TestServer.Error(403, "AccessDenied") : null;
        Assert.Equal(CrystalResult.FileOperationError, await control.PrepareAndLoad(false)); // The files cannot be listed.
        this.server.Intercept = null;
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        control.Journal!.AddWaypoint();
        Assert.Equal(CrystalResult.Success, await control.Journal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(this.server.GetKeys(Bucket), x => x.StartsWith("journal/"));
    }

    [Fact]
    public async Task ReplacedKeyIsUsedByTheNextRequest()
    {
        var filer = await this.CreateFiler("dir/");
        Assert.Equal(CrystalResult.Success, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([1])));
        Assert.Contains("Credential=dummy-id/", this.server.Requests[^1].Headers["Authorization"]);

        this.server.Intercept = x => x.Headers["Authorization"].Contains("Credential=new-id/") ? null : S3TestServer.Error(403, "InvalidAccessKeyId"); // The previous key is deactivated.
        Assert.Equal(CrystalResult.FileOperationError, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([2])));
        Assert.True(this.control!.StorageKey.AddKey(Bucket, new AccessKeyPair("new-id", "new-secret")));
        Assert.Equal(CrystalResult.Success, await filer.WriteAsync("dir/a", 0, BytePool.RentedReadOnlyMemory.CreateFrom([3])));
        Assert.Equal([3], this.server.Get(Bucket, "dir/a"));
        Assert.Single((await filer.TryListAsync("dir/a")).List);
    }

    [Fact]
    public async Task CorrectedKeyIsUsedByTheNextPreparation()
    {
        var control = this.CreateControl(supplementFile: new LocalFileConfiguration("supplement"));
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        var crystal = control.CreateCrystal<RecoveryData>(new(new S3FileConfiguration(Bucket, "dir/data")));
        this.server.Intercept = x => x.Headers["Authorization"].Contains("Credential=wrong-id/") ? S3TestServer.Error(403, "InvalidAccessKeyId") : null;
        Assert.True(control.StorageKey.AddKey(Bucket, new AccessKeyPair("wrong-id", "wrong-secret")));
        Assert.Equal(CrystalResult.NoAccess, await crystal.PrepareAndLoad(false));
        Assert.True(control.StorageKey.AddKey(Bucket, new AccessKeyPair("right-id", "right-secret")));
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));

        // A directory is checked again with another key.
        Assert.True(control.StorageKey.AddKey(Bucket, new AccessKeyPair("wrong-id", "wrong-secret")));
        Assert.Null((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new S3FileConfiguration(Bucket, "dir/data"))).Filer);
        this.server.Intercept = null;
    }

    [Fact]
    public async Task PreviousVersionIsUsedWhenTheLatestObjectIsTooShort()
    {
        var data = await Start();
        await Modify(data.PointA, 10);
        await this.control!.Store(TestContext.Current.CancellationToken);
        var previous = GetFiles();
        await Modify(data.PointA, 20);
        await this.Stop();
        var latest = Assert.Single(GetFiles().Except(previous));
        this.server.Put(Bucket, latest, this.server.Get(Bucket, latest)![..^1]);

        data = await Start();
        Assert.Equal(10, (await data.PointA.TryGet())?.First);

        async Task<RecoveryPoints> Start()
        {// Two versions of each storage point are kept, and there is no journal.
            var storage = new SimpleStorageConfiguration(new S3DirectoryConfiguration(Bucket, "storage")) { NumberOfHistoryFiles = 2, };
            var control = this.CreateControl(x => x.AddCrystal<RecoveryPoints>(new(new S3FileConfiguration(Bucket, "data/points"), storage)));
            control.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret"));
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            return control.GetCrystal<RecoveryPoints>().Data;
        }

        string[] GetFiles()
            => this.server.GetKeys(Bucket).Where(x => x.StartsWith("storage/") && x.Length == "storage/00/000000".Length).ToArray();
    }

    [Fact]
    public async Task DataIsStoredInTheRootOfTheBucket()
    {
        var points = await Start();
        points.Value = 1;
        await Modify(points.PointA, 10);
        await Modify(points.PointB, 20);
        await this.Stop();

        points = await Start();
        Assert.Equal(1, points.Value);
        Assert.Equal(10, (await points.PointA.TryGet())?.First);
        Assert.Equal(20, (await points.PointB.TryGet())?.First);

        // Only the files of the crystal and its storage are deleted.
        this.server.Put(Bucket, "ab/other", [1]);
        this.server.Put(Bucket, "other", [1]);
        this.server.Intercept = x => x.Query.TryGetValue("prefix", out var prefix) && prefix.Length == 3 ? S3TestServer.Error(403, "AccessDenied") : null;
        Assert.Equal(CrystalResult.FileOperationError, await this.control!.GetCrystal<RecoveryPoints>().Delete()); // The files in the directories (e.g. "0a/") cannot be listed.
        this.server.Intercept = null;
        Assert.Equal(CrystalResult.Success, await this.control.GetCrystal<RecoveryPoints>().Delete());
        Assert.Equal(["ab/other", "other", "supplement"], this.server.GetKeys(Bucket));

        async Task<RecoveryPoints> Start()
        {
            var root = new S3DirectoryConfiguration(Bucket, string.Empty);
            var control = this.CreateControl(x => x.AddCrystal<RecoveryPoints>(new(root.CombineFile("points"), new SimpleStorageConfiguration(root))));
            control.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret"));
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            return control.GetCrystal<RecoveryPoints>().Data;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DataIsStoredInS3AndRecovered(int numberOfHistoryFiles)
    {
        var data = await this.Start(numberOfHistoryFiles);
        data.Value = 1;
        await Modify(data.PointA, 10);
        await this.Stop();

        data = await this.Start(numberOfHistoryFiles);
        Assert.Equal(1, data.Value);
        Assert.Equal(10, (await data.PointA.TryGet())?.First);
        data.Value = 2;
        await Modify(data.PointA, 20);
        await this.control!.Store(TestContext.Current.CancellationToken);
        data.Value = 3;
        await Modify(data.PointB, 30);

        // Terminates without saving the data, except for the journal.
        await this.control.StoreJournal();
        await this.control.ResolveFiler(new S3DirectoryConfiguration(Bucket, string.Empty)).RawFiler.FlushAsync(false);
        var copy = this.server.Copy(Bucket);
        Assert.True(await this.control.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        this.server.Restore(Bucket, copy);

        // The records in the journal require history files.
        data = await this.Start(numberOfHistoryFiles);
        Assert.Equal(numberOfHistoryFiles > 0 ? 3 : 2, data.Value);
        Assert.Equal(20, (await data.PointA.TryGet())?.First);
        Assert.Equal(numberOfHistoryFiles > 0 ? 30 : null, (await data.PointB.TryGet())?.First);
        await this.Stop();
        Assert.Empty(Directory.GetFileSystemEntries(this.directory)); // Nothing is stored locally.

        // Everything is deleted.
        await this.Start(numberOfHistoryFiles);
        Assert.Equal(CrystalResult.Success, await this.control!.GetCrystal<RecoveryPoints>().Delete());
        Assert.DoesNotContain(this.server.GetKeys(Bucket), x => x.StartsWith("data/") || x.StartsWith("storage/"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesLeftByACrashAreDeletedUnlessTheMetadataIsLost(bool isLost)
    {
        var data = await this.Start(1);
        await Modify(data.PointA, 10);
        await Modify(data.PointB, 10);
        await this.control!.Store(TestContext.Current.CancellationToken);
        for (var i = 1; i <= 3; i++)
        {// The files are written, but not recorded.
            await Modify(data.PointA, 10 + i);
            Assert.True(await data.PointA.StoreData(StoreMode.StoreOnly));
        }

        await this.control.ResolveFiler(new S3DirectoryConfiguration(Bucket, string.Empty)).RawFiler.FlushAsync(false);
        var copy = this.server.Copy(Bucket);
        Assert.True(await this.control.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        foreach (var x in copy.Keys.Where(x => isLost && (x.StartsWith("storage/Map") || x.StartsWith("storage/Simple"))).ToArray())
        {
            copy.Remove(x);
        }

        this.server.Restore(Bucket, copy);
        Assert.Equal(5, GetFiles().Length);
        this.server.PageSize = 1; // The files are listed in several steps.

        data = await this.Start(1);
        if (isLost)
        {
            Assert.Contains("storage/KeepUnlistedFiles.txt", this.server.GetKeys(Bucket));
            Assert.Null(await data.PointA.TryGet());
            await Task.Delay(3_000, TestContext.Current.CancellationToken);
            Assert.Equal(5, GetFiles().Length);
        }
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (GetFiles().Length != 2)
            {
                await Task.Delay(20, timeout.Token);
            }

            Assert.DoesNotContain("storage/KeepUnlistedFiles.txt", this.server.GetKeys(Bucket));
            await this.control.StoreAndRelease(TestContext.Current.CancellationToken);
            data = this.control.GetCrystal<RecoveryPoints>().Data;
            Assert.Equal(10, (await data.PointA.TryGet())?.First);
            Assert.Equal(10, (await data.PointB.TryGet())?.First);
        }

        string[] GetFiles()
            => this.server.GetKeys(Bucket).Where(x => x.StartsWith("storage/") && x.Length == "storage/00/000000".Length).ToArray();
    }

    [Theory]
    [InlineData("data/", 0)]
    [InlineData("data/", 1)]
    [InlineData("storage/", 1)]
    [InlineData("journal/", 1)]
    public async Task InaccessibleDataIsNotReplaced(string directory, int numberOfHistoryFiles)
    {
        var data = await this.Start(numberOfHistoryFiles);
        data.Value = 1;
        await Modify(data.PointA, 10);
        await this.Stop();

        var keys = this.server.GetKeys(Bucket).Except(["supplement.Rip",]); // The marker of the clean shutdown is deleted at the startup.
        this.server.Intercept = x => x.Method == "GET" && (x.Key.StartsWith(directory) || (x.Query.TryGetValue("prefix", out var prefix) && prefix.StartsWith(directory)))
            ? S3TestServer.Error(403, "AccessDenied")
            : null;
        Assert.Equal(CrystalResult.FileOperationError, await this.TryStart(numberOfHistoryFiles));
        Assert.True(await this.control!.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        this.control = null;
        this.server.Intercept = null;
        Assert.Equal(keys, this.server.GetKeys(Bucket));

        data = await this.Start(numberOfHistoryFiles);
        Assert.Equal(1, data.Value);
        Assert.Equal(10, (await data.PointA.TryGet())?.First);
    }

    [Fact]
    public async Task OlderSnapshotsAreNotRegardedAsLostIfTheyCannotBeListed()
    {
        var data = await this.Start(1);
        data.Value = 1;
        await this.Stop();
        this.server.Intercept = x => x.Method == "GET" && x.Query.TryGetValue("prefix", out var prefix) && prefix.StartsWith("data/") ? S3TestServer.Error(403, "AccessDenied") : null;
        Assert.Equal(CrystalResult.FileOperationError, await this.TryStart(0)); // The histories have been disabled, and there is no file without history yet.
        this.server.Intercept = null;
        Assert.Equal(CrystalResult.Success, await this.control!.PrepareAndLoad(false));
        Assert.Equal(1, this.control.GetCrystal<RecoveryPoints>().Data.Value);
    }

    [Theory]
    [InlineData("data/")]
    [InlineData("storage/")]
    public async Task FailedDeletionCanBeRepeated(string directory)
    {
        var data = await this.Start(1);
        await Modify(data.PointA, 10);
        await this.control!.Store(TestContext.Current.CancellationToken);
        this.server.Intercept = x => (x.Method == "DELETE" && x.Key.StartsWith(directory)) || (x.Method == "POST" && Encoding.UTF8.GetString(x.Body).Contains(directory))
            ? S3TestServer.Error(403, "AccessDenied")
            : null;
        await this.control.DeleteAll();
        var crystal = this.control.GetCrystal<RecoveryPoints>();
        Assert.NotEqual(CrystalState.Deleted, crystal.State);
        Assert.Equal(CrystalResult.FileOperationError, await crystal.Delete());
        Assert.Contains(this.server.GetKeys(Bucket), x => x.StartsWith(directory));
        this.server.Intercept = x => x.Method == "GET" && x.Query.TryGetValue("prefix", out var prefix) && prefix.StartsWith(directory) ? S3TestServer.Error(403, "AccessDenied") : null;
        Assert.Equal(CrystalResult.FileOperationError, await crystal.Delete()); // The files are not listed.

        this.server.Intercept = null;
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.Equal(CrystalState.Deleted, crystal.State);
        Assert.DoesNotContain(this.server.GetKeys(Bucket), x => x.StartsWith("data/") || x.StartsWith("storage/"));
    }

    public async ValueTask DisposeAsync()
    {
        this.server.Reset();
        try
        {
            await this.Stop();
        }
        finally
        {
            TestHelper.TryDeleteDirectory(this.directory);
        }
    }

    private static async Task Modify(StoragePoint<RecoveryData> point, int value)
    {
        using var scope = await point.TryLock();
        Assert.True(scope.IsValid);
        scope.Data.First = value;
    }

    private async Task<RecoveryPoints> Start(int numberOfHistoryFiles)
    {
        Assert.Equal(CrystalResult.Success, await this.TryStart(numberOfHistoryFiles));
        return this.control!.GetCrystal<RecoveryPoints>().Data;
    }

    private Task<CrystalResult> TryStart(int numberOfHistoryFiles)
    {
        this.CreateControl(context =>
        {
            context.SetJournal(new SimpleJournalConfiguration(new S3DirectoryConfiguration(Bucket, "journal"), saveIntervalInMilliseconds: int.MaxValue));
            context.AddCrystal<RecoveryPoints>(new(new S3FileConfiguration(Bucket, "data/points"), new SimpleStorageConfiguration(new S3DirectoryConfiguration(Bucket, "storage")))
            {
                NumberOfHistoryFiles = numberOfHistoryFiles,
            });
        });
        this.control!.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret"));
        return this.control.PrepareAndLoad(false);
    }

    private CrystalControl CreateControl(Action<ICrystalConfigurationContext>? configure = null, FileConfiguration? supplementFile = null)
    {
        var product = new CrystalUnit.Builder().ConfigureCrystal(context =>
        {
            context.SetCrystalOptions(new CrystalOptions
            {
                DataDirectory = this.directory,
                EnableFilerLogger = true,
                FilerTimeout = TimeSpan.FromSeconds(30),
                SupplementFile = supplementFile ?? new S3FileConfiguration(Bucket, "supplement"),
            });
            configure?.Invoke(context);
        }).Build();
        this.control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        return this.control;
    }

    private async Task<IFiler> CreateFiler(string directory)
    {
        var control = this.CreateControl();
        control.StorageKey.AddKey(Bucket, new AccessKeyPair("dummy-id", "dummy-secret"));
        Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new S3DirectoryConfiguration(Bucket, directory))).Filer);
        return control.ResolveFiler(new S3DirectoryConfiguration(Bucket, directory)).RawFiler;
    }

    private async Task Stop()
    {
        if (this.control is not null)
        {
            await this.control.StoreAndRip(TestContext.Current.CancellationToken);
            this.control = null;
        }
    }
}
