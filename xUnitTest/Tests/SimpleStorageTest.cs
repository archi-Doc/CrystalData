// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Arc.Collections;
using Arc.Crypto;
using CrystalData;
using CrystalData.Storage;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

public class SimpleStorageTest
{
    [Fact]
    public void Test1()
    {
        var data = new SimpleStorageData();
        var st = TinyhandSerializer.SerializeToString(data);

        var data2 = TinyhandSerializer.DeserializeFromString<SimpleStorageData>(st);
        data.EqualsForTest(data2).IsTrue();

        uint file = 0;
        data.Put(ref file, 1);
        file = 0;
        data.Put(ref file, 333);
        file = 0;
        data.Put(ref file, 4444);
        data.Remove(file);

        st = TinyhandSerializer.SerializeToString(data);
        data2 = TinyhandSerializer.DeserializeFromString<SimpleStorageData>(st);
        data.EqualsForTest(data2).IsTrue();
    }

    [Fact]
    public async Task OperationsFailUntilTheStorageIsPrepared()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(_ => { });
        StorageConfiguration configuration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("storage"));
        var storage = control.ResolveStorage(ref configuration);
        var fileId = 1ul << 32;
        Assert.Equal(typeof(CrystalData.Storage.SimpleStorageData).Namespace, storage.DataType.Namespace);
        Assert.Equal(CrystalResult.NotPrepared, storage.PutAndForget(ref fileId, default));
        Assert.Equal(CrystalResult.NotPrepared, await storage.PutAsync(ref fileId, default));
        Assert.Equal(CrystalResult.NotPrepared, (await storage.GetAsync(ref fileId)).Result);
        Assert.Equal(CrystalResult.NotPrepared, storage.DeleteAndForget(ref fileId));
        Assert.Equal(CrystalResult.NotPrepared, await storage.DeleteAsync(ref fileId));
        Assert.Equal(CrystalResult.NotPrepared, await storage.DeleteStorageAsync());
        Assert.Equal(CrystalResult.NotPrepared, await storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.True(await storage.TestJournal());
        await control.StoreJournal(); // There are no obsolete files.
        Assert.Equal((1ul << 32, 0), (fileId, storage.StorageUsage)); // The file may exist.
        Assert.False(Directory.Exists(scope.StorageDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesAreWrittenToAndDeletedFromBothDirectories(bool isForgotten)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasBackup = true, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var storage = control.GetCrystal<RecoveryPoints>().Storage;
        var data = BytePool.RentedReadOnlyMemory.CreateFrom([1, 2, 3,]);
        ulong fileId = 0;
        Assert.Equal(isForgotten ? CrystalResult.Started : CrystalResult.Success, isForgotten ? storage.PutAndForget(ref fileId, data) : await storage.PutAsync(ref fileId, data));
        await scope.WaitForFiler();
        foreach (var x in (string[])[scope.StorageDirectory, Path.Combine(scope.BackupDirectory, "storage"),])
        {
            Assert.Equal([1, 2, 3,], await File.ReadAllBytesAsync(Assert.Single(scope.GetStorageFiles(x)), TestContext.Current.CancellationToken));
        }

        Assert.Equal(isForgotten ? CrystalResult.Started : CrystalResult.Success, isForgotten ? storage.DeleteAndForget(ref fileId) : await storage.DeleteAsync(ref fileId));
        await scope.WaitForFiler();
        Assert.Empty(scope.GetStorageFiles());
        Assert.Empty(scope.GetStorageFiles(Path.Combine(scope.BackupDirectory, "storage")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileDeletedBeforeItIsWrittenDoesNotRemain(bool hasBackup)
    {// Another thread deletes the file after it has been listed, but before the write operation is in the queue.
        await using var scope = new RecoveryScope { HasJournal = false, HasBackup = hasBackup, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var storage = control.GetCrystal<RecoveryPoints>().Storage;
        InterceptedFiler.Insert(storage).Writing = () =>
        {
            var file = Assert.Single(((ICrystal<SimpleStorageData>)storage.GetType().GetField("storageCrystal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!).Data.GetFileArray());
            var fileId = (ulong)file << 32;
            Assert.Equal(CrystalResult.Started, storage.DeleteAndForget(ref fileId));
        };

        ulong fileId = 0;
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom([1, 2, 3,])));
        await scope.WaitForFiler();
        Assert.Equal(0, storage.StorageUsage);
        Assert.Empty(scope.GetStorageFiles());
        if (hasBackup)
        {
            Assert.Empty(scope.GetStorageFiles(Path.Combine(scope.BackupDirectory, "storage")));
        }
    }

    [Fact]
    public async Task FailureOfTheBackupIsReported()
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasBackgroundTask = false, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => y.Path.Contains("backup", StringComparison.Ordinal) && ControlledFiler.IsStorageFile(y));
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        filer!.Continue(ControlledFiler.WriteMode.Reject);
        ulong fileId = 0;
        Assert.Equal(CrystalResult.FileOperationError, await control.GetCrystal<RecoveryPoints>().Storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom([1,])));
        points.PointA.Set(new() { First = 1, });
        await Assert.ThrowsAsync<IOException>(() => points.PointA.StoreData(StoreMode.StoreOnly));
        filer.Continue(ControlledFiler.WriteMode.Write);
        Assert.True(await points.PointA.StoreData(StoreMode.StoreOnly));
    }

    [Fact]
    public async Task SeparatorIsAddedToTheDirectories()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        for (var i = 1; i <= 2; i++)
        {
            var control = await scope.Start(x => x.Context.AddCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>() with
            {
                StorageConfiguration = new SimpleStorageConfiguration(
                    new LocalDirectoryConfiguration() with { Path = "storage", },
                    new LocalDirectoryConfiguration() with { Path = "backup", }),
            }));
            var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
            Assert.Equal(i == 1 ? null : 1, (await point.TryGet())?.First);
            point.Set(new() { First = 1, });
            await scope.Stop();
            Assert.Single(scope.GetStorageFiles());
            Assert.Single(scope.GetStorageFiles(scope.BackupDirectory));
        }
    }
}
