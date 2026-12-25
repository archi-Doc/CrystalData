// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Journal;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the backup of the journal is used when books are lost or damaged, and that each copy is written even if the other one fails.
/// </summary>
public class JournalBackupTest
{
    private const int BookCount = 4;

    [Fact]
    public async Task LostDirectoryIsRestored()
    {
        await using var scope = await CreateBooks();
        var files = GetFiles(scope.JournalBackupDirectory);
        Directory.Delete(scope.JournalDirectory, true);

        await AssertRecovered(scope);
        Assert.Equal(files, GetFiles(scope.JournalDirectory)[..files.Length]);
        await scope.Stop();

        // The journal continues from the restored position.
        await AssertRecovered(scope);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(BookCount - 1)]
    public async Task LostBookIsRestored(int index)
    {
        await using var scope = await CreateBooks();
        File.Delete(Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ElementAt(index));
        await AssertRecovered(scope);
        Assert.Equal(GetFiles(scope.JournalBackupDirectory), GetFiles(scope.JournalDirectory));
    }

    [Fact]
    public async Task StartFailsUntilALostBookCanBeRestored()
    {
        await using var scope = await CreateBooks();
        File.Delete(Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ElementAt(1));
        ControlledFiler? filer = default;
        scope.Preparing = x =>
        {
            filer = new(x, y => y.Path.StartsWith(scope.JournalDirectory, StringComparison.Ordinal));
            filer.Continue(ControlledFiler.WriteMode.Reject);
        };
        Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        filer!.Continue(ControlledFiler.WriteMode.Write);
        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal(BookCount, scope.Control.GetCrystal<RecoveryData>().Data.First);
        Assert.Equal(GetFiles(scope.JournalBackupDirectory), GetFiles(scope.JournalDirectory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedBookIsReadFromTheBackup(bool isTruncated)
    {
        await using var scope = await CreateBooks();
        foreach (var x in Directory.GetFiles(scope.JournalDirectory))
        {
            var bytes = await File.ReadAllBytesAsync(x, TestContext.Current.CancellationToken);
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(x, isTruncated ? bytes[..^1] : bytes, TestContext.Current.CancellationToken);
        }

        await AssertRecovered(scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastBookWithCompletePagesIsReadFromTheBackup(bool isLocked)
    {// Without a backup, a damaged file of this length has not been written completely.
        const int PageSize = 4_096;
        await using var scope = new RecoveryScope { HasBackup = true, HasStorage = false, };
        var control = await scope.Start(x => x.Add<DeletionData>(), false);
        var data = control.GetCrystal<DeletionData>().Data;
        data.Text = new('a', 1_000);
        await control.StoreJournal();
        var book = Assert.Single(Directory.GetFiles(scope.JournalDirectory));
        var text = new string('b', 1_000 + PageSize - (int)new FileInfo(book).Length);
        data.Text = text;
        await scope.Crash();
        book = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except([book]));
        Assert.Equal(PageSize, new FileInfo(book).Length);

        var backup = Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(book));
        if (!isLocked)
        {
            await File.WriteAllBytesAsync(book, new byte[PageSize], TestContext.Current.CancellationToken);
        }

        using (isLocked ? new FileStream(book, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            control = await scope.Start(x => x.Add<DeletionData>(), false);
        }

        await scope.WaitForFiler();
        Assert.Equal(text, control.GetCrystal<DeletionData>().Data.Text);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task DamagedBackupIsNotRestored()
    {
        await using var scope = await CreateBooks();
        var path = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).Last();
        File.Delete(path);
        path = Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(path));
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        // The records in the other books are applied.
        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(BookCount - 1, control.GetCrystal<RecoveryData>().Data.First);
        Assert.False(File.Exists(Path.Combine(scope.JournalDirectory, Path.GetFileName(path))));
    }

    [Fact]
    public async Task SaveFailsIfABookCannotBeCopied()
    {
        await using var scope = await CreateBooks();
        File.Delete(Directory.GetFiles(scope.JournalBackupDirectory).Order(StringComparer.Ordinal).First());
        scope.HasBackgroundTask = false;
        await AssertRecovered(scope, async x =>
        {
            ReleaseMemory(x);
            typeof(SimpleJournal).GetMethod("LimitMemoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(x.Journal, null);
            using (new FileStream(Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).First(), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() => x.Store(TestContext.Current.CancellationToken));
            }

            await x.Store(TestContext.Current.CancellationToken);
        });
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));
    }

    [Fact]
    public async Task ObsoleteBooksAreNotCopiedToANewBackup()
    {
        await using var scope = await CreateBooks();
        await AssertRecovered(scope);
        await scope.Stop();
        var files = GetFiles(scope.JournalDirectory);
        Directory.Delete(scope.JournalBackupDirectory, true);

        // All changes of the previous session have been saved.
        await AssertRecovered(scope);
        scope.Control.GetCrystal<RecoveryData>().Data.Second = 5;
        await scope.Crash();
        Assert.Equal(GetFiles(scope.JournalDirectory).Except(files), GetFiles(scope.JournalBackupDirectory));
        Directory.Delete(scope.JournalDirectory, true);
        await AssertRecovered(scope);
        Assert.Equal(5, scope.Control.GetCrystal<RecoveryData>().Data.Second);
    }

    [Fact]
    public async Task MergedBooksAreNotRestored()
    {
        await using var scope = await CreateBooks();
        var files = Directory.GetFiles(scope.JournalBackupDirectory).ToDictionary(x => x, File.ReadAllBytes);
        await AssertRecovered(scope, x => x.MergeJournalForTest());
        await scope.Stop();
        Assert.DoesNotContain(files.Keys, File.Exists);

        // The deletion of the merged books was not completed in the backup directory.
        foreach (var x in files)
        {
            await File.WriteAllBytesAsync(x.Key, x.Value, TestContext.Current.CancellationToken);
        }

        await AssertRecovered(scope);
        Assert.DoesNotContain(files.Keys, x => File.Exists(Path.Combine(scope.JournalDirectory, Path.GetFileName(x))));
    }

    [Theory]
    [InlineData(1)] // The process ended before the backup of the last book was written.
    [InlineData(BookCount)] // The backup is new.
    public async Task MissingBackupIsWrittenAfterTheNextStart(int numberOfFiles)
    {
        await using var scope = await CreateBooks();
        foreach (var x in Directory.GetFiles(scope.JournalBackupDirectory).Order(StringComparer.Ordinal).TakeLast(numberOfFiles))
        {
            File.Delete(x);
        }

        await AssertRecovered(scope, async x =>
        {
            x.GetCrystal<RecoveryData>().Data.Second = 5;
            await x.StoreJournal();
        });
        await scope.Crash(false);
        Assert.Equal(BookCount + 1, Directory.GetFiles(scope.JournalDirectory).Length);
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));

