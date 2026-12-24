// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the backup of the journal is used when books are lost or damaged.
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
}
