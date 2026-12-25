// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text.RegularExpressions;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the files left by a crash are only deleted if the whole storage could be examined, and that the deletion stops as soon as a loss is found.
/// </summary>
public class InterruptedCleanupTest
{
    private const string KeepFilename = "KeepUnlistedFiles.txt";

    [Theory]
    [InlineData("storage/")]
    [InlineData("storage/xx/")]
    [InlineData("backup/storage/xx/")]
    [InlineData("")] // The directory of one file
    public async Task FilesAreKeptIfADirectoryCannotBeListed(string path)
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasBackgroundTask = false, };
        var files = await CreateUnlistedFiles(scope);
        if (path.Length == 0)
        {
            path = Path.GetRelativePath(scope.RootDirectory, Path.GetDirectoryName(files[0])!) + "/";
        }

        if (path.StartsWith("backup", StringComparison.Ordinal))
        {// The backup is examined if the main file is missing.
            File.Delete(files[0]);
            files = files[1..];
        }

        scope.Preparing = x => _ = new VirtualFiler(x) { UnavailableDirectory = $"{scope.RootDirectory}/{path}", };
        await scope.Start(x => x.Add<RecoveryPoints>());
        await scope.CleanStorages();
        Assert.Equal(files.Order(StringComparer.Ordinal), GetFiles(scope));
        Assert.False(HasKeepFile(scope)); // It is not known whether files have been lost.
        await scope.Crash(false);

        scope.Preparing = null;
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await scope.CleanStorages();
        Assert.True(GetFiles(scope).Length < files.Length);
        Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
        Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointB.TryGet())?.First);
    }

    [Fact]
    public async Task FilesAreKeptIfTheJournalWasLostAndTheDirectoryCannotBeListed()
    {
        await using var scope = new RecoveryScope { HasBackup = true, HasBackgroundTask = false, };
        var files = await CreateUnlistedFiles(scope);
        Directory.Delete(scope.JournalDirectory, true);
        Directory.Delete(scope.JournalBackupDirectory, true);
        scope.Preparing = x => _ = new VirtualFiler(x) { UnavailableDirectory = scope.StorageDirectory + "/", };
        await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.True(HasKeepFile(scope));
        await scope.Crash(false);
        Assert.True(File.Exists(Path.Combine(scope.BackupDirectory, "storage", KeepFilename))); // The backup can replace the directory.
        scope.Preparing = null;
        await scope.Start(x => x.Add<RecoveryPoints>());
        await scope.CleanStorages();
        Assert.Equal(files.Order(StringComparer.Ordinal), GetFiles(scope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesInTheBackupAreKeptIfTheMainDirectoryIsLost(bool isJournalLostBefore)
    {// The locations of the latest files were recorded in the journal, which has been lost.
        await using var scope = new RecoveryScope { HasBackup = true, HasBackgroundTask = false, };
        var backupDirectory = Path.Combine(scope.BackupDirectory, "storage");
        await CreateUnlistedFiles(scope);
        var files = scope.GetStorageFiles(backupDirectory);
        Assert.Equal(4, files.Length);
        Directory.Delete(scope.JournalDirectory, true);
        Directory.Delete(scope.JournalBackupDirectory, true);
        if (isJournalLostBefore)
        {
            await StartAndCrash();
        }

        Directory.Delete(scope.StorageDirectory, true);
        await StartAndCrash();
        await StartAndCrash();
        Assert.Subset(scope.GetStorageFiles(backupDirectory).ToHashSet(), files.ToHashSet());

        // The user does not need them.
        File.Delete(Path.Combine(scope.StorageDirectory, KeepFilename));
        File.Delete(Path.Combine(backupDirectory, KeepFilename));
        await StartAndCrash();
        Assert.Equal(2, scope.GetStorageFiles(backupDirectory).Length);

        async Task StartAndCrash()
        {
            scope.AgeFiles();
            var control = await scope.Start(x => x.Add<RecoveryPoints>());
            await scope.CleanStorages();
            Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
            Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointB.TryGet())?.First);
            (await control.GetCrystal<RecoveryPoints>().Data.PointB.TryGet())!.Second++; // Otherwise, there is no journal.
            await scope.Crash();
        }
    }

    [Fact]
    public async Task LostFileIsFoundBeforeOtherFilesAreDeleted()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasBackgroundTask = false, };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var items = control.GetCrystal<RandomRoot>().Data.Items;
        using (items.LockObject.EnterScope())
        {
            for (var i = 0; i < 10; i++)
            {
                items.Add(new(i));
                items.IdChain.FindFirst(i)!.Point.Set(new() { Value = 1, });
            }
        }

        await control.Store(TestContext.Current.CancellationToken);
        var point = items.IdChain.FindFirst(0)!.Point;
        point.Set(new() { Value = 2, });
        Assert.True(await point.StoreData(StoreMode.StoreOnly));
        await scope.Crash(false);
        scope.AgeFiles();

        // The files in the metadata are not sorted, while the directories are examined in order.
        var listed = scope.GetFilesInSavedMap();
        Assert.Equal(10, listed.Length);
        File.Delete(listed.Where((x, i) => listed.Take(i).Any(y => string.CompareOrdinal(y, x) > 0)).Last());
        var files = GetFiles(scope);
        Assert.Equal(10, files.Length);
        await scope.Start(x => x.Add<RandomRoot>());
        await scope.CleanStorages();
        Assert.Equal(files, GetFiles(scope));
        Assert.True(HasKeepFile(scope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManyFilesAreDeletedInSeveralSteps(bool isLost)
    {
        const int Count = 1_050;
        await using var scope = new RecoveryScope { HasBackgroundTask = false, };
        await CreateUnlistedFiles(scope);
        Directory.CreateDirectory(Path.Combine(scope.StorageDirectory, "00"));
        VirtualFiler? filer = default;
        scope.Preparing = x => filer = new(x) { NumberOfFiles = Count, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await (Task)typeof(CrystalControl).GetMethod("CleanStorages", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [TimeSpan.MaxValue])!;
        await scope.WaitForFiler();
        var remaining = filer!.NumberOfFiles;
        Assert.InRange(remaining, 1, Count - 900); // 1,000 files per step
        if (isLost)
        {// The loss is found while the files are being deleted.
            Array.ForEach(GetFiles(scope), File.Delete);
            Assert.Null(await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet());
        }

        await scope.CleanStorages();
        Assert.Equal(isLost ? remaining : 0, filer.NumberOfFiles);
        Assert.Equal(isLost, HasKeepFile(scope));
        Assert.Equal(isLost ? 0 : 2, GetFiles(scope).Length);
    }

    /// <summary>
    /// Creates two files that are listed in the metadata, and two that are not listed, and changes their time, as if the session had ended long ago.
    /// </summary>
    private static async Task<string[]> CreateUnlistedFiles(RecoveryScope scope)
    {
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var points = control.GetCrystal<RecoveryPoints>().Data;
        points.PointA.Set(new() { First = 1, });
        points.PointB.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        foreach (var x in (StoragePoint<RecoveryData>[])[points.PointA, points.PointB,])
        {
            x.Set(new() { First = 2, });
            Assert.True(await x.StoreData(StoreMode.StoreOnly));
        }

        await scope.Crash(false);
        scope.AgeFiles();
        var listed = scope.GetFilesInSavedMap().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, listed.Length);
        Assert.Equal(4, GetFiles(scope).Length);
        return [.. listed, .. GetFiles(scope).Except(listed),];
    }

    private static string[] GetFiles(RecoveryScope scope)
        => scope.GetStorageFiles().Order(StringComparer.Ordinal).ToArray();

    private static bool HasKeepFile(RecoveryScope scope)
        => File.Exists(Path.Combine(scope.StorageDirectory, KeepFilename));

    /// <summary>
    /// Changes the results of listing the directories.
    /// </summary>
    private sealed class VirtualFiler : LocalFiler
    {
        private readonly HashSet<string> files = [];

        public VirtualFiler(CrystalControl control)
            : base(control.Root)
        {
            typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);
        }

        /// <summary>
        /// Gets the number of old files that are added to the list of the directory 00, and have not been deleted.
        /// </summary>
        public int NumberOfFiles
        {
            get => this.files.Count;
            init => this.files = Enumerable.Range(1, value).Select(x => $"00/{x:x6}").ToHashSet();
        }

        /// <summary>
        /// Gets the directory that cannot be listed. Its last part can be xx, which stands for all directories of data files.
        /// </summary>
        public string? UnavailableDirectory { get; init; }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            await base.ProcessJobAsync(work, cancellationToken);
            lock (this.files)
            {
                if (work.Type == FilerWork.WorkType.Delete)
                {
                    this.files.Remove(work.Path[Math.Max(work.Path.Length - 9, 0)..]);
                }
                else if (work.Type == FilerWork.WorkType.List)
                {
                    var list = (List<PathInformation>)work.OutputObject!;
                    if (this.UnavailableDirectory is { } directory &&
                        (StorageHelper.EndsWithSlashInsensitive(work.Path, directory) || StorageHelper.EndsWithSlashInsensitive(Regex.Replace(work.Path, "/[0-9a-f]{2}/$", "/xx/"), directory)))
                    {
                        typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.FileOperationError);
                        list.Clear();
                    }
                    else if (work.Path.EndsWith("/00/", StringComparison.Ordinal))
                    {
                        list.AddRange(this.files.Select(x => new PathInformation(x, 1, DateTime.UtcNow - TimeSpan.FromDays(100))));
                    }
                }
            }
        }
    }
}