        Directory.Delete(scope.JournalDirectory, true);
        await AssertRecovered(scope);
        Assert.Equal(5, scope.Control.GetCrystal<RecoveryData>().Data.Second);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task InterruptedMergeDoesNotRemoveTheBackup(int numberOfLostOriginals)
    {
        await using var scope = await CreateBooks();
        var originals = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToDictionary(x => Path.GetFileName(x), File.ReadAllBytes);
        await AssertRecovered(scope, x => x.MergeJournalForTest());
        await scope.Crash(false);
        var merged = Path.GetFileName(Assert.Single(Directory.GetFiles(scope.JournalDirectory)));
        Assert.Equal([merged], GetFiles(scope.JournalBackupDirectory));

        // The process ended after the merged book was written, and before its backup was written: the originals exist in both directories.
        File.Delete(Path.Combine(scope.JournalBackupDirectory, merged));
        foreach (var x in originals.Skip(numberOfLostOriginals))
        {
            await File.WriteAllBytesAsync(Path.Combine(scope.JournalDirectory, x.Key), x.Value, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(scope.JournalBackupDirectory, x.Key), x.Value, TestContext.Current.CancellationToken);
        }

        await AssertRecovered(scope, x => x.StoreJournal());
        await scope.Crash(false);
        Assert.Equal(numberOfLostOriginals == 0 ? [.. originals.Keys] : [merged], GetFiles(scope.JournalDirectory));
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));

        Directory.Delete(scope.JournalDirectory, true);
        await AssertRecovered(scope);
    }

    [Fact]
    public async Task DamagedBookDoesNotPreventTheBackupOfTheOthers()
    {
        await using var scope = await CreateBooks();
        var files = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
        await File.WriteAllBytesAsync(files[1], new byte[new FileInfo(files[1]).Length], TestContext.Current.CancellationToken);
        foreach (var x in files.Skip(1))
        {
            File.Delete(Path.Combine(scope.JournalBackupDirectory, Path.GetFileName(x)));
        }

        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        Assert.Equal(GetFiles(scope.JournalDirectory).Except([Path.GetFileName(files[1])]), GetFiles(scope.JournalBackupDirectory));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CopyIsWrittenWhileTheOtherOneFails(bool isMainOffline, bool isReleased)
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.StoreJournal();
        if (isReleased)
        {// The records are read from the main files when the backup is available again.
            ReleaseMemory(control);
        }

        var (online, offline) = isMainOffline ? (scope.JournalBackupDirectory, scope.JournalDirectory) : (scope.JournalDirectory, scope.JournalBackupDirectory);
        Directory.Move(offline, offline + "-offline");
        await File.WriteAllTextAsync(offline, "Not a directory", TestContext.Current.CancellationToken);
        for (var i = 2; i <= BookCount; i++)
        {
            data.First = i;
            await control.StoreJournal();
            Assert.Equal(i, Directory.GetFiles(online).Length);
            if (isReleased)
            {
                Assert.Equal(0, typeof(SimpleJournal).GetField("memoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control.Journal));
            }
        }

        // A save succeeds only if both copies are complete.
        await scope.CopyTo("incomplete");
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        File.Delete(offline);
        Directory.Move(offline + "-offline", offline);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(GetFiles(online), GetFiles(offline));

        // The process ended before the directory was available again.
        await scope.Crash();
        scope.RestoreFrom("incomplete");
        File.Delete(offline);
        Directory.Move(offline + "-offline", offline);
        await AssertRecovered(scope, x => x.StoreJournal());
        Assert.Equal(GetFiles(online), GetFiles(offline));
    }

    [Fact]
    public async Task NewBooksAreWrittenToTheBackupWhileTheMainFilesCannotBeCopied()
    {
        await using var scope = await CreateBooks();
        Array.ForEach(Directory.GetFiles(scope.JournalBackupDirectory), File.Delete);
        await AssertRecovered(scope, async x =>
        {// The main directory is not available any more before its files have been copied.
            ReleaseMemory(x);
            typeof(SimpleJournal).GetMethod("LimitMemoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(x.Journal, null);
            Directory.Move(scope.JournalDirectory, scope.JournalDirectory + "-offline");
            await File.WriteAllTextAsync(scope.JournalDirectory, "Not a directory", TestContext.Current.CancellationToken);
            x.GetCrystal<RecoveryData>().Data.Second = 5;
            await x.StoreJournal();
        });

        Assert.Single(GetFiles(scope.JournalBackupDirectory));
        await scope.Crash(false);
        File.Delete(scope.JournalDirectory);
        Directory.Move(scope.JournalDirectory + "-offline", scope.JournalDirectory);
        await AssertRecovered(scope, x => x.StoreJournal());
        Assert.Equal(5, scope.Control.GetCrystal<RecoveryData>().Data.Second);
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));
    }

    [Fact]
    public async Task ChangesOfStoragePointsAreKeptWhileTheBackupFails()
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await SetPoint(1);
        await control.Store(TestContext.Current.CancellationToken);

        // Storage files are not saved without their backup, so the changes exist only in the journal.
        Directory.Delete(scope.BackupDirectory, true);
        await File.WriteAllTextAsync(scope.BackupDirectory, "Not a directory", TestContext.Current.CancellationToken);
        for (var i = 2; i <= BookCount; i++)
        {
            await SetPoint(i);
            await control.StoreJournal();
        }

        await scope.Crash();
        File.Delete(scope.BackupDirectory);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(BookCount, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);

        async Task SetPoint(int value)
        {
            using var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    [Fact]
    public async Task MainFilesAreWrittenInTheBackgroundWhileTheBackupDoesNotRespond()
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasStorage = false, JournalSaveInterval = 1_000, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var filer = BlockedFiler.Block(control);
        try
        {
            for (var i = 1; i <= 2; i++)
            {
                control.GetCrystal<RecoveryData>().Data.First = i;
                await WaitUntil(() => Directory.GetFiles(scope.JournalDirectory).Length == i);
            }

            Assert.Empty(Directory.GetFiles(scope.JournalBackupDirectory));
        }
        finally
        {
            filer.Release();
        }

        await WaitUntil(() => Directory.GetFiles(scope.JournalBackupDirectory).Length == 2);
        await scope.Stop();
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));
    }

    private static void ReleaseMemory(CrystalControl control)
    {
        var configuration = ((SimpleJournal)control.Journal!).SimpleJournalConfiguration;
        configuration.GetType().GetProperty(nameof(SimpleJournalConfiguration.MaxMemoryCapacity))!.SetValue(configuration, 0);
    }

    private static async Task<RecoveryScope> CreateBooks()
    {
        var scope = new RecoveryScope { HasBackup = true, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        for (var i = 1; i <= BookCount; i++)
        {
            data.First = i;
            await control.StoreJournal();
        }

        await scope.Crash(false);
        Assert.Equal(BookCount, Directory.GetFiles(scope.JournalDirectory).Length);
        Assert.Equal(GetFiles(scope.JournalDirectory), GetFiles(scope.JournalBackupDirectory));
        return scope;
    }

    private static async Task AssertRecovered(RecoveryScope scope, Func<CrystalControl, Task>? action = null)
    {
        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(BookCount, control.GetCrystal<RecoveryData>().Data.First);
        if (action is not null)
        {
            await action(control);
        }
    }

    private static string?[] GetFiles(string directory)
        => Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Delays the writes, as a network share that does not respond.
    /// </summary>
    public class BlockedFiler : DispatchProxy
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IFiler filer = default!;

        /// <summary>
        /// Replaces the filer of the journal backup.
        /// </summary>
        /// <param name="control">The control.</param>
        /// <returns>The new filer.</returns>
        public static BlockedFiler Block(CrystalControl control)
        {
            var field = typeof(SimpleJournal).GetField("backupFiler", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var proxy = Create<IFiler, BlockedFiler>();
            var blockedFiler = (BlockedFiler)proxy;
            blockedFiler.filer = (IFiler)field.GetValue(control.Journal)!;
            field.SetValue(control.Journal, proxy);
            return blockedFiler;
        }

        public void Release()
            => this.completion.SetResult();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod!.Name == nameof(IFiler.WriteAsync) ? Write() : targetMethod.Invoke(this.filer, args);

            async Task<CrystalResult> Write()
            {
                await this.completion.Task;
                return await (Task<CrystalResult>)targetMethod.Invoke(this.filer, args)!;
            }
        }
    }
}
