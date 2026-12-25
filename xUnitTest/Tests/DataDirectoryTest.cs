// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text.RegularExpressions;
using Arc.Collections;
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that an empty local path means <see cref="CrystalOptions.DataDirectory"/> itself, and that the other files in it are kept.
/// </summary>
public class DataDirectoryTest
{
    [Fact]
    public async Task EmptyPathIsListed()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });
        var filer = control.ResolveFiler(new LocalDirectoryConfiguration()).RawFiler;
        foreach (var x in (string[])["a1", "a2/b", "b1",])
        {
            Assert.Equal(CrystalResult.Success, await filer.WriteAsync(x, 0, BytePool.RentedReadOnlyMemory.CreateFrom([1,])));
        }

        Assert.Equal(Directory.GetFileSystemEntries(scope.RootDirectory).Order(), await List(string.Empty));
        Assert.Equal(["a1", "a2",], (await List("a")).Select(Path.GetFileName));
        Assert.Equal([Path.Combine(scope.RootDirectory, "a2", "b"),], await List("a2/"));

        async Task<string[]> List(string path)
        {
            var (result, list) = await filer.TryListAsync(path);
            Assert.Equal(CrystalResult.Success, result);
            return list.Select(x => Path.GetFullPath(x.Path)).Order().ToArray();
        }
    }

    [Fact]
    public async Task EmptyPathIsPrepared()
    {
        var root = Directory.CreateTempSubdirectory("CrystalData-DataDirectory-").FullName;
        try
        {
            var dataDirectory = Path.Combine(root, "data");
            var control = new CrystalUnit.Builder().ConfigureCrystal(context => context.SetCrystalOptions(new CrystalOptions { DataDirectory = dataDirectory, }))
                .Build().Context.ServiceProvider.GetRequiredService<CrystalControl>();

            // A file has the path of the directory, whose parent is writable.
            await File.WriteAllTextAsync(dataDirectory, "file", TestContext.Current.CancellationToken);
            Assert.Null((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalDirectoryConfiguration())).Filer);
            File.Delete(dataDirectory);
            Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalDirectoryConfiguration())).Filer);
            Assert.True(Directory.Exists(dataDirectory));
            Assert.True(await control.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            TestHelper.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task JournalIsReplayed()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<RecoveryData>().Data;
        data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        data.First = 2; // This change exists only in the journal.
        await scope.Crash();
        Assert.NotEmpty(Directory.GetFiles(scope.RootDirectory, "*.incomplete"));

        control = await scope.Start(Register);
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration(), saveIntervalInMilliseconds: int.MaxValue));
            registration.Add<RecoveryData>();
        }
    }

    [Fact]
    public async Task OtherFilesAreKeptWhenTheBackupOfTheStorageIsDeleted()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Context.AddCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>() with
        {// Only the directory of the backup contains other files.
            StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("storage"), new LocalDirectoryConfiguration()),
        }));
        var other = Path.Combine(scope.RootDirectory, "application.txt");
        await File.WriteAllTextAsync(other, "file", TestContext.Current.CancellationToken);
        var crystal = control.GetCrystal<RandomRoot>();
        crystal.Data.Point.Set(new() { Value = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetStorageFiles());
        Assert.Single(GetBackupFiles());
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        await scope.WaitForFiler();
        Assert.False(Directory.Exists(scope.StorageDirectory));
        Assert.Empty(GetBackupFiles());
        Assert.True(File.Exists(other));
        Assert.NotEmpty(Directory.GetFiles(scope.JournalDirectory));

        string[] GetBackupFiles()
            => Directory.GetDirectories(scope.RootDirectory).Where(x => Path.GetFileName(x).Length == 2).SelectMany(Directory.GetFiles).ToArray();
    }

    [Fact]
    public async Task FileThatIsBeingWrittenIsDeletedWithTheStorage()
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackgroundTask = false, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = new(x, y => Regex.IsMatch(y.Path, "^[0-9a-f]{2}/[0-9a-f]{6}$"));
        var control = await scope.Start(x => x.Context.AddCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>() with
        {// The directory contains other files, so they are deleted one by one.
            StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration()),
        }));
        var crystal = control.GetCrystal<RandomRoot>();
        filer!.Block();
        ulong fileId = 0;
        Assert.Equal(CrystalResult.Started, crystal.Storage.PutAndForget(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom([1,])));
        var deletion = crystal.Delete();
        await Task.WhenAny(deletion, Task.Delay(200, TestContext.Current.CancellationToken));
        var isCompleted = deletion.IsCompleted;
        filer.Continue(ControlledFiler.WriteMode.Write);
        Assert.False(isCompleted);
        Assert.Equal(CrystalResult.Success, await deletion);
        await scope.WaitForFiler();
        Assert.DoesNotContain(Directory.GetFiles(scope.RootDirectory, "*", SearchOption.AllDirectories), x => Regex.IsMatch(x, @"[/\\][0-9a-f]{2}[/\\][0-9a-f]{6}$"));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "data/../")]
    public async Task OtherFilesAreKeptWhenTheStorageIsDeleted(bool deleteAll, string storageDirectory)
    {
        await using var scope = new RecoveryScope { HasStorage = false, HasBackup = true, };
        var backup = scope.BackupDirectory;
        var control = await scope.Start(Register);
        await Modify(control);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        var unmanaged = control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>(), true);
        unmanaged.Data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await unmanaged.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        string[] others = ["application.txt", "Map.txt", "Simple.txt", "ab/readme.txt", "abc/123456",];
        others = others.Select(x => Path.Combine(scope.RootDirectory, x)).Concat(others.Select(x => Path.Combine(backup, x))).ToArray();
        foreach (var x in others)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(x)!);
            await File.WriteAllTextAsync(x, "file", TestContext.Current.CancellationToken);
        }

        Assert.All([scope.RootDirectory, backup,], x => Assert.Equal((1, true), CountFiles(x)));

        if (deleteAll)
        {// The journal, the supplement, and unmanaged crystals are kept.
            await control.DeleteAll();
        }
        else
        {
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RandomRoot>().Delete());
        }

        await scope.WaitForFiler();
        Assert.All([scope.RootDirectory, backup,], x => Assert.Equal((0, false), CountFiles(x)));
        Assert.All(others, x => Assert.True(File.Exists(x), x));
        Assert.Equal(["ab",], Directory.GetDirectories(scope.RootDirectory).Select(x => Path.GetFileName(x)!).Where(x => x.Length == 2)); // Empty directories are deleted.
        Assert.True(File.Exists(Path.Combine(scope.RootDirectory, "CrystalData.Supplement")));
        Assert.All([scope.JournalDirectory, scope.JournalBackupDirectory,], x => Assert.NotEmpty(Directory.GetFiles(x)));
        Assert.All([scope.DataDirectory, backup,], x => Assert.Empty(scope.GetSnapshots(x, nameof(RandomRoot))));
        Assert.All([scope.DataDirectory, backup,], x => Assert.Equal(deleteAll ? 0 : 1, scope.GetSnapshots(x, nameof(RecoveryData)).Length));
        Assert.All([scope.DataDirectory, backup,], x => Assert.Single(scope.GetSnapshots(x, nameof(RecoveryData2))));

        void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Context.AddCrystal<RandomRoot>(scope.GetConfiguration<RandomRoot>() with
            {
                StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration(storageDirectory), new LocalDirectoryConfiguration(backup)),
            });
        }

        static async Task Modify(CrystalControl control)
        {
            using var dataScope = await control.GetCrystal<RandomRoot>().Data.Point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 1;
        }

        static (int Files, bool HasMetadata) CountFiles(string directory)
            => (Directory.GetDirectories(directory).Where(x => Path.GetFileName(x).Length == 2).SelectMany(Directory.GetFiles).Count(x => Regex.IsMatch(Path.GetFileName(x), "^[0-9a-f]{6}$")),
            Directory.GetFiles(directory).Any(x => Path.GetFileName(x) is { Length: > 20, } name && (name.StartsWith("Map.") || name.StartsWith("Simple."))));
    }
}
