// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that several crystals can use one storage directory, also after one of them has been deleted.
/// </summary>
public class SharedStorageTest
{
    private const string KeepFilename = "KeepUnlistedFiles.txt";

    [Theory]
    [InlineData("Backslash", false)]
    [InlineData("NoSeparator", false)]
    [InlineData("Relative", false)]
    [InlineData("Relative", true)]
    [InlineData("Dot", false)]
    [InlineData("UpperCase", false)]
    public async Task DirectoryIsSharedIfItsPathIsWrittenDifferently(string spelling, bool isCrashed)
    {
        await using var scope = new RecoveryScope { Options = new() { FilerTimeout = TimeSpan.FromMinutes(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var first = control.GetCrystal<RecoveryPoints>();
        var second = await CreateSecond();
        Assert.Same(first.Storage, second.Storage);
        await SetValue(first.Data.PointA, 1);
        await SetValue(second.Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);
        await SetValue(first.Data.PointB, 3);
        await SetValue(second.Data.PointB, 4);
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        first = control.GetCrystal<RecoveryPoints>();
        second = await CreateSecond();
        Assert.Equal((1, 3), (await GetValue(first.Data.PointA), await GetValue(first.Data.PointB)));
        Assert.Equal((2, 4), (await GetValue(second.Data.PointA), await GetValue(second.Data.PointB)));

        async Task<ICrystal<RecoveryPoints>> CreateSecond()
        {
            var configuration = scope.GetConfiguration<RecoveryPoints>("Second");
            var directory = (LocalDirectoryConfiguration)configuration.StorageConfiguration.DirectoryConfiguration;
            directory = spelling switch
            {
                "Backslash" => new(scope.StorageDirectory + Path.DirectorySeparatorChar),
                "NoSeparator" => directory with { Path = scope.StorageDirectory, }, // For example, it was read from an edited file.
                "Relative" => new("storage"),
                "Dot" => new(Path.Combine(scope.RootDirectory, ".", "storage")),
                _ => OperatingSystem.IsWindows() ? new(scope.StorageDirectory.ToUpperInvariant()) : directory,
            };
            var crystal = control.CreateCrystal<RecoveryPoints>(configuration with
            {
                StorageConfiguration = configuration.StorageConfiguration with { DirectoryConfiguration = directory, },
            });
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
            return crystal;
        }
    }

    [Fact]
    public async Task StoragesAreIdentifiedByTheirLocation()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });

        // Amazon S3: the keys are case-sensitive.
        var s3 = Resolve(new S3DirectoryConfiguration("bucket", "app/storage"));
        Assert.Same(s3, Resolve(new S3DirectoryConfiguration("bucket", "app/storage/")));
        Assert.Same(s3, Resolve(new S3DirectoryConfiguration("bucket", "app/storage") with { Path = "app/storage", }));
        Assert.NotSame(s3, Resolve(new S3DirectoryConfiguration("bucket", "app/Storage")));
        Assert.NotSame(s3, Resolve(new S3DirectoryConfiguration("bucket2", "app/storage")));
        Assert.NotSame(s3, Resolve(new S3DirectoryConfiguration("bucket", "app/storage//")));
        Assert.NotSame(Resolve(new S3DirectoryConfiguration("bucket", string.Empty)), Resolve(new S3DirectoryConfiguration("bucket", string.Empty) with { Path = string.Empty, })); // The keys start with '/', or have no prefix.

        // Local directories
        var local = Resolve(new LocalDirectoryConfiguration("a/storage"));
        Assert.Same(local, Resolve(new LocalDirectoryConfiguration(Path.Combine(scope.RootDirectory, "a", "b", "..", "storage"))));
        Assert.NotSame(local, Resolve(new LocalDirectoryConfiguration("a/storage2")));
        Assert.NotSame(local, Resolve(new LocalDirectoryConfiguration("a")));
        Assert.NotSame(local, s3);
        Assert.Equal(OperatingSystem.IsWindows(), ReferenceEquals(local, Resolve(new LocalDirectoryConfiguration("A/STORAGE"))));

        IStorage Resolve(DirectoryConfiguration directory)
        {
            StorageConfiguration configuration = new SimpleStorageConfiguration(directory);
            return control.ResolveStorage(ref configuration);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataSavedAfterADeletionIsRestored(bool hasBackup)
    {
        await using var scope = new RecoveryScope { HasBackup = hasBackup, };
        var (control, points) = await DeleteCrystalThatSharesTheStorage(scope);
        var usage = control.StorageControl.StorageUsage;
        Assert.Equal(scope.GetStorageFiles().Sum(x => new FileInfo(x).Length), usage); // The deleted files are not counted.
        Assert.True(usage > 0);

        // The data that was in memory is saved again, and new changes are recorded in the journal.
        await SetValue(points.PointB, 5);
        await scope.Crash();
        scope.AgeFiles();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await scope.CleanStorages();
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((1, 5), (await GetValue(points.PointA), await GetValue(points.PointB)));
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename))); // The deleted files are not regarded as lost.
    }

    [Theory]
    [InlineData("Simple")]
    [InlineData("Map")]
    public async Task DeletionIsCompletedWhenTheMetadataCanBeSaved(string name)
    {
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => Path.GetFileName(y.Path).StartsWith($"{name}.", StringComparison.Ordinal));
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await SetValue(points.PointA, 1);
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(second.Data.PointA, 10);
        await control.Store(TestContext.Current.CancellationToken);

        // New changes require the snapshots of the metadata, which were deleted with the directory.
        filer!.Continue(ControlledFiler.WriteMode.Reject);
        Assert.Equal(CrystalResult.FileOperationError, await second.Delete());
        Assert.NotEqual(CrystalState.Deleted, second.State);
        filer.Continue(ControlledFiler.WriteMode.Write);
        Assert.Equal(CrystalResult.Success, await second.Delete());
        await SetValue(points.PointB, 5);
        await scope.Crash();
        scope.Preparing = null;
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((1, 5), (await GetValue(points.PointA), await GetValue(points.PointB)));
    }

    [Fact]
    public async Task LossAfterADeletionIsRecorded()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasBackgroundTask = false, };
        var (control, points) = await DeleteCrystalThatSharesTheStorage(scope);
        var file = Assert.Single(scope.GetStorageFiles());
        await SetValue(points.PointB, 5);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        File.Delete(file);
        points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((null, 5), (await GetValue(points.PointA), await GetValue(points.PointB)));
        Assert.True(File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename)));
    }

    [Fact]
    public async Task DataOfTheDeletedCrystalIsNotSavedAgain()
    {
        await using var scope = new RecoveryScope();
        var (control, _) = await DeleteCrystalThatSharesTheStorage(scope);
        for (var i = 0; i < 2; i++)
        {
            foreach (var x in scope.GetStorageFiles())
            {
                var data = TinyhandSerializer.Deserialize<RecoveryData>(await File.ReadAllBytesAsync(x, TestContext.Current.CancellationToken));
                Assert.NotEqual(10, data?.First);
            }

            await control.StoreAndRelease(TestContext.Current.CancellationToken);
            await scope.WaitForFiler();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedDataIsSavedAfterADeletion(bool isPinned)
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await SetValue(point, 1);
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(second.Data.PointA, 10);
        await control.Store(TestContext.Current.CancellationToken);
        if (isPinned)
        {
            await point.PinData();
            Assert.Equal(CrystalResult.Success, await second.Delete());
        }
        else
        {// The deletion does not wait for the scope.
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            Assert.Equal(CrystalResult.Success, await second.Delete().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }

        // Only the location of the file is recorded, since the data has not been changed.
        for (var i = 0; scope.GetStorageFiles().Length == 0; i++)
        {
            Assert.True(i < 1_000);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, await GetValue(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Theory]
    [InlineData(StoreMode.StoreOnly)]
    [InlineData(StoreMode.TryRelease)]
    public async Task DataThatIsBeingSavedDuringADeletionIsSavedAgain(StoreMode storeMode)
    {
        await using var scope = new RecoveryScope { Options = new() { FilerTimeout = TimeSpan.FromMinutes(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(point, 1);
        await SetValue(second.Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);
        await SetValue(point, 3);

        // The file is written before the directory is deleted, and the save continues after the deletion.
        var filer = SuspendedFiler.Suspend(second.Storage);
        var save = point.StoreData(storeMode);
        await filer.Written.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await second.Delete());
        filer.Continue();
        Assert.True(await save);
        Assert.Single(scope.GetStorageFiles());

        Assert.True(await point.StoreData(StoreMode.TryRelease));
        Assert.Equal(3, await GetValue(point));
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(3, await GetValue(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Fact]
    public async Task DataThatCannotBeSavedAfterADeletionIsSavedLater()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<CallbackRoot>());
        CallbackData data;
        using (var dataScope = await control.GetCrystal<CallbackRoot>().Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Value = 1;
        }

        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        await SetValue(second.Data.PointA, 10);
        await control.Store(TestContext.Current.CancellationToken);
        data.Serialized = () => throw new InvalidOperationException("The data cannot be serialized.");
        Assert.Equal(CrystalResult.Success, await second.Delete()); // The files of both crystals are deleted.
        Assert.Empty(Directory.Exists(scope.StorageDirectory) ? scope.GetStorageFiles() : []);
        data.Serialized = null;
        for (var i = 0; !Directory.Exists(scope.StorageDirectory) || scope.GetStorageFiles().Length == 0; i++)
        {
            Assert.True(i < 1_000);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<CallbackRoot>());
        Assert.Equal(1, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())?.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileDeletedWithAnotherCrystalIsWrittenAgain(bool hasJournal)
    {// The directory is deleted after the file of a point has been written, but before the thread that saves the point has continued.
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var first = control.GetCrystal<RecoveryPoints>();
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(first.Data.PointA, 1);
        await SetValue(second.Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);

        await SetValue(first.Data.PointA, 2);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filer = InterceptedFiler.Insert(first.Storage);
        filer.Written = () =>
        {
            filer.Written = null;
            written.SetResult();
            return deleted.Task;
        };
        var task = first.Data.PointA.StoreData(StoreMode.StoreOnly);
        await written.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await second.Delete());
        deleted.SetResult();
        Assert.True(await task);
        await scope.Stop();
        Assert.Single(scope.GetStorageFiles());
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, await GetValue(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Fact]
    public async Task StorageCanBeUsedAgainAfterTheLastCrystalWasDeleted()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(_ => { });
        var crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        await SetValue(crystal.Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.Equal(0, control.StorageControl.StorageUsage);

        // Nothing is written to the deleted directory.
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.False(Directory.Exists(scope.StorageDirectory));

        // Another crystal uses the same files.
        crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        Assert.Null(await crystal.Data.PointA.TryGet());
        await SetValue(crystal.Data.PointA, 2);
        await scope.Crash();
        control = await scope.Start(_ => { });
        crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        Assert.Equal(2, await GetValue(crystal.Data.PointA));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(scope.GetStorageFiles().Sum(x => new FileInfo(x).Length), control.StorageControl.StorageUsage); // The deleted files are not counted.
    }

    [Fact]
    public async Task DataOfACrystalThatWasDeletedBeforeIsKept()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var first = control.GetCrystal<RecoveryPoints>();
        await SetValue(first.Data.PointA, 1);
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(second.Data.PointA, 2);
        await control.Store(TestContext.Current.CancellationToken);

        // The first crystal is deleted, and uses the storage again before the second one is deleted.
        Assert.Equal(CrystalResult.Success, await first.Delete());
        first.Configure(scope.GetConfiguration<RecoveryPoints>());
        Assert.Equal(CrystalResult.Success, await first.PrepareAndLoad(false));
        await SetValue(first.Data.PointA, 3);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await second.Delete());
        Assert.Equal(3, await GetValue(first.Data.PointA));
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(3, await GetValue(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    [Fact]
    public async Task NoFilesAreLeftIfAllCrystalsAreDeleted()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await SetValue(control.GetCrystal<RecoveryPoints>().Data.PointA, 0);
        for (var i = 1; i < 10; i++)
        {
            await SetValue(control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>(i.ToString())).Data.PointA, i);
        }

        await control.Store(TestContext.Current.CancellationToken);
        await control.DeleteAll();
        await scope.WaitForFiler();
        Assert.False(Directory.Exists(scope.StorageDirectory));
        Assert.Equal(0, control.StorageControl.StorageUsage);
    }

    [Fact]
    public async Task ReplayedDataOfTheDeletedCrystalIsNotSavedAgain()
    {// The data is in memory, although its storage point has not been accessed since the start.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        for (var i = 1; i < 3; i++)
        {
            await SetValue(control.GetCrystal<RecoveryPoints>().Data.PointA, i);
            await SetValue(control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second")).Data.PointA, i);
            if (i == 1)
            {
                await control.Store(TestContext.Current.CancellationToken);
            }
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        Assert.Equal(CrystalResult.Success, await second.PrepareAndLoad(false));
        Assert.Equal(CrystalResult.Success, await second.Delete());
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Single(scope.GetStorageFiles());
        Assert.Equal(2, await GetValue(control.GetCrystal<RecoveryPoints>().Data.PointA));
    }

    /// <summary>
    /// Two crystals use the same storage, and the second one is deleted after everything has been saved.
    /// </summary>
    private static async Task<(CrystalControl Control, RecoveryPoints Points)> DeleteCrystalThatSharesTheStorage(RecoveryScope scope)
    {
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        await SetValue(points.PointA, 1);
        var second = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Second"));
        await SetValue(second.Data.PointA, 10);
        await SetValue(second.Data.PointB, 10);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Equal(3, scope.GetStorageFiles().Length);
        Assert.Equal(CrystalResult.Success, await second.Delete());
        await scope.WaitForFiler();
        Assert.Single(scope.GetStorageFiles());
        return (control, points);
    }

    private static async Task<int?> GetValue(StoragePoint<RecoveryData> point)
        => (await point.TryGet())?.First;

    /// <summary>
    /// Suspends the first save of a storage file after the file has been written.
    /// </summary>
    public class SuspendedFiler : DispatchProxy
    {
        private readonly TaskCompletionSource written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource continued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IFiler filer = default!;

        public Task Written => this.written.Task;

        /// <summary>
        /// Replaces the filer of a storage.
        /// </summary>
        /// <param name="storage">The storage.</param>
        /// <returns>The new filer.</returns>
        public static SuspendedFiler Suspend(IStorage storage)
        {
            var field = storage.GetType().GetField("mainFiler", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var proxy = Create<IFiler, SuspendedFiler>();
            var suspendedFiler = (SuspendedFiler)proxy;
            suspendedFiler.filer = (IFiler)field.GetValue(storage)!;
            field.SetValue(storage, proxy);
            return suspendedFiler;
        }

        public void Continue()
            => this.continued.SetResult();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(this.filer, args);
            return targetMethod.Name == nameof(IFiler.WriteAsync) ? Wait((Task<CrystalResult>)result!) : result;

            async Task<CrystalResult> Wait(Task<CrystalResult> task)
            {
                var result = await task;
                this.written.TrySetResult();
                await this.continued.Task;
                return result;
            }
        }
    }
}
