// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using CrystalData.Journal;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the number of journal files stays small, and that they are not written again more often than necessary.
/// </summary>
public class JournalMergeTest
{
    private const int MergeThreshold = 100; // The number of files at which they are merged.
    private const int FileCount = 5;

    public enum FileState
    {
        Damaged,
        CutOff,
        Missing,
    }

    public enum Location
    {
        Original,
        Main,
        Backup,
    }

    [Theory]
    [InlineData(FileState.Damaged)]
    [InlineData(FileState.CutOff)]
    [InlineData(FileState.Missing)]
    public async Task FilesAroundALostFileAreMerged(FileState state)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        for (var i = 1; i <= 4; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.StoreJournal();
        }

        await scope.Crash();
        var file = Directory.GetFiles(scope.JournalDirectory).Order(StringComparer.Ordinal).ElementAt(2);
        var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        bytes[^1] ^= 1;
        if (state == FileState.Missing)
        {
            File.Delete(file);
        }
        else
        {
            await File.WriteAllBytesAsync(file, state == FileState.CutOff ? bytes[..^1] : bytes, TestContext.Current.CancellationToken);
        }

        control = await scope.Start(x => x.Add<RecoveryData>(), false);
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
        await control.Store(TestContext.Current.CancellationToken); // New changes do not depend on the lost file.
        for (var i = 1; i <= MergeThreshold; i++)
        {
            control.GetCrystal<RecoveryData>().Data.Second = i;
            await control.StoreJournal();
        }

        await scope.WaitForFiler(); // The merged files are deleted in the background.
        Assert.Equal(state != FileState.Missing, File.Exists(file)); // It is not deleted before the records before it are obsolete.
        Assert.InRange(Directory.GetFiles(scope.JournalDirectory).Length, 1, MergeThreshold / 2);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((2, MergeThreshold), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
    }

    [Theory]
    [InlineData(Location.Original)]
    [InlineData(Location.Main)]
    [InlineData(Location.Backup)]
    public async Task FilesAreKeptIfTheyCannotBeMerged(Location failure)
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackup = failure == Location.Backup, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        if (failure == Location.Original)
        {// The files are read again.
            var configuration = ((SimpleJournal)control.Journal!).SimpleJournalConfiguration;
            configuration.GetType().GetProperty(nameof(SimpleJournalConfiguration.MaxMemoryCapacity))!.SetValue(configuration, 0);
        }

        for (var i = 1; i <= FileCount; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.StoreJournal();
        }

        var files = GetFiles(scope.JournalDirectory);
        Assert.Equal(FileCount, files.Length);
        if (failure == Location.Original)
        {
            using (new FileStream(files[2], FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Merge();
            }
        }
        else
        {
            var directory = failure == Location.Main ? scope.JournalDirectory : scope.JournalBackupDirectory;
            Directory.Move(directory, directory + "-moved");
            await File.WriteAllTextAsync(directory, "Blocks the directory", TestContext.Current.CancellationToken);
            await Merge();
            File.Delete(directory);
            Directory.Move(directory + "-moved", directory);
        }

        Assert.Equal(files, GetFiles(scope.JournalDirectory)); // The merged file is not left, either.
        control.GetCrystal<RecoveryData>().Data.Second = 6;
        await control.StoreJournal();
        await Merge();
        var merged = Assert.Single(GetFiles(scope.JournalDirectory));
        if (scope.HasBackup)
        {
            Assert.Equal(Path.GetFileName(merged), Path.GetFileName(Assert.Single(GetFiles(scope.JournalBackupDirectory))));
        }

        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((FileCount, 6), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));

        async Task Merge()
        {
            await control.MergeJournalForTest();
            await scope.WaitForFiler();
        }

        static string[] GetFiles(string directory)
            => Directory.GetFiles(directory).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task MergedFileIsNotWrittenAgainByEachMerge()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>(), false);
        await AddFiles(MergeThreshold);
        var file = Assert.Single(GetFiles());

        // The new files are merged into another one, since they are smaller than the first one.
        await AddFiles(MergeThreshold - 1);
        Assert.Equal(2, GetFiles().Length);
        Assert.Contains(file, GetFiles());

        // Together, the following files are larger than the first one.
        await AddFiles(MergeThreshold - 2);
        Assert.Single(GetFiles());
        Assert.False(File.Exists(file));

        var first = control.GetCrystal<RecoveryData>().Data.First;
        control.GetCrystal<RecoveryData>().Data.Second = 3;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal((first, 3), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));

        async Task AddFiles(int count)
        {
            for (var i = 0; i < count; i++)
            {// The records have the same size.
                var data = control.GetCrystal<RecoveryData>().Data;
                data.First = data.First == 1 ? 2 : 1;
                await control.StoreJournal();
            }

            await scope.WaitForFiler(); // The merged files are deleted in the background.
        }

        string[] GetFiles()
            => Directory.GetFiles(scope.JournalDirectory);
    }
}
