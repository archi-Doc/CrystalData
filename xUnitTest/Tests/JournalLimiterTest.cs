// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Journal;
using CrystalData.Supplement;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the journal is limited later if a file that is necessary for it is not available, and that no change is lost in the meantime.
/// </summary>
public class JournalLimiterTest : JournalCapacityTestBase
{
    [Fact]
    public async Task FilesAreKeptWhileTheChangesOfOtherCrystalsCannotBeRead()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(x => x.Add<CapacityData>(), false);
        await AddFiles(control, Megabyte / 4);
        var crystal = Create();
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);
        crystal.Data.Value = 2;
        await control.StoreJournal();
        var file = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));
        await AddFiles(control, Megabyte / 4);
        control.GetCrystal<CapacityData>().Data.Value = 1;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Crash();

        // The other crystal is not registered. Its changes must be found before the first files are deleted.
        control = await scope.Start(x => x.Add<CapacityData>(), false);
        await AddFiles(control, Megabyte * 2);
        var position = control.Journal!.GetStartingPosition();
        ReleaseMemory((SimpleJournal)control.Journal);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await control.Store(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await scope.LimitJournal();
            Assert.Equal(position, control.Journal.GetStartingPosition());
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.True(control.Journal.GetStartingPosition() > position);
        Assert.All(files, x => Assert.False(File.Exists(x)));
        Assert.True(File.Exists(file));
        Assert.Equal(2, Create().Data.Value);

        // The changes are saved now.
        await control.Store(TestContext.Current.CancellationToken);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);

        ICrystal<RecoveryData2> Create()
            => control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>());
    }

    [Fact]
    public async Task FilesAreKeptWhileTheReplayOfACrystalIsInterrupted()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 1, JournalFileLength = FileLength, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<CapacityData>());
        var crystal = Create();
        crystal.Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);
        crystal.Data.Value = 2;
        await control.StoreJournal();
        var file = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(files));
        control.GetCrystal<CapacityData>().Data.Value = 1;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Crash();

        control = await scope.Start(x => x.Add<CapacityData>());
        ReleaseMemory((SimpleJournal)control.Journal!);
        crystal = Create();
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await crystal.PrepareAndLoad(false));
        }

        // The application does not try it again for a long time.
        await AddFiles(control, Megabyte * 2);
        await control.Store(TestContext.Current.CancellationToken);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.True(GetSize(control) > Megabyte);
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        Assert.Equal(2, crystal.Data.Value);
        await control.Store(TestContext.Current.CancellationToken);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);

        ICrystal<RecoveryData2> Create()
            => control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>());
    }

    [Fact]
    public async Task DataThatCouldNotBeRestoredIsLoadedInTheBackground()
    {
        await using var scope = new RecoveryScope { JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(Register);
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var position = control.Journal!.GetCurrentPosition();
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 2); // Exists only in the journal.
        await scope.Crash();

        using (new FileStream(Assert.Single(scope.GetStorageFiles()), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            control = await scope.Start(Register);
            await AddFiles(control, Megabyte * 2);
            await WaitForBackgroundSave(control);
            await scope.LimitJournal();
            Assert.InRange(control.Journal!.GetStartingPosition(), 1ul, position);
        }

        // Nobody uses the point. It is loaded and saved before the files are deleted.
        for (var i = 0; GetSize(control) > Megabyte; i++)
        {
            Assert.True(i < 10);
            await scope.LimitJournal();
            await WaitForBackgroundSave(control);
        }

        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal(2, await GetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Fact]
    public async Task FilesAreKeptWhileTheSupplementCannotBeSaved()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 1, JournalFileLength = FileLength, };
        var control = await scope.Start(x => x.Add<CapacityData>(), false);
        await control.Store(TestContext.Current.CancellationToken);
        await AddFiles(control, Megabyte * 2);
        var crystal = control.GetCrystal<CapacityData>();
        crystal.Data.Value = 1;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        var position = control.Journal!.GetStartingPosition();
        using (TestHelper.ProtectFile(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName)))
        {// Without the new position in the supplement, the deleted records would be regarded as lost.
            await scope.LimitJournal();
            Assert.Equal(position, control.Journal.GetStartingPosition());
        }

        await scope.LimitJournal();
        Assert.InRange(GetSize(control), 1, Megabyte);
        await scope.Crash();
        control = await scope.Start(x => x.Add<CapacityData>());
        Assert.Equal(1, control.GetCrystal<CapacityData>().Data.Value);
    }

    [Fact]
    public async Task RecordsOfDataThatCannotBeLoadedDoNotKeepFiles()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 1, JournalFileLength = FileLength, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<CapacityData>());
        Create().Data.Value = 1;
        await AddFiles(control, Megabyte / 4);
        control.GetCrystal<CapacityData>().Data.Value = 1;
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken));
        await scope.Crash();
        await File.WriteAllTextAsync(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData2))), "Damaged", TestContext.Current.CancellationToken);

        // New data is created, so the records of the previous data are not necessary any more.
        control = await scope.Start(x => x.Add<CapacityData>());
        var crystal = Create();
        Assert.Equal(0, crystal.Data.Value);
        await AddFiles(control, Megabyte * 2);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.InRange(GetSize(control), 1, Megabyte);
        crystal.Data.Value = 2;
        await scope.Crash();
        control = await scope.Start(x => x.Add<CapacityData>());
        Assert.Equal(2, Create().Data.Value);

        ICrystal<RecoveryData2> Create()
            => control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>());
    }

    [Fact]
    public async Task ChangesAreRestoredIfTheSupplementWasLostAfterACleanShutdown()
    {
        await using var scope = new RecoveryScope { HasStorage = false, JournalCapacity = 1, JournalFileLength = FileLength, HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await AddFiles(control, Megabyte * 2);
        await scope.Stop();

        // The records after the snapshot have been deleted because of the capacity. They are not regarded as lost, since the shutdown was clean.
        File.Delete(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName));
        control = await scope.Start(Register);
        Assert.True(control.Journal!.GetStartingPosition() > 1);
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await control.GetCrystal<CapacityData>().StoreData(cancellationToken: TestContext.Current.CancellationToken);
        await scope.Crash();
        control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CapacityData>();
            registration.Add<RecoveryData>();
        }
    }

    private static void ReleaseMemory(SimpleJournal journal)
    {// The files are read again when they are necessary.
        journal.SimpleJournalConfiguration.GetType().GetProperty(nameof(SimpleJournalConfiguration.MaxMemoryCapacity))!.SetValue(journal.SimpleJournalConfiguration, 0);
        typeof(SimpleJournal).GetMethod("LimitMemoryUsage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(journal, null);
    }
}
