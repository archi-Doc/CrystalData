// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Journal;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that no change is lost if a journal file exists, but cannot be read, for example because another program locks it.
/// </summary>
public class JournalReadFailureTest
{
    private const int NumberOfChanges = 6;

    public static TheoryData<string, int, bool> GetActions()
    {
        var data = new TheoryData<string, int, bool>();
        foreach (var action in new[] { "Retry", "Store", "StoreAndRelease", "StoreCrystal", "StoreAndRip", "Exit", })
        {
            data.Add(action, 0, true);
            data.Add(action, NumberOfChanges / 2, true);
            data.Add(action, NumberOfChanges / 2, false);
            data.Add(action, NumberOfChanges - 1, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(GetActions))]
    public async Task ChangesAreKeptWhenTheStartFails(string action, int lockedFile, bool isPartial)
    {
        await using var scope = CreateScope(isPartial);
        var control = await scope.Start(Register, false); // If the data has been saved before control.Store(), the first file is not necessary.
        await control.Store(TestContext.Current.CancellationToken); // The same applies if the next Store() has to wait for the first snapshot, and saves the crystal after the storage point.
        await Change(control.GetCrystal<RandomRoot>().Data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryData2>().Data.Value = 1; // Otherwise, the first file is only necessary if a storage point is saved after the snapshot that contains it.
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await scope.Crash();

        using (Lock(files[lockedFile]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
            Assert.Equal(CrystalResult.FileOperationError, await scope.Control.PrepareAndLoad(false));
            var crystal = scope.Control.GetCrystal<RandomRoot>();
            Assert.Throws<IOException>(() => crystal.Data);
            Assert.Equal(CrystalState.Initial, crystal.State);
            switch (action)
            {
                case "Store":
                    await scope.Control.Store(TestContext.Current.CancellationToken);
                    break;
                case "StoreAndRelease":
                    await scope.Control.StoreAndRelease(TestContext.Current.CancellationToken);
                    break;
                case "StoreCrystal":
                    Assert.Equal(CrystalResult.NotPrepared, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                    await StoreMetadata(crystal.Storage);
                    break;
                case "StoreAndRip":
                    await scope.Stop(false);
                    break;
            }
        }

        if (action == "StoreAndRip")
        {
            control = await scope.Start(Register);
        }
        else if (action == "Exit")
        {
            await scope.Crash();
            control = await scope.Start(Register);
        }
        else
        {
            control = scope.Control;
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        }

        await AssertData(control.GetCrystal<RandomRoot>().Data, NumberOfChanges);
        Assert.Equal(1, control.GetCrystal<RecoveryData2>().Data.Value);
        await Change(control.GetCrystal<RandomRoot>().Data, NumberOfChanges, NumberOfChanges + 1);
        await scope.Crash();

        control = await scope.Start(Register);
        await AssertData(control.GetCrystal<RandomRoot>().Data, NumberOfChanges + 1);
        await scope.Stop();
        control = await scope.Start(Register);
        await AssertData(control.GetCrystal<RandomRoot>().Data, NumberOfChanges + 1);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RandomRoot>();
            registration.Add<RecoveryData2>();
        }
    }

    [Fact]
    public async Task FilesThatAreNotNecessaryAreNotRead()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await control.Store(TestContext.Current.CancellationToken);
        await Change(control.GetCrystal<RandomRoot>().Data, NumberOfChanges, NumberOfChanges + 1);
        await scope.Crash();

        using (Lock(files[1]))
        {
            control = await scope.Start(x => x.Add<RandomRoot>());
            await AssertData(control.GetCrystal<RandomRoot>().Data, NumberOfChanges + 1);
        }
    }

    [Theory]
    [InlineData("Retry", false, true)]
    [InlineData("Retry", true, true)]
    [InlineData("Retry", true, false)]
    [InlineData("NewObject", false, true)]
    [InlineData("NewObject", true, true)]
    [InlineData("NewObject", true, false)]
    [InlineData("Store", true, true)]
    [InlineData("Store", true, false)]
    [InlineData("StoreAndRelease", true, true)]
    [InlineData("StoreAndRelease", true, false)]
    [InlineData("StoreMetadata", true, true)]
    [InlineData("Background", true, true)]
    [InlineData("StoreAndRip", true, true)]
    [InlineData("StoreAndRip", true, false)]
    [InlineData("Exit", true, true)]
    public async Task CrystalCreatedLaterIsNotLoadedUntilTheJournalIsApplied(string action, bool isPartial, bool hasOwnStorage)
    {
        await using var scope = CreateScope(isPartial);
        var control = await scope.Start(x => x.Add<RecoveryData2>());
        var crystal = Create(control);
        await scope.StopBackgroundTask(); // Otherwise, the first file is not necessary if the data is saved before Store().
        await Change(crystal.Data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, crystal.Data);
        await scope.Crash();

        var file = Path.GetFileName(files[NumberOfChanges / 2]);
        control = await scope.Start(x => x.Add<RecoveryData2>());
        crystal = Create(control);
        ReleaseMemory(control); // The files were read by the start.
        using (Lock(Path.Combine(scope.JournalDirectory, file)))
        {
            Assert.Equal(CrystalResult.FileOperationError, await crystal.PrepareAndLoad(false));
            Assert.Throws<IOException>(() => crystal.Data);
            control.GetCrystal<RecoveryData2>().Data.Value = 2; // Other data is available, and is saved.
            switch (action)
            {
                case "Store":
                    await control.Store(TestContext.Current.CancellationToken);
                    break;
                case "StoreAndRelease":
                    await control.StoreAndRelease(TestContext.Current.CancellationToken);
                    break;
                case "StoreMetadata":
                    await StoreMetadata(crystal.Storage);
                    break;
                case "Background":
                    await Task.Delay(3_500, TestContext.Current.CancellationToken);
                    break;
                case "StoreAndRip":
                    await scope.Stop(false);
                    break;
            }

            if (action is "Store" or "StoreAndRelease" or "Background" or "StoreAndRip")
            {
                Assert.Contains("2", File.ReadAllText(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2)))));
            }
        }

