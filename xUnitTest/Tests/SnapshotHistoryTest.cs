// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the data is kept when <see cref="CrystalConfiguration.NumberOfHistoryFiles"/> is changed.
/// </summary>
public class SnapshotHistoryTest
{
    private const string FileName = $"{nameof(RecoveryData)}.tinyhand";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DataIsKeptWhenTheNumberOfFilesIsChanged(bool hasBackup, bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, HasJournal = hasJournal, HasStorage = false, };
        var value = 0;
        foreach (var number in (int[])[0, 2, 0, 0, 1, 3, 0,])
        {
            scope.NumberOfHistoryFiles = number;
            var control = await scope.Start(x => x.Add<RecoveryData>());
            var data = control.GetCrystal<RecoveryData>().Data;
            Assert.Equal(value, data.First);
            data.First = ++value;
            await control.Store(TestContext.Current.CancellationToken);
            data.First = ++value;
            await scope.Stop();

            // The files of the previous setting must not be loaded later.
            AssertFiles(scope.DataDirectory, number);
            if (hasBackup)
            {
                AssertFiles(scope.BackupDirectory, number);
            }
        }

        static void AssertFiles(string directory, int number)
        {
            var files = Directory.GetFiles(directory, $"{nameof(RecoveryData)}.*").Select(x => Path.GetFileName(x)).ToArray();
            if (number == 0)
            {
                Assert.Equal(FileName, Assert.Single(files));
            }
            else
            {
                Assert.InRange(files.Length, 1, number);
                Assert.DoesNotContain(FileName, files);
            }
        }
    }

    [Fact]
    public async Task ChangesAfterHistoriesAreEnabledAreJournaled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        scope.NumberOfHistoryFiles = 1;
        control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await scope.Crash();

        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal(1, data.First);
        Assert.Equal(2, data.Second);
    }

    [Fact]
    public async Task BackupIsLoadedWhenHistoriesAreEnabled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        File.Delete(Path.Combine(scope.DataDirectory, FileName));

        scope.NumberOfHistoryFiles = 1;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        await scope.Stop();
        var file = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        var backupFile = Assert.Single(scope.GetSnapshots(scope.BackupDirectory, nameof(RecoveryData)));
        Assert.NotEqual(FileName, Path.GetFileName(file));
        Assert.Equal(Path.GetFileName(file), Path.GetFileName(backupFile));
    }

    [Fact]
    public async Task UnreadableFileIsNotReplacedWhenHistoriesAreEnabled()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        scope.NumberOfHistoryFiles = 1;
        var path = Path.Combine(scope.DataDirectory, FileName);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        }

        Assert.Equal(path, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))));
    }
}
