// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using CrystalData;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that data is saved by the background tasks after temporary failures, and by a shutdown while it is locked.
/// </summary>
public class BackgroundTaskTest
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task ChangesAreSavedAfterTemporaryFailures(bool journal, bool releasesMemory, bool isBlocked)
    {
        await using var scope = new RecoveryScope
        {
            HasJournal = journal,
            JournalSaveInterval = 1_000,
            Options = new()
            {
                SaveDelay = TimeSpan.FromSeconds(1),
                MemoryUsageLimit = releasesMemory ? 1 : CrystalOptions.DefaultMemoryUsageLimit,
                FilerTimeout = TimeSpan.FromSeconds(30), // On a busy machine, a file operation can take longer than the default (3 seconds), which is not a failure of this test.
            },
        };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        points.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await control.StoreJournal();
        await scope.WaitForFiler();
        string[] directories = journal
            ? [scope.DataDirectory, scope.StorageDirectory, scope.JournalDirectory,]
            : [scope.DataDirectory, scope.StorageDirectory,];
        var previous = GetFiles();
        foreach (var x in directories)
        {// Nothing can be written, since the directories are missing (e.g. a disconnected disk), or replaced with files.
            Directory.Move(x, x + "-moved");
            if (isBlocked)
            {
                await File.WriteAllTextAsync(x, string.Empty, TestContext.Current.CancellationToken);
            }
        }

        points.Value = 2;
        using (var dataScope = await points.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 3;
        }

        await Task.Delay(2_500, TestContext.Current.CancellationToken); // The background tasks try to save the changes.
        await scope.WaitForFiler();
        Assert.Equal(3, (await points.PointA.TryGet())!.First);
        foreach (var x in directories)
        {
            File.Delete(x);
            Assert.False(Directory.Exists(x)); // A missing directory is not created again, since new files would not match the files that return.
            Directory.Move(x + "-moved", x);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (!IsSaved())
        {
            await Task.Delay(20, timeout.Token);
        }

        await scope.Crash(false);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal(2, points.Value);
        Assert.Equal(3, (await points.PointA.TryGet())!.First);

        HashSet<string> GetFiles()
            => directories.SelectMany(x => Directory.GetFiles(x, "*", SearchOption.AllDirectories)).ToHashSet();

        bool IsSaved()
        {
            var files = GetFiles();
            files.ExceptWith(previous);
            return files.Any(x => x.StartsWith(scope.DataDirectory, StringComparison.Ordinal)) &&
                files.Any(x => x.StartsWith(scope.StorageDirectory, StringComparison.Ordinal) && Path.GetDirectoryName(x) != scope.StorageDirectory) &&
                (!releasesMemory || control.StorageControl.MemoryUsage == 0) &&
                (journal
                    ? files.Any(x => x.StartsWith(scope.JournalDirectory, StringComparison.Ordinal))
                    : files.Count(x => Path.GetDirectoryName(x) == scope.StorageDirectory) >= 2 && // The index and the map
                        scope.GetFilesInSavedMap().Any(files.Contains)); // The map may have been saved before the new file was written.
        }
    }

    [Fact]
    public async Task LockedDataIsReleasedByForceAtTheShutdown()
    {
        await using var scope = new RecoveryScope { HasStorage = false, Options = new() { TimeoutUntilForcedRelease = TimeSpan.FromMilliseconds(2_500), }, };
        var control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        var items = control.GetCrystal<ReleaseItem.GoshujinClass>().Data;
        using (var writer = items.TryLock(1, AcquisitionMode.CreateOnly))
        {
            Assert.NotNull(writer);
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
        }

        using (var writer = items.TryLock(1, AcquisitionMode.GetOnly))
        {// Not released until the application exits
            Assert.NotNull(writer);
            writer.Value = 3;
            var stopwatch = Stopwatch.StartNew();
            await scope.Stop();
            Assert.InRange(stopwatch.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(9));
        }

        control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        Assert.Equal(2, control.GetCrystal<ReleaseItem.GoshujinClass>().Data.TryGet(1)!.Value);
    }
}