        if (action is "StoreAndRip" or "Exit")
        {
            if (action == "Exit")
            {
                await scope.Crash();
            }

            control = await scope.Start(x => x.Add<RecoveryData2>());
            crystal = Create(control);
        }
        else if (action == "NewObject")
        {// The application may discard the crystal that could not be loaded.
            crystal = Create(control);
        }

        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await AssertData(crystal.Data, NumberOfChanges);
        Assert.Equal(2, control.GetCrystal<RecoveryData2>().Data.Value);
        await Change(crystal.Data, NumberOfChanges, NumberOfChanges + 1);
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryData2>());
        crystal = Create(control);
        await AssertData(crystal.Data, NumberOfChanges + 1);
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        await AssertData(Create(control).Data, NumberOfChanges + 1);

        ICrystal<RandomRoot> Create(CrystalControl control)
        {// The metadata of a shared storage has already been restored by the start.
            var configuration = scope.GetConfiguration<RandomRoot>();
            return control.CreateCrystal<RandomRoot>(hasOwnStorage
                ? configuration with { StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(scope.StorageDirectory + "2")), }
                : configuration);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardedCrystalDoesNotPreventTheCleanShutdown(bool isIndexed)
    {
        await using var scope = new RecoveryScope { JournalCapacity = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData2>());
        var crystal = Create();
        await scope.StopBackgroundTask(); // Otherwise, the first file is not necessary if the data is saved before Store().
        await Change(crystal.Data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, crystal.Data);
        if (!isIndexed)
        {// The start does not have to read these files.
            control.GetCrystal<RecoveryData2>().Data.Value = 1;
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData2>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        ReleaseMemory(control);
        using (Lock(files[NumberOfChanges / 2]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await Create().PrepareAndLoad(false));
        }

        // The files are still necessary, but not any more when another object has been created for the same data. The first change was saved by Store(), so its file is only necessary until the background task has saved the metadata of the storage.
        await scope.LimitJournal();
        await scope.WaitForFiler();
        Assert.All(files.Skip(1), x => Assert.True(File.Exists(x)));
        crystal = Create();
        await AssertData(crystal.Data, NumberOfChanges);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.LimitJournal();
        await scope.WaitForFiler();
        Assert.All(files, x => Assert.False(File.Exists(x)));
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        await AssertData(Create().Data, NumberOfChanges);

        ICrystal<RandomRoot> Create()
            => control.CreateCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>());
    }

    [Fact]
    public async Task CrystalsAreReplayedIndependently()
    {
        const int Count = 12;
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData2>());
        var crystals = Create();
        await control.Store(TestContext.Current.CancellationToken);
        var files = new List<string>();
        for (var i = 0; i < Count; i++)
        {
            crystals[i].Data.First = i + 1;
            await control.StoreJournal();
            files.Add(Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files).Order(StringComparer.Ordinal).TakeLast(1)));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData2>());
        ReleaseMemory(control);
        crystals = Create();
        using (Lock(files[5]))
        {
            var results = new CrystalResult[Count];
            await Parallel.ForAsync(0, Count, TestContext.Current.CancellationToken, async (i, _) => results[i] = await crystals[i].PrepareAndLoad(false));
            for (var i = 0; i < Count; i++)
            {
                Assert.Equal(i == 5 ? CrystalResult.FileOperationError : CrystalResult.Success, results[i]);
            }
        }

        for (var i = 0; i < Count; i++)
        {
            Assert.Equal(i + 1, crystals[i].Data.First);
        }

        ICrystal<RecoveryData>[] Create()
            => Enumerable.Range(0, Count).Select(x => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>($"Data{x}"))).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedSnapshotIsRestoredWhenTheJournalCanBeRead(bool isClean)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await control.Store(TestContext.Current.CancellationToken);
        if (isClean)
        {
            await scope.Stop();
        }
        else
        {
            control.GetCrystal<RecoveryData>().Data.Second = 3;
            await scope.Crash();
        }

        Damage(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);
        var locks = Directory.GetFiles(scope.JournalDirectory).Select(Lock).ToArray();
        Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        Assert.Throws<IOException>(() => scope.Control.GetCrystal<RecoveryData>().Data);
        Array.ForEach(locks, x => x.Dispose());

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        var data = scope.Control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, isClean ? 2 : 3), (data.First, data.Second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedStorageFileIsRestoredWhenTheJournalCanBeRead(bool isRestarted)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var data = control.GetCrystal<RandomRoot>().Data;
        await Change(data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var previous = scope.GetStorageFiles();
        await Change(data, 1, 2);
        await scope.Stop();
        foreach (var x in scope.GetStorageFiles().Except(previous))
        {
            Damage(x);
        }

        control = await scope.Start(x => x.Add<RandomRoot>());
        data = control.GetCrystal<RandomRoot>().Data;
        var locks = Directory.GetFiles(scope.JournalDirectory).Select(Lock).ToArray();
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<IOException>(async () => await data.Point.TryGet());
            await Assert.ThrowsAsync<IOException>(async () => await data.Point.TryLock());
        }

        Array.ForEach(locks, x => x.Dispose());
        if (isRestarted)
        {
            await scope.Crash();
            control = await scope.Start(x => x.Add<RandomRoot>());
            data = control.GetCrystal<RandomRoot>().Data;
        }

        await AssertData(data, 2);
    }

    [Fact]
    public async Task BackupFileInUseIsNotTreatedAsLost()
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await scope.Crash();

        // The main file is lost, and the backup cannot be read.
        File.Delete(files[2]);
        using (Lock(Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(files[2]))))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RandomRoot>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        await AssertData(scope.Control.GetCrystal<RandomRoot>().Data, NumberOfChanges);
        await scope.Crash();

        // The main file cannot be read, but the backup is available.
        using (Lock(files[2]))
        {
            control = await scope.Start(x => x.Add<RandomRoot>());
            await AssertData(control.GetCrystal<RandomRoot>().Data, NumberOfChanges);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileIsNotLostWhileTheMainFileOrTheBackupIsInUse(bool isMainInUse)
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await scope.Crash();

        var backup = Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(files[2]));
        Damage(isMainInUse ? backup : files[2]);
        using (Lock(isMainInUse ? files[2] : backup))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RandomRoot>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        await AssertData(scope.Control.GetCrystal<RandomRoot>().Data, NumberOfChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileThatCanNeverBeReadCanBeDeleted(bool isRestarted)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>(), false); // Otherwise, the first file is not necessary if the data is saved before Store().
        await Change(control.GetCrystal<RandomRoot>().Data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await scope.Crash();
        using (Lock(files[3]))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RandomRoot>()));
        }

        File.Delete(files[3]);
        if (isRestarted)
        {
            await scope.Crash();
            control = await scope.Start(x => x.Add<RandomRoot>());
        }
        else
        {
            control = scope.Control;
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        }

        // The changes in the files before the deleted one are applied.
        await AssertData(control.GetCrystal<RandomRoot>().Data, 3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MergedFileInUseIsNotTreatedAsLost(int numberOfDeletedFiles)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>());
        await control.Store(TestContext.Current.CancellationToken);
        await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Select(x => (Path: x, Data: File.ReadAllBytes(x))).ToArray();
        await control.MergeJournalForTest();
        await scope.Crash();

        // The process was terminated while the original files were being deleted.
        var mergedFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory));
        foreach (var x in files.Skip(numberOfDeletedFiles))
        {
            File.WriteAllBytes(x.Path, x.Data);
        }

        using (Lock(mergedFile))
        {// The original files are used if they are complete.
            var result = await scope.TryStart(x => x.Add<RandomRoot>());
            Assert.Equal(numberOfDeletedFiles == 0 ? CrystalResult.Success : CrystalResult.FileOperationError, result);
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        await AssertData(scope.Control.GetCrystal<RandomRoot>().Data, NumberOfChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAfterADamagedFileAreRecovered(bool isMissing)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RandomRoot>(), false); // Otherwise, the first file is not necessary if the data is saved before Store().
        await Change(control.GetCrystal<RandomRoot>().Data, 0, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var files = await AddFiles(scope, control.GetCrystal<RandomRoot>().Data);
        await scope.Crash();

        // The changes from the damaged or missing file on are lost. The changes before it are applied.
        if (isMissing)
        {
            File.Delete(files[2]);
        }
        else
        {
            Damage(files[2]);
        }

        control = await scope.Start(x => x.Add<RandomRoot>());
        const int count = 2;
        await AssertData(control.GetCrystal<RandomRoot>().Data, count);

        // New changes must not depend on the damaged file.
        var time = control.SystemTimeInSeconds;
        while (control.SystemTimeInSeconds < time + 3)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await Change(control.GetCrystal<RandomRoot>().Data, count, 4);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RandomRoot>());
        await AssertData(control.GetCrystal<RandomRoot>().Data, 4);
    }

    [Fact]
    public async Task DamagedFileAffectsOnlyTheDataThatRequiresIt()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RandomRoot>().Data;
        await Change(data, 0, 1);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await Change(data, 1, 2);
        var files = Directory.GetFiles(scope.JournalDirectory);
        await control.StoreJournal();
        var damagedFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));

        // The following snapshot and storage file do not depend on the damaged file.
        control.GetCrystal<RecoveryData>().Data.First = 2;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        control.GetCrystal<RecoveryData>().Data.Second = 3;
        await Change(data, 2, 3);
        Assert.True(await data.Point.StoreData(StoreMode.StoreOnly));
        await Change(data, 3, 4);
        await scope.Crash();

        Damage(damagedFile);
        control = await scope.Start(Register);
        Assert.Equal((2, 3), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
        data = control.GetCrystal<RandomRoot>().Data;
        Assert.Equal(1, data.Value); // The later changes depend on the lost ones.
        var node = await data.Point.TryGet();
        Assert.Equal(4, node?.Value); // The storage file was saved after the lost changes, so the following ones can be applied to it.
        Assert.Equal(4, node?.Items.Count);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RandomRoot>();
            registration.Add<RecoveryData>();
        }
    }

    [Fact]
    public async Task ChangeDuringTheSaveIsRecoveredAfterADamagedFile()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<CallbackRoot>());
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        CallbackData data;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Value = 1;
        }

        await control.Store(TestContext.Current.CancellationToken);
        data.Value = 2;
        var files = Directory.GetFiles(scope.JournalDirectory);
        await control.StoreJournal();
        var damagedFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));

        // The change is recorded before the storage file, which does not contain it.
        data.Serialized = () =>
        {
            data.Serialized = null;
            data.Value = 3;
        };
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        Damage(damagedFile);
        control = await scope.Start(x => x.Add<CallbackRoot>());
        Assert.Equal(3, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())?.Value);
    }

    [Theory]
    [InlineData(1)] // Pins the documented limit: the previous file has been deleted, and the location of the new one is lost.
    [InlineData(2)]
    public async Task PreviousStorageFileIsUsedAfterItsReplacementHasBeenLostWithTheJournal(int storageHistoryFiles)
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = storageHistoryFiles, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await SetFirst(1);
        await control.Store(TestContext.Current.CancellationToken);
        await SetFirst(2);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        Damage(Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Last());
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(storageHistoryFiles == 1 ? null : 1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
        Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, "KeepUnlistedFiles.txt"))); // The new file still exists.

        async Task SetFirst(int value)
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    /// <summary>
    /// Creates a scope.
    /// </summary>
    /// <param name="isPartial">Whether the journal is read file by file, so that the changes in the preceding files have already been applied when a file cannot be read.</param>
    private static RecoveryScope CreateScope(bool isPartial)
        => new() { JournalFileLength = isPartial ? 1 : null, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };

    /// <summary>
    /// Tries to save the metadata of a storage, as the background task does periodically.
    /// </summary>
    private static async Task StoreMetadata(IStorage storage)
    {
        await Store("storageCrystal"); // It is saved if it does not require the file that cannot be read.
        Assert.Equal(CrystalResult.NotPrepared, await Store("mapCrystal"));

        Task<CrystalResult> Store(string fieldName)
        {
            var crystal = (IPersistable)storage.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
            return crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
        }
    }

    private static void ReleaseMemory(CrystalControl control)
    {
        var journal = (SimpleJournal)control.Journal!;
        journal.SimpleJournalConfiguration.GetType().GetProperty(nameof(SimpleJournalConfiguration.MaxMemoryCapacity))!.SetValue(journal.SimpleJournalConfiguration, 0);
        typeof(SimpleJournal).GetMethod("LimitMemoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(journal, null);
    }

    private static FileStream Lock(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>
    /// Changes the data several times, and saves each change in a separate journal file.
    /// </summary>
    private static async Task<string[]> AddFiles(RecoveryScope scope, RandomRoot data)
    {
        await scope.StopBackgroundTask(); // Later snapshots would make the files unnecessary.
        await scope.Control.StoreJournal();
        var files = Directory.GetFiles(scope.JournalDirectory).ToHashSet();
        for (var i = data.Value; i < NumberOfChanges; i++)
        {
            await Change(data, i, i + 1);
            await scope.Control.StoreJournal();
        }

        var array = Directory.GetFiles(scope.JournalDirectory).Where(x => !files.Contains(x)).Order(StringComparer.Ordinal).ToArray();
        if (array.Length < NumberOfChanges)
        {// The first change was made before.
            array = [.. files.Order(StringComparer.Ordinal).TakeLast(NumberOfChanges - array.Length), .. array];
        }

        return array;
    }

    private static async Task Change(RandomRoot data, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            data.Value = i + 1;
            Add(data.Items, i);
            StoragePoint<RandomNode> child;
            using (var dataScope = await data.Point.TryLock())
            {
                ChangeNode(dataScope, i);
                child = dataScope.Data!.Child;
            }

            using (var dataScope = await child.TryLock())
            {
                ChangeNode(dataScope, i);
            }
        }

        static void ChangeNode(DataScope<RandomNode> dataScope, int value)
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = value + 1;
            Add(dataScope.Data.Items, value);
        }

        static void Add(RandomItem.GoshujinClass items, int value)
        {
            using (items.LockObject.EnterScope())
            {
                items.Add(new(value) { Value = value, });
            }
        }
    }

    private static async Task AssertData(RandomRoot data, int count)
    {
        var expected = Enumerable.Range(0, count).ToArray();
        Assert.Equal(count, data.Value);
        Assert.Equal(expected, data.Items.Select(x => x.Value).ToArray());
        var node = await data.Point.TryGet();
        for (var i = 0; i < 2; i++)
        {
            Assert.NotNull(node);
            Assert.Equal(count, node.Value);
            Assert.Equal(expected, node.Items.Select(x => x.Value).ToArray());
            node = await node.Child.TryGet();
        }
    }
}
