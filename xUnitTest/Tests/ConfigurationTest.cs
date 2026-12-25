// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using CrystalData.Filer;
using CrystalData.Journal;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies how paths, backups, and services are derived from the configurations.
/// </summary>
public class ConfigurationTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobalPathsAreRecoveredFromTheDefaultBackups(bool isCrashed)
    {
        // The paths are relative to DataDirectory.
        await using var scope = new RecoveryScope
        {
            HasJournal = false,
            Options = new()
            {
                GlobalDirectory = new LocalDirectoryConfiguration("global"),
                GlobalStorage = new SimpleStorageConfiguration(new GlobalDirectoryConfiguration("Storage")),
                DefaultBackupDirectory = new LocalDirectoryConfiguration("backup"),
            },
        };
        var data = await Start();
        await scope.Control.Store(TestContext.Current.CancellationToken); // The first snapshot is written to the backup after the main file. The journal requires it.
        data.Value = 1;
        await Modify(data.PointA, 10);
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        // Only the backups are left.
        var globalDirectory = Path.Combine(scope.RootDirectory, "global");
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(globalDirectory, "Data"), "RecoveryPoints.*.th"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(globalDirectory, "Storage"), "Map.*"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(globalDirectory, "Journal")));
        Directory.Delete(globalDirectory, true);

        data = await Start();
        Assert.Equal(1, data.Value);
        Assert.Equal(10, (await data.PointA.TryGet())?.First);
        await scope.Stop();
        var backupFiles = GetFiles(scope.BackupDirectory); // May contain older histories.
        Assert.All(GetFiles(globalDirectory), x => Assert.Contains(x, backupFiles));

        async Task<RecoveryPoints> Start()
        {
            var control = await scope.Start(x =>
            {
                x.Context.SetJournal(new SimpleJournalConfiguration(new GlobalDirectoryConfiguration("Journal"), saveIntervalInMilliseconds: int.MaxValue));
                x.Context.AddCrystal<RecoveryPoints>(new(new GlobalFileConfiguration("Data/"), GlobalStorageConfiguration.Default));
            });
            return control.GetCrystal<RecoveryPoints>().Data;
        }

        async Task Modify(StoragePoint<RecoveryData> point, int value)
        {
            using var lockScope = await point.TryLock(AcquisitionMode.GetOrCreate);
            Assert.True(lockScope.IsValid);
            lockScope.Data.First = value;
        }

        static string[] GetFiles(string directory)
            => Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(directory, x)).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task ConfigurationsAreSavedAndLoaded()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(x =>
        {
            x.Add<RecoveryData>();
            x.Add<RecoveryData2>();
        });
        var crystal = control.GetCrystal<RecoveryData>();
        var original = crystal.CrystalConfiguration;
        var file = new LocalFileConfiguration("config/crystals.tinyhand");
        Assert.Equal(CrystalResult.NotFound, await control.LoadConfigurations(file));
        Assert.Equal(CrystalResult.Success, await control.SaveConfigurations(file));

        crystal.ConfigureFile(new LocalFileConfiguration("data/changed"));
        Assert.Equal(CrystalState.Initial, crystal.State);
        Assert.Equal("data/changed.tinyhand", crystal.CrystalConfiguration.FileConfiguration.Path);
        crystal.Data.First = 1; // The data is retained.
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, "changed"));

        Assert.Equal(CrystalResult.Success, await control.LoadConfigurations(file));
        Assert.Equal(original, crystal.CrystalConfiguration);
        crystal.ConfigureFile(new LocalFileConfiguration("data/changed"));
        control.ResetConfigurations();
        Assert.Equal(original, crystal.CrystalConfiguration);

        var path = Path.Combine(scope.RootDirectory, file.Path);
        await File.WriteAllTextAsync(path, "{invalid", TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.DeserializationFailed, await control.LoadConfigurations(file));
        Assert.Equal(original, crystal.CrystalConfiguration);
    }

    [Fact]
    public async Task ConfigurationsAreNotSavedInAnUnavailableDirectory()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        await File.WriteAllBytesAsync(Path.Combine(scope.RootDirectory, "file"), [], TestContext.Current.CancellationToken);
        var file = new LocalFileConfiguration("file/crystals.tinyhand");
        Assert.True((await control.SaveConfigurations(file)).IsFailure());
        Assert.True((await control.LoadConfigurations(file)).IsFailure());
        Assert.Equal(CrystalState.Prepared, control.GetCrystal<RecoveryData>().State); // Not configured
    }

    [Fact]
    public async Task BackupOfTheStorageIsWrittenToTheGlobalDirectory()
    {
        await using var scope = new RecoveryScope { Options = new() { GlobalDirectory = new LocalDirectoryConfiguration("global"), }, };
        var data = await Start();
        data.PointA.Set(new() { First = 1, });
        await scope.Stop();
        var directory = Path.Combine(scope.RootDirectory, "global");
        Assert.Equal(Directory.GetDirectories(directory).Select(Path.GetFileName).Order(), ["backup", "storage",]);
        Directory.Delete(Path.Combine(directory, "storage"), true);
        data = await Start();
        Assert.Equal(1, (await data.PointA.TryGet())?.First);

        async Task<RecoveryPoints> Start()
        {
            var control = await scope.Start(x => x.Context.AddCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>() with
            {
                StorageConfiguration = new SimpleStorageConfiguration(new GlobalDirectoryConfiguration("storage"), new GlobalDirectoryConfiguration("backup")),
            }));
            return control.GetCrystal<RecoveryPoints>().Data;
        }
    }

    [Fact]
    public async Task CrystalsAreLoadedOnDemand()
    {
        await using var scope = new RecoveryScope();
        await scope.Start(x => x.Add<RecoveryData>());
        await scope.Stop();

        scope.LoadCrystals = false;
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        Assert.Equal(CrystalState.Initial, crystal.State);
        var path = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => control.LoadAllCrystals());
            Assert.Throws<IOException>(() => crystal.Data);
        }

        await control.LoadAllCrystals();
        Assert.Equal(CrystalState.Prepared, crystal.State);
    }

    [Fact]
    public async Task FileNamesAreDerivedFromTheType()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(_ => { });
        AssertPath("dir/RecoveryData.th", null, new(new LocalFileConfiguration("dir/")));
        AssertPath("dir/RecoveryData.tinyhand", "backup/RecoveryData.tinyhand", new(SaveFormat.Utf8, new LocalFileConfiguration("dir/"))
        {
            BackupFileConfiguration = new LocalFileConfiguration("backup/"),
        });
        AssertPath("dir/name.th", "backup/name.th", new(new LocalFileConfiguration("dir/name"))
        {
            BackupFileConfiguration = new LocalFileConfiguration("backup/name"),
        });
        AssertPath("dir/name.ext", null, new(new LocalFileConfiguration("dir/name.ext"))
        {// A backup in the same file is not a backup.
            BackupFileConfiguration = new LocalFileConfiguration("dir/name.ext"),
        });
        AssertPath("RecoveryData.th", null, new(new S3FileConfiguration("bucket", string.Empty)));

        void AssertPath(string path, string? backupPath, CrystalConfiguration configuration)
        {
            var crystal = control.CreateCrystal<RecoveryData>(configuration);
            Assert.Equal(path, crystal.CrystalConfiguration.FileConfiguration.Path);
            Assert.Equal(backupPath, crystal.CrystalConfiguration.BackupFileConfiguration?.Path);
        }
    }

    [Fact]
    public async Task SupplementIsLoadedFromTheBackup()
    {
        await using var scope = new RecoveryScope
        {
            Options = new()
            {
                SupplementFile = new LocalFileConfiguration("main/supplement"),
                BackupSupplementFile = new LocalFileConfiguration("backup/supplement"),
            },
        };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.False(control.CrystalSupplement.IsSupplementLoaded);
        Assert.False(control.CrystalSupplement.IsRip);
        await scope.Stop();

        var path = Path.Combine(scope.RootDirectory, "main", "supplement");
        Assert.Equal(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken), await File.ReadAllBytesAsync(Path.Combine(scope.BackupDirectory, "supplement"), TestContext.Current.CancellationToken));
        await File.WriteAllBytesAsync(path, [0xC1], TestContext.Current.CancellationToken);
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.True(control.CrystalSupplement.IsSupplementLoaded);
        Assert.True(control.CrystalSupplement.IsRip);
        await scope.Stop();

        File.Delete(path);
        File.Delete(Path.Combine(scope.BackupDirectory, "supplement"));
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.False(control.CrystalSupplement.IsSupplementLoaded);
        Assert.True(control.CrystalSupplement.IsRip);
    }

    [Fact]
    public async Task UnavailableServicesAreReported()
    {
        await using var scope = new RecoveryScope();
        Assert.Equal(CrystalResult.NotFound, await scope.TryStart(x => x.Context.SetJournal(new UnknownJournalConfiguration())));
        await scope.Crash(false);

        // The directory cannot be created, because a file exists.
        await File.WriteAllBytesAsync(Path.Combine(scope.RootDirectory, "file"), [], TestContext.Current.CancellationToken);
        Assert.True((await scope.TryStart(x => x.Context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("file/journal"))))).IsFailure());
        await scope.Crash(false);
        Assert.True((await scope.TryStart(x => x.Context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("journal"))
        {
            BackupDirectoryConfiguration = new LocalDirectoryConfiguration("file/journal"),
        }))).IsFailure());
        await scope.Crash(false);

        CrystalConfiguration[] configurations =
        [
            new(new LocalFileConfiguration("file/data")),
            new(new LocalFileConfiguration("data")) { BackupFileConfiguration = new LocalFileConfiguration("file/data"), },
            new(new LocalFileConfiguration("data"), new SimpleStorageConfiguration(new LocalDirectoryConfiguration("file/storage"))),
            new(new LocalFileConfiguration("data"), new SimpleStorageConfiguration(new LocalDirectoryConfiguration("storage"), new LocalDirectoryConfiguration("file/storage"))),
        ];
        foreach (var x in configurations)
        {
            Assert.True((await scope.TryStart(y => y.Context.AddCrystal<RecoveryPoints>(x))).IsFailure());
            await scope.Crash(false);
        }
    }

    [Fact]
    public async Task UnknownTypesAreRejected()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        CrystalControl? unprepared = null;
        scope.Preparing = x =>
        {
            unprepared = x;
            Assert.Throws<InvalidOperationException>(() => x.GetCrystal<RecoveryData>().Data); // Not prepared
        };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Same(control, unprepared);
        Assert.Throws<InvalidOperationException>(() => control.GetCrystal<RecoveryData2>()); // Not registered
        Assert.Throws<InvalidOperationException>(() => control.ResolveFiler(new UnknownFileConfiguration()));
        Assert.Throws<InvalidOperationException>(() => control.ResolveFiler(new UnknownDirectoryConfiguration()));
        Assert.Throws<InvalidOperationException>(() =>
        {
            StorageConfiguration configuration = new UnknownStorageConfiguration();
            control.ResolveStorage(ref configuration);
        });
    }

    [Fact]
    public async Task EmptyServicesDiscardData()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { GlobalStorage = GlobalStorageConfiguration.Default, }, };
        var control = await scope.Start(_ => { });
        StorageConfiguration storageConfiguration = GlobalStorageConfiguration.Default;
        var storage = control.ResolveStorage(ref storageConfiguration); // Recursive
        Assert.Equal(EmptyStorageConfiguration.Default, storageConfiguration);
        Assert.Equal(0, storage.NumberOfHistoryFiles);
        Assert.Equal(0, storage.StorageUsage);
        Assert.NotNull(storage.StorageMap);
        var fileId = 1ul;
        Assert.Equal(CrystalResult.Success, storage.PutAndForget(ref fileId, default));
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, default));
        Assert.True((await storage.GetAsync(ref fileId)).Data.Span.IsEmpty);
        Assert.Equal(CrystalResult.Success, storage.DeleteAndForget(ref fileId));
        Assert.Equal(CrystalResult.Success, await storage.DeleteAsync(ref fileId));
        Assert.Equal(CrystalResult.Success, await storage.DeleteStorageAsync());
        Assert.Equal(CrystalResult.Success, await storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.True(await storage.TestJournal());

        foreach (var filer in (IFiler[])[control.ResolveFiler(EmptyFileConfiguration.Default).RawFiler, control.ResolveFiler(EmptyDirectoryConfiguration.Default).RawFiler])
        {
            Assert.Same(EmptyFiler.Default, filer);
            Assert.True(filer.SupportsPartialWrite);
            Assert.Equal(CrystalResult.Success, filer.WriteAndForget("a", 0, default));
            Assert.Equal(CrystalResult.Success, await filer.WriteAsync("a", 0, default));
            Assert.True((await filer.ReadAsync("a", 0, -1)).Data.Span.IsEmpty);
            Assert.Equal(CrystalResult.Success, filer.DeleteAndForget("a"));
            Assert.Equal(CrystalResult.Success, await filer.DeleteAsync("a"));
            Assert.Equal(CrystalResult.Success, await filer.DeleteDirectoryAsync("a", true));
            Assert.Empty(await filer.ListAsync("a"));
            Assert.Equal(CrystalResult.Success, (await filer.TryListAsync("a")).Result);
            await filer.FlushAsync(false);
        }

        // A crystal without a file keeps the data in memory.
        var crystal = control.CreateCrystal<RecoveryData>(new(EmptyFileConfiguration.Default));
        crystal.Data.First = 1;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.Equal(1, crystal.Data.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrystalWithoutFileIsNotBackedUp(bool hasJournal)
    {
        await using var scope = new RecoveryScope
        {
            HasJournal = hasJournal,
            HasStorage = false,
            Options = new() { DefaultBackupDirectory = new LocalDirectoryConfiguration("backup"), },
        };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryData>();
        Assert.Null(crystal.CrystalConfiguration.BackupFileConfiguration);
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFiles(scope.RootDirectory, $"{nameof(RecoveryData)}.*", SearchOption.AllDirectories));
        Assert.Equal(0, control.CreateCrystal<RecoveryData>(new CrystalConfiguration()).Data.First); // Another crystal of the same type has its own data.

        await scope.Stop();
        control = await scope.Start(Register);
        Assert.Equal(0, control.GetCrystal<RecoveryData>().Data.First);

        static void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<RecoveryData>(new CrystalConfiguration());
    }

    [Fact]
    public async Task DataIsProvidedAsAService()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x =>
        {
            x.Add<RecoveryData>();
            Assert.True(x.Context.TrySetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration(scope.JournalDirectory))));
            Assert.False(x.Context.TrySetJournal(new UnknownJournalConfiguration()));
        });
        Assert.IsType<SimpleJournal>(control.Journal);
        Assert.Same(control.Journal, control.GetCrystal<RecoveryData>().Journal);

        var provider = scope.ServiceProvider;
        ICrystal crystal = control.GetCrystal<RecoveryData>();
        Assert.Same(crystal, provider.GetRequiredService<ICrystal<RecoveryData>>());
        Assert.Same(crystal.Data, provider.GetRequiredService<RecoveryData>());
        Assert.Same(crystal.Data, provider.GetRequiredData<RecoveryData>());
        Assert.Null(provider.GetService<ICrystal<RecoveryData2>>());
        Assert.Null(provider.GetService<RecoveryData2>()); // Not registered
        Assert.True(provider.GetRequiredService<CrystalUnit>().ExaltationOfIntegrality);
    }

    [Fact]
    public async Task DeletedCrystalIsNotSaved()
    {
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("dynamic"));
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, "dynamic"));
        Assert.Single(scope.GetSnapshots(scope.BackupDirectory, "dynamic"));

        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.Equal(CrystalState.Deleted, crystal.State);
        Assert.Equal(CrystalResult.Deleted, await crystal.PrepareAndLoad(false));
        Assert.Equal(0, crystal.Data.First); // Temporary data
        crystal.Data.First = 2;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, "dynamic"));
        Assert.Empty(scope.GetSnapshots(scope.BackupDirectory, "dynamic"));
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));

        await control.DeleteAll();
        Assert.Empty(Directory.GetFiles(scope.DataDirectory));
    }

    [Fact]
    public async Task DirectoryDeletionIsLimited()
    {
        // The parent of DataDirectory also belongs to the test, so that a defect does not delete other files.
        var root = Directory.CreateTempSubdirectory("CrystalData-Deletion-").FullName;
        try
        {
            var dataDirectory = Path.Combine(root, "parent", "data");
            var control = new CrystalUnit.Builder().ConfigureCrystal(context => context.SetCrystalOptions(new CrystalOptions
            {
                DataDirectory = dataDirectory,
                GlobalDirectory = new LocalDirectoryConfiguration("global"),
            })).Build().Context.ServiceProvider.GetRequiredService<CrystalControl>();
            string[] directories = ["local/a", "global/b", "global/c",];
            foreach (var x in directories)
            {
                Directory.CreateDirectory(Path.Combine(dataDirectory, x));
            }

            control.DeleteDirectory(new LocalDirectoryConfiguration("local"));
            control.DeleteDirectory(new GlobalDirectoryConfiguration("b"));
            control.DeleteDirectory(new LocalDirectoryConfiguration("missing"));
            control.DeleteDirectory(new LocalDirectoryConfiguration(string.Empty)); // DataDirectory
            control.DeleteDirectory(new LocalDirectoryConfiguration("..")); // An ancestor
            Assert.Equal([false, false, true], directories.Select(x => Directory.Exists(Path.Combine(dataDirectory, x))));
            Assert.False(Directory.Exists(Path.Combine(dataDirectory, "local")));

            control.DeleteDirectory(new GlobalDirectoryConfiguration(string.Empty));
            Assert.Empty(Directory.GetFileSystemEntries(dataDirectory));
            Assert.True(await control.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            TestHelper.TryDeleteDirectory(root);
        }
    }

    private sealed record UnknownJournalConfiguration : JournalConfiguration;

    private sealed record UnknownFileConfiguration : FileConfiguration
    {
        public override FileConfiguration AppendPath(string suffix) => this;
    }

    private sealed record UnknownDirectoryConfiguration : DirectoryConfiguration
    {
        public override FileConfiguration CombineFile(string file) => EmptyFileConfiguration.Default;

        public override DirectoryConfiguration CombineDirectory(DirectoryConfiguration directory) => this;
    }

    private sealed record UnknownStorageConfiguration() : StorageConfiguration(EmptyDirectoryConfiguration.Default);
}
