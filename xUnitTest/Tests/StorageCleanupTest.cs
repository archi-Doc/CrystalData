// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text.RegularExpressions;
using Arc.Collections;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the storage files left by a crash are deleted, and that files are kept if they may contain lost data.
/// </summary>
public class StorageCleanupTest
{
    private const string KeepFilename = "KeepUnlistedFiles.txt";
    private const int NumberOfItems = 10;

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 3)]
    public async Task FilesLeftByCrashesAreDeleted(bool hasJournal, bool hasBackup, int histories)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasBackup = hasBackup, StorageHistoryFiles = histories, HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 1; i <= histories; i++)
        {
            await SetAll(data, i);
            await control.Store(TestContext.Current.CancellationToken);
        }

        for (var i = 0; i < 3; i++)
        {// The files are written, but not recorded.
            await SetAll(data, 100 + i);
            await StoreAll(data);
            await scope.Crash(false);
            scope.AgeFiles();
            control = await scope.Start(Register, false); // The background task would delete the files before they are counted if the computer is slow.
            data = control.GetCrystal<RandomRoot>().Data;
            await AssertAll(data, histories);
        }

        var directories = hasBackup ? [scope.StorageDirectory, Path.Combine(scope.BackupDirectory, "storage"),] : new[] { scope.StorageDirectory, };
        Assert.All(directories, x => Assert.True(scope.GetStorageFiles(x).Length > NumberOfItems * histories));
        await scope.CleanStorages();
        Assert.All(directories, x => Assert.Equal(GetReferencedFiles(control), GetFiles(scope, x)));
        Assert.All(directories, x => Assert.False(File.Exists(Path.Combine(x, KeepFilename))));

        // The remaining files are complete.
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        await AssertAll(control.GetCrystal<RandomRoot>().Data, histories);
        await SetAll(control.GetCrystal<RandomRoot>().Data, 200);
        await scope.Stop();
        control = await scope.Start(Register);
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 200);
        Assert.All(directories, x => Assert.Equal(GetReferencedFiles(control), GetFiles(scope, x)));
        Assert.Equal(NumberOfItems * histories, scope.GetStorageFiles().Length);
    }

    [Fact]
    public async Task FilesAreDeletedInTheBackground()
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        await CreateUnlistedFiles(scope);
        scope.AgeFiles();
        var control = await scope.Start(Register);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (scope.GetStorageFiles().Length != NumberOfItems)
        {
            await Task.Delay(20, timeout.Token);
        }

        Assert.Equal(GetReferencedFiles(control), GetFiles(scope));
    }

    [Theory]
    [InlineData(false)] // The files have been written recently, so another process may still use them.
    [InlineData(true)] // The previous shutdown was clean.
    public async Task FilesAreExaminedLater(bool isClean)
    {
        await using var scope = new RecoveryScope();
        await CreateUnlistedFiles(scope);
        var count = scope.GetStorageFiles().Length;
        if (isClean)
        {
            var clean = await scope.Start(Register);
            await scope.Stop();
            scope.AgeFiles();
        }

        var control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.Equal(count, scope.GetStorageFiles().Length);

        await scope.Crash(false);
        scope.AgeFiles();
        control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.Equal(GetReferencedFiles(control), GetFiles(scope));
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
    }

    [Theory]
    [InlineData("Map", false)]
    [InlineData("Map", true)]
    [InlineData("Simple", false)]
    [InlineData("Simple", true)]
    [InlineData("*", false)]
    [InlineData("*", true)]
    public async Task FilesAreKeptAfterTheMetadataWasLost(string name, bool isDamaged)
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(Register);
        var data = await Create(control);
        var storage = control.GetCrystal<RandomRoot>().Storage;
        ulong fileId = 0;
        var file = Enumerable.Range(0, 100).Select(x => (byte)x).ToArray();
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom(file))); // Not in the map
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        foreach (var x in Directory.GetFiles(scope.StorageDirectory, name + ".*"))
        {
            if (isDamaged)
            {
                await File.WriteAllTextAsync(x, "Damaged", TestContext.Current.CancellationToken);
            }
            else
            {
                File.Delete(x);
            }
        }

        var files = GetFiles(scope);
        Assert.Equal(NumberOfItems + 1, files.Length);
        for (var i = 0; i < 4; i++)
        {// The new metadata is not damaged, but does not contain all files.
            scope.AgeFiles();
            control = await scope.Start(Register);
            await scope.CleanStorages();
            Assert.Equal(files, GetFiles(scope));
            Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
            if (i == 1)
            {
                await scope.Stop();
            }
            else
            {
                await scope.Crash(false);
            }
        }

        // The user does not need the files.
        File.Delete(Path.Combine(scope.StorageDirectory, KeepFilename));
        control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.Equal(GetReferencedFiles(control), GetFiles(scope).Except(GetIndexedFiles(control)).Union(GetReferencedFiles(control)).Order());
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
        Assert.Equal(name == "Simple" ? NumberOfItems : 0, GetReferencedFiles(control).Length);
        Assert.Equal(name == "Map" ? NumberOfItems + 1 : GetReferencedFiles(control).Length, scope.GetStorageFiles().Length);
    }

    [Theory]
    [InlineData(0, int.MaxValue, false)] // All files of the journal
    [InlineData(0, int.MaxValue, true)]
    [InlineData(-2, 1, true)] // One of the latest files
    [InlineData(0, 2, true)] // The oldest files, one of which contains changes that are not in the metadata
    public async Task FilesAreKeptAfterTheJournalWasLost(int start, int count, bool isNew)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        await control.MergeJournalForTest(); // The journal is also saved before the snapshots.
        for (var i = 2; i < 5; i++)
        {// Recorded in the journal only
            if (isNew)
            {// The metadata does not refer to missing files.
                await AddItem(data, NumberOfItems + i);
                Assert.True(await GetPoint(data, NumberOfItems + i).StoreData(StoreMode.StoreOnly));
            }
            else
            {
                await SetAll(data, i);
                await StoreAll(data);
            }

            await control.StoreJournal();
        }

        await scope.WaitForFiler();
        await scope.Crash();
        var files = GetFiles(scope);
        var books = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(4, books.Length); // The first file contains the changes before the metadata was saved.
        foreach (var x in books.Skip(start < 0 ? books.Length + start : start).Take(count))
        {
            File.Delete(x);
        }

        for (var i = 0; i < 2; i++)
        {
            scope.AgeFiles();
            control = await scope.Start(Register);
            await scope.CleanStorages();
            Assert.Equal(files, GetFiles(scope));
            Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
            await scope.Crash(false);
        }
    }

    [Fact]
    public async Task LostFilesAtTheEndOfTheJournalAreNotDetected()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        await control.MergeJournalForTest(); // The journal is also saved before the snapshots.
        for (var i = 0; i < 3; i++)
        {
            await AddItem(data, NumberOfItems + i);
            Assert.True(await GetPoint(data, NumberOfItems + i).StoreData(StoreMode.StoreOnly));
            await control.StoreJournal();
        }

        await scope.WaitForFiler();
        await scope.Crash();
        Assert.Equal(NumberOfItems + 3, GetFiles(scope).Length);
        var books = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(4, books.Length);
        foreach (var x in books[^2..])
        {
            File.Delete(x);
        }

        // It looks like a crash before the journal was saved, so the files of the last two points are regarded as left by the crash.
        scope.AgeFiles();
        control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.Equal(NumberOfItems + 1, GetFiles(scope).Length);
        Assert.Equal(GetReferencedFiles(control), GetFiles(scope));
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FilesAreKeptIfTheMetadataIsOutdated(bool hasSupplement, bool isLoaded)
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(Register);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        var metadata = Directory.GetFiles(scope.StorageDirectory).ToDictionary(x => x, File.ReadAllBytes);

        control = await scope.Start(Register);
        data = control.GetCrystal<RandomRoot>().Data;
        await SetAll(data, 2);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        await scope.Crash(false);

        // The user restores the metadata from an old backup, but not the other files.
        foreach (var x in Directory.GetFiles(scope.StorageDirectory))
        {
            File.Delete(x);
        }

        foreach (var x in metadata)
        {
            await File.WriteAllBytesAsync(x.Key, x.Value, TestContext.Current.CancellationToken);
        }

        if (!hasSupplement)
        {
            File.Delete(Path.Combine(scope.RootDirectory, "CrystalData.Supplement"));
        }

        var files = GetFiles(scope);
        Assert.Equal(NumberOfItems, files.Length);
        for (var i = 0; i < 2; i++)
        {
            scope.AgeFiles();
            control = await scope.Start(Register);
            if (isLoaded)
            {// The files of the points are missing, so they are removed from the metadata before the storage is examined.
                await AssertAll(control.GetCrystal<RandomRoot>().Data, null);
                Assert.Empty(GetReferencedFiles(control));
            }

            await scope.CleanStorages();
            Assert.Equal(files, GetFiles(scope));
            Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
            await scope.Crash(false);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FilesAreKeptIfAnOlderSnapshotIsLoaded(bool hasJournal, bool isClean)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, };
        var control = await scope.Start(Register);
        var data = await Create(control);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < 5; i++)
        {// These points are not in the older snapshots, which do not refer to missing files.
            await AddItem(data, NumberOfItems + i);
        }

        await control.Store(TestContext.Current.CancellationToken);
        if (isClean)
        {
            await scope.Stop();
        }
        else
        {
            await scope.Crash(false);
        }

        foreach (var x in new[] { "Map", "Simple", })
        {
            await File.WriteAllTextAsync(scope.GetSnapshots(scope.StorageDirectory, x)[^1], "Damaged", TestContext.Current.CancellationToken);
        }

        if (hasJournal)
        {
            Directory.Delete(scope.JournalDirectory, true);
        }

        var files = GetFiles(scope);
        Assert.Equal(NumberOfItems + 5, files.Length);
        for (var i = 0; i < 3; i++)
        {
            scope.AgeFiles();
            control = await scope.Start(Register);
            await scope.CleanStorages();
            Assert.Equal(files, GetFiles(scope));
            Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
            await scope.Crash(false);
        }
    }

    [Fact]
    public async Task ReplacedFilesAreKeptUntilTheJournalIsSaved()
    {
        await using var scope = new RecoveryScope();
        await CreateUnlistedFiles(scope);
        scope.AgeFiles();
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RandomRoot>().Data;
        await SetAll(data, 3);
        await StoreAll(data);
        await scope.CleanStorages();

        // Without the records of the new files, the previous files are necessary.
        await scope.Crash(false);
        control = await scope.Start(Register);
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
    }

    [Fact]
    public async Task StorageIsNotExaminedUntilTheJournalIsApplied()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(_ => { });
        var crystal = CreateCrystal();
        var data = await Create(crystal);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < 5; i++)
        {
            await AddItem(data, NumberOfItems + i);
            Assert.True(await GetPoint(data, NumberOfItems + i).StoreData(StoreMode.StoreOnly));
        }

        await control.StoreJournal();
        await scope.Crash(false);
        scope.AgeFiles();

        // The file with the locations of the new files is used by another program.
        var file = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Last();
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            control = await scope.Start(_ => { });
            crystal = CreateCrystal();
            Assert.Equal(CrystalResult.FileOperationError, await crystal.PrepareAndLoad(false));
            for (var i = 0; i < 3; i++)
            {
                await (Task)typeof(CrystalControl).GetMethod("CleanStorages", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [TimeSpan.MaxValue])!;
            }

            await scope.WaitForFiler();
        }

        Assert.Equal(NumberOfItems + 5, GetFiles(scope).Length);
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await scope.CleanStorages();
        await AssertAll(crystal.Data, 1);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(1, (await GetPoint(crystal.Data, NumberOfItems + i).TryGet())?.Value);
        }

        ICrystal<RandomRoot> CreateCrystal()
            => control.CreateCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>());
    }

    [Fact]
    public async Task FilesAreExaminedAfterTheMetadataWasRestored()
    {
        await using var scope = new RecoveryScope();
        await CreateUnlistedFiles(scope);

        // The latest metadata is damaged, but the journal contains the changes after the previous snapshot.
        foreach (var x in new[] { "Map", "Simple", })
        {
            await File.WriteAllTextAsync(scope.GetSnapshots(scope.StorageDirectory, x)[^1], "Damaged", TestContext.Current.CancellationToken);
        }

        scope.AgeFiles();
        var control = await scope.Start(Register);
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
        await scope.CleanStorages();
        Assert.Equal(GetReferencedFiles(control), GetFiles(scope));
        Assert.Equal(NumberOfItems, scope.GetStorageFiles().Length);
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
    }

    [Fact]
    public async Task FilesThatExistInTheBackupAreNotRegardedAsLost()
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        await CreateUnlistedFiles(scope);
        var control = await scope.Start(Register);
        var names = GetReferencedFiles(control);
        await scope.Crash(false);
        foreach (var x in names.Take(3))
        {
            File.Delete(Path.Combine(scope.StorageDirectory, x));
        }

        scope.AgeFiles();
        control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.Equal(names[3..], GetFiles(scope));
        Assert.Equal(names, GetFiles(scope, Path.Combine(scope.BackupDirectory, "storage")));
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));

        // The files are restored when they are loaded.
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
        await scope.WaitForFiler();
        Assert.Equal(names, GetFiles(scope));
    }

    [Fact]
    public async Task OtherFilesAreNotDeleted()
    {
        await using var scope = new RecoveryScope();
        await CreateUnlistedFiles(scope);
        var directory = Path.GetDirectoryName(scope.GetStorageFiles()[0])!;
        string[] names = ["readme.txt", "ABCDEF", "12345", "1234567", "12345g", "123456.txt", "sub/123456",];
        var others = names.Select(x => Path.Combine(directory, x))
            .Concat(new[] { "123456", "0g/123456", "0A0/123456", "abc/123456", "data/ab/123456", }.Select(x => Path.Combine(scope.StorageDirectory, x))).ToArray();
        foreach (var x in others)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(x)!);
            await File.WriteAllTextAsync(x, "Data", TestContext.Current.CancellationToken);
        }

        scope.AgeFiles();
        var control = await scope.Start(Register);
        await scope.CleanStorages();
        Assert.All(others, x => Assert.True(File.Exists(x), x));
        Assert.All(GetReferencedFiles(control), x => Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, x))));
        Assert.Equal(NumberOfItems, GetFiles(scope).Length);
    }

    [Fact]
    public async Task FilesSavedInTheMeantimeAreNotDeleted()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), MemoryUsageLimit = 2_000, }, };
        await CreateUnlistedFiles(scope);
        scope.AgeFiles();
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RandomRoot>().Data;
        var values = Enumerable.Repeat(1, NumberOfItems).ToArray(); // The current values. The test can end before each worker has started.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var workers = Enumerable.Range(0, NumberOfItems).Select(x => Task.Run(async () =>
        {
            var point = GetPoint(data, x);
            while (!cancellation.IsCancellationRequested)
            {
                await SetValue(point, ++values[x]);
                Assert.True(await point.StoreData(values[x] % 2 == 0 ? StoreMode.StoreOnly : StoreMode.ForceRelease));
                if (x == 0)
                {
                    await control.StoreJournal();
                }
            }
        })).ToArray();

        // Each step examines at most one directory.
        await scope.CleanStorages(TimeSpan.FromTicks(1));
        cancellation.Cancel();
        await Task.WhenAll(workers);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        await AssertValues();
        await scope.Stop();
        control = await scope.Start(Register);
        await AssertValues();
        Assert.Equal(GetReferencedFiles(control), GetFiles(scope));
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));

        async Task AssertValues()
        {
            data = control.GetCrystal<RandomRoot>().Data;
            for (var i = 0; i < NumberOfItems; i++)
            {
                Assert.Equal(values[i], (await GetPoint(data, i).TryGet())!.Value);
            }
        }
    }

    [Fact]
    public async Task FileOfMovedDataThatIsBeingWrittenIsNotRegardedAsLost()
    {
        // One crystal uses the storage, and the data of the other one is stored in its own file.
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { FilerTimeout = TimeSpan.FromMinutes(1), }, };
        var control = await scope.Start(x => RegisterBoth(x, false));
        var data = await Create(control);
        control.GetCrystal<MigrationRoot>().Data.Text.Set("Text");
        await control.Store(TestContext.Current.CancellationToken);
        await SetAll(data, 2);
        await StoreAll(data);
        await scope.Crash(false);
        scope.AgeFiles();
        Assert.Equal(NumberOfItems * 2, scope.GetStorageFiles().Length);

        // The storage is added to the second crystal. Its data refers to a new file, which is written slowly.
        ControlledFiler? filer = default;
        scope.Preparing = x =>
        {
            filer = new(x, ControlledFiler.IsStorageFile);
            filer.Block();
        };
        control = await scope.Start(x => RegisterBoth(x, true));
        var point = control.GetCrystal<MigrationRoot>().Data.Text;
        Assert.Equal("Text", await point.TryGet());
        await filer!.WriteStarted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // The storage is examined in the meantime.
        await scope.CleanStorages(TimeSpan.MaxValue).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
        filer.Continue(ControlledFiler.WriteMode.Write);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.WaitForFiler();
        Assert.Equal(NumberOfItems + 1, scope.GetStorageFiles().Length); // The files left by the crash have been deleted.
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);

        void RegisterBoth(RecoveryScope.Registration registration, bool hasStorage)
        {
            registration.Add<RandomRoot>();
            var configuration = scope.GetConfiguration<MigrationRoot>();
            registration.Context.AddCrystal<MigrationRoot>(hasStorage ? configuration : configuration with { StorageConfiguration = EmptyStorageConfiguration.Default, });
        }
    }

    [Fact]
    public async Task StorageOfCrystalCreatedLaterIsExamined()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(_ => { });
        var data = await Create(control.CreateCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>()));
        await control.Store(TestContext.Current.CancellationToken);
        await SetAll(data, 2);
        await StoreAll(data);
        await scope.Crash(false);
        scope.AgeFiles();

        control = await scope.Start(_ => { });
        await scope.CleanStorages();
        Assert.Equal(NumberOfItems * 2, scope.GetStorageFiles().Length);
        data = control.CreateCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>()).Data;
        await scope.CleanStorages();
        Assert.Equal(NumberOfItems, scope.GetStorageFiles().Length);
        await AssertAll(data, 1);
    }

    [Fact]
    public async Task DeletedStorageIsNotExamined()
    {
        await using var scope = new RecoveryScope();
        await CreateUnlistedFiles(scope);
        scope.AgeFiles();
        var control = await scope.Start(Register);
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<RandomRoot>().Delete());
        await scope.CleanStorages();
        Assert.False(Directory.Exists(scope.StorageDirectory));
    }

    [Theory]
    [InlineData("")]
    [InlineData("storage/")]
    [InlineData("sub/storage")]
    public async Task RelativeDirectoryIsExamined(string directory)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        var data = await Create(control.GetCrystal<RandomRoot>());
        await control.Store(TestContext.Current.CancellationToken);
        await SetAll(data, 2);
        await StoreAll(data);
        await scope.Crash(false);
        scope.AgeFiles();
        control = await scope.Start(Register);
        await scope.CleanStorages();
        await AssertAll(control.GetCrystal<RandomRoot>().Data, 1);
        var files = Directory.GetDirectories(Path.Combine(scope.RootDirectory, directory)).Where(x => Path.GetFileName(x).Length == 2).SelectMany(Directory.GetFiles).ToArray();
        Assert.Equal(NumberOfItems, files.Length);
        Assert.False(File.Exists(Path.Combine(scope.RootDirectory, directory, KeepFilename)));

        void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>() with
            {
                StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(directory)) { NumberOfHistoryFiles = 1, },
            });
    }

    private static void Register(RecoveryScope.Registration registration)
        => registration.Add<RandomRoot>();

    /// <summary>
    /// Ends a session after files have been written, but not recorded. The recorded values are 1.
    /// </summary>
    private static async Task CreateUnlistedFiles(RecoveryScope scope)
    {
        var control = await scope.Start(Register);
        var data = await Create(control);
        for (var i = 0; i < 2; i++)
        {// Two snapshots of the metadata
            await SetAll(data, 2 - i);
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.WaitForFiler();
        await SetAll(data, 2);
        await StoreAll(data);
        await scope.Crash(false);
        Assert.True(scope.GetStorageFiles().Length >= NumberOfItems * 2);
    }

    private static Task<RandomRoot> Create(CrystalControl control)
        => Create(control.GetCrystal<RandomRoot>());

    private static async Task<RandomRoot> Create(ICrystal<RandomRoot> crystal)
    {
        var data = crystal.Data;
        using (data.Items.LockObject.EnterScope())
        {
            for (var i = 0; i < NumberOfItems; i++)
            {
                data.Items.Add(new(i));
            }
        }

        await SetAll(data, 1);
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

    private static async Task AssertAll(RandomRoot data, int? value)
    {
        for (var i = 0; i < NumberOfItems; i++)
        {
            Assert.Equal(value, (await GetPoint(data, i).TryGet())?.Value);
        }
    }

    /// <summary>
    /// Gets the names of the storage files, for example <c>0a/123456</c>.
    /// </summary>
    private static string[] GetFiles(RecoveryScope scope, string? directory = null)
        => scope.GetStorageFiles(directory)
        .Select(x => $"{Path.GetFileName(Path.GetDirectoryName(x))}/{Path.GetFileName(x)}")
        .Where(x => Regex.IsMatch(x, "^[0-9a-f]{2}/[0-9a-f]{6}$")).Order(StringComparer.Ordinal).ToArray();

    private static string[] GetReferencedFiles(CrystalControl control)
    {
        var map = control.GetCrystal<RandomRoot>().Storage.StorageMap;
        var files = (uint[])typeof(StorageMap).GetMethod("GetReferencedFiles", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(map, [null])!;
        return ToNames(files);
    }

    private static string[] GetIndexedFiles(CrystalControl control)
    {
        var storage = control.GetCrystal<RandomRoot>().Storage;
        var index = storage.GetType().GetProperty("storageData", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
        return ToNames((uint[])index.GetType().GetMethod("GetFileArray")!.Invoke(index, null)!);
    }

    private static string[] ToNames(uint[] files)
        => files.Select(x => $"{x >> 24:x2}/{x & 0xFFFFFF:x6}").Order(StringComparer.Ordinal).ToArray();
}
