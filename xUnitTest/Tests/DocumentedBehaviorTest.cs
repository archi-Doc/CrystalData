// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

#pragma warning disable TG056 // Structural must be enabled for it to function correctly.
[TinyhandObject]
public partial class PlainParent
{
    [Key(0)]
    public StoragePoint<RecoveryData> Point { get; set; } = new();
}
#pragma warning restore TG056

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class SerializableItem
{
    [Key(0)]
    [Link(Primary = true, Unique = true, Type = ChainType.Ordered)]
    public partial int Id { get; set; }

    [Key(1)]
    public partial StoragePoint<RecoveryData> Point { get; set; } = new();
}

/// <summary>
/// Verifies statements of the README and the XML comments that no other test covers.
/// </summary>
public class DocumentedBehaviorTest
{
    [Fact]
    public async Task DefaultValuesAreIncludedInTheConfiguration()
    {// ICrystal.CrystalConfiguration
        await using var scope = new RecoveryScope { Options = new() { DefaultBackupDirectory = new LocalDirectoryConfiguration("Backup"), DefaultSaveFormat = SaveFormat.Utf8, }, };
        scope.Preparing = control =>
        {
            var configuration = control.GetCrystal<RecoveryData>().CrystalConfiguration;
            Assert.Equal("Data/RecoveryData.tinyhand", configuration.FileConfiguration.Path);
            Assert.Equal("Backup/Data/RecoveryData.tinyhand", configuration.BackupFileConfiguration?.Path.Replace('\\', '/'));
            Assert.Equal(SaveFormat.Utf8, configuration.SaveFormat);
        };
        await scope.Start(x => x.Context.AddCrystal<RecoveryData>(new(new LocalFileConfiguration("Data/"))));
    }

    [Fact]
    public async Task PointWithoutStorageIsSavedWithTheCrystal()
    {// StoragePoint.StoreData()
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await scope.StopBackgroundTask();
        var crystal = control.GetCrystal<RecoveryPoints>();
        var point = crystal.Data.PointA;
        await control.Store(TestContext.Current.CancellationToken);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints));
        await Set(point, 1);
        Assert.False(point.IsEnabled);
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        Assert.Equal(1, (await point.TryGet())!.First);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotEqual(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
    }

    [Fact]
    public async Task PointOfAnObjectThatIsNotStructuralIsSavedWithTheObject()
    {// README: Classes
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<PlainParent>());
        await Set(control.GetCrystal<PlainParent>().Data.Point, 1);
        Assert.False(control.GetCrystal<PlainParent>().Data.Point.IsEnabled);
        await scope.Stop();
        Assert.Empty(scope.GetStorageFiles());
        control = await scope.Start(x => x.Add<PlainParent>());
        Assert.Equal(1, (await control.GetCrystal<PlainParent>().Data.Point.TryGet())!.First);
    }

    [Fact]
    public async Task PointsOfASerializableCollectionAreNotSavedByTheirCrystal()
    {// README: Manual saves
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<SerializableItem.GoshujinClass>());
        await scope.StopBackgroundTask();
        var crystal = control.GetCrystal<SerializableItem.GoshujinClass>();
        var item = new SerializableItem { Id = 1, };
        using (crystal.Data.LockObject.EnterScope())
        {
            crystal.Data.Add(item);
        }

        await Set(item.Point, 1);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(scope.GetStorageFiles());
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetStorageFiles());
    }

    [Fact]
    public async Task CancellationOfALockIsNotAnException()
    {// StoragePoint.TryGet(), StoragePoint.TryLock()
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        var canceled = new CancellationToken(true);
        Assert.Null(await point.TryGet(TimeSpan.FromSeconds(10), canceled));
        using (var dataScope = await point.TryLock(AcquisitionMode.GetOnly, TimeSpan.FromSeconds(10), canceled))
        {
            Assert.False(dataScope.IsValid);
            Assert.Equal(DataScopeResult.Timeout, dataScope.Result);
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => control.Store(canceled));
        await Assert.ThrowsAsync<OperationCanceledException>(() => control.StoreAndRelease(canceled));
        await Assert.ThrowsAsync<OperationCanceledException>(() => control.GetCrystal<RecoveryPoints>().StoreData(StoreMode.StoreOnly, canceled));
        Assert.Equal(1, (await point.TryGet())!.First);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedDataReturnsIfTheDeletionHasNotBeenSaved(bool isSaved)
    {// StoragePoint.DeleteData()
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.StopBackgroundTask();
        await point.DeleteData();
        await scope.WaitForFiler();
        Assert.Single(scope.GetStorageFiles());
        await scope.Crash(isSaved);
        Assert.Equal(isSaved ? 0 : 1, scope.GetStorageFiles().Length);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(isSaved ? null : 1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
    }

    [Fact]
    public async Task PointsStayClosedAfterACanceledShutdown()
    {// CrystalControl.StoreAndRip()
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Set(point, 1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => control.StoreAndRip(new CancellationToken(true)));
        using (var dataScope = await point.TryLock())
        {
            Assert.Equal(DataScopeResult.Shutdown, dataScope.Result);
        }

        await scope.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForcedReleaseDoesNotWaitForWriters(bool isCrystal)
    {// IPersistable.StoreData(), StoragePoint.StoreData()
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x =>
        {
            x.Add<ReleaseNode>();
            x.Add<ReleaseRoot>();
        });
        var crystal = control.GetCrystal<ReleaseNode>();
        var point = control.GetCrystal<ReleaseRoot>().Data.Node;
        ReleaseNode? node = crystal.Data;
        if (!isCrystal)
        {
            using var dataScope = await point.TryLock();
            node = dataScope.Data;
        }

        using (var writer = node!.Items.TryLock(1, AcquisitionMode.CreateOnly))
        {
            Assert.NotNull(writer);
            if (isCrystal)
            {
                Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
                Assert.NotSame(node, crystal.Data);
            }
            else
            {
                Assert.True(await point.StoreData(StoreMode.ForceRelease));
                Assert.NotSame(node, await point.TryGet());
            }

            writer.Value = 1;
            writer.Commit(); // Too late: the change is lost.
        }

        node = isCrystal ? crystal.Data : await point.TryGet();
        Assert.Equal(0, node!.Items.TryGet(1)!.Value); // Only the new object was saved.
    }

    [Fact]
    public async Task PinnedDataStaysInMemory()
    {// StoragePoint.StoreData(), StoragePoint.PinData()
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        var data = await point.PinData();
        Assert.Equal(0, control.StorageControl.MemoryUsage);
        await Set(point, 1);
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.Same(data, await point.TryGet());
        Assert.Single(scope.GetStorageFiles());
    }

    [Fact]
    public async Task NewerBackupIsOnlyDetectedWithHistoryFiles()
    {// README: Backups
        await using var scope = new RecoveryScope { HasJournal = false, HasBackup = true, HasStorage = false, NumberOfHistoryFiles = 0, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        var path = Path.Combine(scope.DataDirectory, "RecoveryData.tinyhand");
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 2;
        await scope.Stop();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
    }

    [Fact]
    public async Task DataIsNotAccessibleBeforeThePreparation()
    {// CrystalExtensions.GetRequiredData()
        await using var scope = new RecoveryScope();
        scope.Preparing = control =>
        {
            Assert.Throws<InvalidOperationException>(() => control.GetCrystal<RecoveryData>().Data);
            Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredData<RecoveryData>());
            Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<RecoveryData>());
            Assert.Throws<InvalidOperationException>(() => control.GetCrystal<RecoveryData2>());
        };
        await scope.Start(x => x.Add<RecoveryData>());
    }

    private static async Task Set(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }
}
