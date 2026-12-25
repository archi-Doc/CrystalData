// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using Arc.Unit;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Supplement;
using CrystalData.UserInterface;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the supplement file is not treated as lost if it cannot be read, and that it matches a journal that has lost its latest records.
/// </summary>
public class SupplementTest
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StartFailsWhileTheFileIsInUse(bool isClean, bool isRestarted)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await (isClean ? scope.Stop() : scope.Crash());

        var path = Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName);
        var content = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        using (Lock(path))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
            Assert.False(scope.Control.IsPrepared);
        }

        if (isRestarted)
        {// The application exits, and is started again.
            await scope.Crash(false);
            await scope.Start(x => x.Add<RecoveryData>());
        }
        else
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        }

        control = scope.Control;
        Assert.Equal((true, isClean), (control.CrystalSupplement.IsSupplementLoaded, control.CrystalSupplement.IsRip));
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // It can be read, but not deleted.
    public async Task StartFailsWhileTheMarkerIsInUse(bool isReadable)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        // If the marker was left, the next crash would be regarded as a clean shutdown.
        var path = Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName + CrystalSupplement.RipSuffix);
        ControlledFiler? filer = default;
        scope.Preparing = isReadable ? x => filer = ControlledFiler.RejectDeletion(x, path) : null;
        using (isReadable ? null : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
            Assert.False(scope.Control.IsPrepared);
        }

        filer?.Continue(ControlledFiler.WriteMode.Write);
        scope.Preparing = null;
        control = scope.Control;
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        Assert.True(control.CrystalSupplement.IsRip);
        Assert.False(File.Exists(path));
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PositionsAreLimitedAfterTheJournalHasLostItsEnd(bool isFailed)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(scope.JournalDirectory);
        for (var i = 2; i <= 20; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
        }

        await control.Store(TestContext.Current.CancellationToken);
        var position = control.Journal!.GetCurrentPosition();
        await scope.Crash();
        foreach (var x in Directory.GetFiles(scope.JournalDirectory).Except(files))
        {
            File.Delete(x);
        }

        if (isFailed)
        {// The limited positions must be saved before new records are added. Otherwise, new records would be regarded as included in the snapshot.
            using (TestHelper.ProtectFile(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName)))
            {
                Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
            }

            Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
            control = scope.Control;
        }
        else
        {
            control = await scope.Start(x => x.Add<RecoveryData>());
        }

        await scope.StopBackgroundTask();
        Assert.Equal(20, control.GetCrystal<RecoveryData>().Data.First);
        for (var i = 1; control.Journal!.GetCurrentPosition() <= position + 100; i++)
        {
            control.GetCrystal<RecoveryData>().Data.Second = i;
        }

        var second = control.GetCrystal<RecoveryData>().Data.Second;
        await scope.Crash(); // The supplement has not been saved since the start.
        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((20, second), (data.First, data.Second));
    }

    [Theory]
    [InlineData(null)] // Both files are intact.
    [InlineData("main")]
    [InlineData("backup")]
    public async Task BackupIsUsedWhileTheFileIsInUse(string? damagedFile)
    {
        await using var scope = new RecoveryScope
        {
            HasStorage = false,
            Options = new()
            {
                SupplementFile = new LocalFileConfiguration("main/supplement"),
                BackupSupplementFile = new LocalFileConfiguration("backup/supplement"),
            },
        };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        if (damagedFile is not null)
        {
            await File.WriteAllBytesAsync(GetPath(damagedFile), [0xC1], TestContext.Current.CancellationToken);
        }

        using (Lock(GetPath(damagedFile == "main" ? "backup" : "main")))
        {// The start fails only if the other file cannot be used.
            Assert.Equal(damagedFile is null ? CrystalResult.Success : CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>()));
        }

        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.True(scope.Control.CrystalSupplement.IsSupplementLoaded);
        Assert.Equal(1, scope.Control.GetCrystal<RecoveryData>().Data.First);

        string GetPath(string directory)
            => Path.Combine(scope.RootDirectory, directory, "supplement");
    }

    [Fact]
    public async Task RequiredDataIsNotReplacedWhileTheFileIsInUse()
    {// Both the snapshot and the information that it was saved are not available.
        var directory = Directory.CreateTempSubdirectory("CrystalData-Supplement-").FullName;
        CrystalControl? control = null;
        try
        {
            control = CreateControl();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(true));
            control.GetCrystal<RecoveryData>().Data.First = 1;
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            var snapshot = Assert.Single(Directory.GetFiles(Path.Combine(directory, "data")));
            File.Move(snapshot, snapshot + ".moved");
            control = CreateControl();
            using (Lock(Path.Combine(directory, CrystalSupplement.DefaultSupplementFileName)))
            {
                Assert.Equal(CrystalResult.FileOperationError, await control.PrepareAndLoad(true));
            }

            Assert.Equal(CrystalResult.NotFound, await control.PrepareAndLoad(true)); // The query aborts.
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            File.Move(snapshot + ".moved", snapshot);
            control = CreateControl();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(true));
            Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        }
        finally
        {
            await control!.StoreAndRip(TestContext.Current.CancellationToken);
            TestHelper.TryDeleteDirectory(directory);
        }

        CrystalControl CreateControl()
        {
            var product = new CrystalUnit.Builder()
                .Configure(context => context.AddSingleton<ICrystalDataQuery, AbortQuery>())
                .ConfigureCrystal(context =>
                {
                    context.SetCrystalOptions(new CrystalOptions { DataDirectory = directory, });
                    context.AddCrystal<RecoveryData>(new CrystalConfiguration(new LocalFileConfiguration("data/value.tinyhand")) { RequiredForLoading = true, });
                }).Build();
            return product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IntactDataIsNotReportedAsLost(bool isSaved, bool isStored)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 20; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
        }

        await scope.Stop();

        // The journal is lost, so the snapshot is saved again at the first position.
        Directory.Delete(scope.JournalDirectory, true);
        control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        if (isSaved)
        {// The next snapshot is ahead of the journal again, but contains all changes.
            crystal.Data.Second = 1;
            Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        if (isStored)
        {// The data is identical to the snapshot, so only its position is saved in the supplement. Later, the journal exceeds the previous one.
            await control.Store(TestContext.Current.CancellationToken);
            var other = control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>());
            for (var i = 1; i <= 100; i++)
            {
                other.Data.Value = i;
            }
        }

        await scope.Crash(!isSaved);

        // Nothing has been lost since then.
        var count = 0;
        scope.Preparing = x =>
        {
            Func<Task> handler = () =>
            {
                count++;
                return Task.CompletedTask;
            };
            var crystal = x.GetCrystal<RecoveryData>();
            crystal.GetType().GetProperty("DataLossHandler")!.SetValue(crystal, handler);
        };
        control = await scope.Start(x => x.Add<RecoveryData>());
        crystal = control.GetCrystal<RecoveryData>();
        Assert.Equal((20, isSaved ? 1 : 0), (crystal.Data.First, crystal.Data.Second));
        Assert.Equal(0, count);
        Assert.False((bool)crystal.GetType().GetProperty("IsOutdated")!.GetValue(crystal)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedFilesAreNotWrittenAgain(bool hasJournal)
    {
        await using var scope = new RecoveryScope
        {
            HasJournal = hasJournal,
            HasStorage = false,
            Options = new()
            {
                SupplementFile = new LocalFileConfiguration("main/supplement"),
                BackupSupplementFile = new LocalFileConfiguration("backup/supplement"),
            },
        };
        var main = Path.Combine(scope.RootDirectory, "main", "supplement");
        var backup = Path.Combine(scope.RootDirectory, "backup", "supplement");
        var time = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await Store();
        await Store(); // The position of the unchanged data is updated.
        Assert.False(await Store());

        control.GetCrystal<RecoveryData>().Data.First = 2;
        Assert.True(await Store());
        await Store();
        Assert.False(await Store());

        // Files that have been deleted or damaged in the meantime are replaced.
        var content = await File.ReadAllBytesAsync(main, TestContext.Current.CancellationToken);
        File.Delete(main);
        Assert.True(await Store());
        await AssertContent();
        var damaged = content.ToArray();
        damaged[^1] ^= 1;
        await File.WriteAllBytesAsync(backup, damaged, TestContext.Current.CancellationToken);
        Assert.True(await Store());
        await AssertContent();
        Assert.False(await Store());

        // The first save of a session, which does not know the files.
        await scope.Stop();
        await File.WriteAllBytesAsync(main, damaged, TestContext.Current.CancellationToken);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.True(await Store());
        Assert.Equal(await File.ReadAllBytesAsync(backup, TestContext.Current.CancellationToken), await File.ReadAllBytesAsync(main, TestContext.Current.CancellationToken));

        async Task<bool> Store()
        {// Returns whether the files were written.
            Array.ForEach([main, backup,], x =>
            {
                if (File.Exists(x))
                {
                    File.SetLastWriteTimeUtc(x, time);
                }
            });
            await control.Store(TestContext.Current.CancellationToken);
            var isWritten = File.GetLastWriteTimeUtc(main) != time;
            Assert.Equal(isWritten, File.GetLastWriteTimeUtc(backup) != time);
            return isWritten;
        }

        async Task AssertContent()
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(main, TestContext.Current.CancellationToken));
            Assert.Equal(content, await File.ReadAllBytesAsync(backup, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task UnresponsiveFileIsWaitedForOnlyOnce()
    {
        UnresponsiveFiler? filer = default;
        await using var scope = new RecoveryScope
        {
            HasJournal = false,
            HasStorage = false,
            Preparing = x => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(x, filer = new(x.Root)),
        };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        await control.Store(TestContext.Current.CancellationToken);
        await control.Store(TestContext.Current.CancellationToken);

        var singleFiler = (ISingleFiler)typeof(CrystalSupplement).GetField("mainFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control.CrystalSupplement)!;
        singleFiler.SetTimeout(TimeSpan.FromMilliseconds(20));
        filer!.Block();
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        filer.Continue();
        await scope.WaitForFiler();
        singleFiler.SetTimeout(Timeout.InfiniteTimeSpan);
        Assert.Equal(0, filer.NumberOfWrites); // The file has not changed, and no write was left in the queue.
        await control.Store(TestContext.Current.CancellationToken);
    }

    private static FileStream Lock(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private sealed class UnresponsiveFiler(ExecutionRoot root) : LocalFiler(root)
    {
        private volatile TaskCompletionSource? gate;
        private int numberOfWrites;

        public int NumberOfWrites => this.numberOfWrites;

        public void Block()
            => this.gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Continue()
            => this.gate!.SetResult();

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (this.gate is { } gate && Path.GetFileName(work.Path) == CrystalSupplement.DefaultSupplementFileName)
            {
                if (work.Type == FilerWork.WorkType.Write)
                {
                    Interlocked.Increment(ref this.numberOfWrites);
                }

                await gate.Task.WaitAsync(cancellationToken);
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }

    private sealed class AbortQuery : ICrystalDataQuery
    {
        public Task<AbortOrContinue> FailedToLoad(FileConfiguration configuration, CrystalResult result)
            => Task.FromResult(AbortOrContinue.Abort);

        public Task<YesOrNo> LoadBackup(string path)
            => Task.FromResult(YesOrNo.Yes);
    }
}
