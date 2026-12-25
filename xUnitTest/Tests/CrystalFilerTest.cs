// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the results of the filer of a crystal, if its locations or files are not available.
/// </summary>
public class CrystalFilerTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperationsFailUntilTheLocationsArePrepared(bool isBackup)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });
        var filer = new CrystalFiler(control);
        await AssertNotPrepared();

        // The directory cannot be created, because a file exists.
        var blockedPath = Path.Combine(scope.RootDirectory, "blocked");
        await File.WriteAllTextAsync(blockedPath, "file", TestContext.Current.CancellationToken);
        FileConfiguration blocked = new LocalFileConfiguration("blocked/data.th");
        var configuration = isBackup
            ? new CrystalConfiguration(new LocalFileConfiguration("main/data.th")) { BackupFileConfiguration = blocked, NumberOfHistoryFiles = 1, }
            : new CrystalConfiguration(blocked) { NumberOfHistoryFiles = 1, };
        Assert.Equal(CrystalResult.NoAccess, await filer.PrepareAndCheck(CreateParam(control), configuration));
        await AssertNotPrepared();

        File.Delete(blockedPath);
        Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), configuration));
        Assert.Equal(CrystalResult.Success, await Save(filer, 1));
        Assert.Equal(1, (await Load(filer))?.First);
        Assert.Single(Directory.GetFiles(blockedPath));

        async Task AssertNotPrepared()
        {
            Assert.Equal(CrystalResult.NotPrepared, await Save(filer, 1));
            Assert.Equal(CrystalResult.NotPrepared, await filer.LimitNumberOfFiles());
            Assert.Equal(CrystalResult.NotPrepared, await filer.DeleteAll());
            if (!Directory.Exists(Path.Combine(scope.RootDirectory, "main")))
            {
                Assert.Equal(CrystalResult.NotPrepared, (await filer.LoadLatest<RecoveryData>(CreateParam(control), SaveFormat.Binary, default)).Result.Result);
            }
        }
    }

    [Fact]
    public async Task SnapshotThatWasDeletedByAnotherProgramIsSkipped()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });
        var filer = new CrystalFiler(control);
        Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), new(new LocalFileConfiguration("data/data.th")) { NumberOfHistoryFiles = 2, }));
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(CrystalResult.Success, await Save(filer, i));
        }

        Assert.Equal(CrystalResult.Success, await filer.LimitNumberOfFiles());
        var files = scope.GetSnapshots(scope.DataDirectory, "data");
        Assert.Equal(2, files.Length);
        File.Delete(files[1]);
        Assert.Equal(2, (await Load(filer))?.First);
        File.Delete(files[0]);
        Assert.Null(await Load(filer));

        // Files that were added later are also deleted.
        await File.WriteAllBytesAsync(files[0], [1], TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await filer.DeleteAll());
        Assert.Empty(Directory.GetFiles(scope.DataDirectory));
    }

    [Fact]
    public async Task SnapshotsOfAnotherCrystalAreIgnored()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });
        for (var i = 1; i >= 0; i--)
        {// The files "a.a.th" and "a.a.waypoint.th" start with the name of the crystal "a".
            var other = await Create("a.a.th", i);
            Assert.Equal(CrystalResult.Success, await Save(other, 2));
            Assert.Null(await Load(await Create("a.th", 1)));
            var filer = await Create("a.th", 1);
            Assert.Equal(CrystalResult.Success, await Save(filer, 1));
            Assert.Equal(CrystalResult.Success, await filer.LimitNumberOfFiles()); // The snapshot of the other crystal is newer.
            Assert.Equal(1, (await Load(filer))?.First);
            Assert.Equal(CrystalResult.Success, await filer.DeleteAll());
            Assert.Equal(2, (await Load(other))?.First);
            Assert.Equal(CrystalResult.Success, await other.DeleteAll());
        }

        async Task<CrystalFiler> Create(string name, int histories)
        {
            var filer = new CrystalFiler(control);
            Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), new(new LocalFileConfiguration(name)) { NumberOfHistoryFiles = histories, }));
            return filer;
        }
    }

    [Fact]
    public async Task FailedWriteLeavesNoIncompleteFile()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        TornFiler? rawFiler = default;
        scope.Preparing = x => rawFiler = new(x);
        var control = await scope.Start(_ => { });
        var filer = new CrystalFiler(control);
        Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), new(new LocalFileConfiguration(Path.Combine(scope.DataDirectory, "data.th"))) { NumberOfHistoryFiles = 2, }));
        Assert.Equal(CrystalResult.Success, await Save(filer, 1));
        var files = Directory.GetFiles(scope.DataDirectory);

        rawFiler!.Mode = TornFiler.FailureMode.Incomplete;
        Assert.Equal(CrystalResult.FileOperationError, await Save(filer, 2));
        await scope.WaitForFiler();
        Assert.Equal(files, Directory.GetFiles(scope.DataDirectory));

        // The same snapshot is written again, e.g. because the backup is incomplete. The existing file is not deleted.
        rawFiler.Mode = TornFiler.FailureMode.Unchanged;
        Assert.Equal(CrystalResult.FileOperationError, await Save(filer, 1));
        await scope.WaitForFiler();
        rawFiler.Mode = default;
        Assert.Equal(files, Directory.GetFiles(scope.DataDirectory));
        Assert.Equal(1, (await Load(filer))?.First);
    }

    [Fact]
    public async Task SnapshotIsKeptWhenItsBackupIsWrittenLater()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        ControlledFiler? rawFiler = default;
        scope.Preparing = x => rawFiler = new(x, y => y.Path.StartsWith("backup", StringComparison.Ordinal));
        var control = await scope.Start(_ => { });
        var filer = new CrystalFiler(control);
        var configuration = new CrystalConfiguration(new LocalFileConfiguration("data/data.th")) { BackupFileConfiguration = new LocalFileConfiguration("backup/data.th"), NumberOfHistoryFiles = 2, };
        Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), configuration));
        rawFiler!.Continue(ControlledFiler.WriteMode.Reject);
        Assert.Equal(CrystalResult.FileOperationError, await Save(filer, 1));
        rawFiler.Continue(ControlledFiler.WriteMode.Write);
        Assert.Equal(CrystalResult.Success, await Save(filer, 1));
        Assert.Single(Directory.GetFiles(scope.DataDirectory));
        Assert.Single(Directory.GetFiles(scope.BackupDirectory));
    }

    [Fact]
    public async Task SnapshotThatCouldNotBeDeletedIsDeletedLater()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        TornFiler? rawFiler = default;
        scope.Preparing = x => rawFiler = new(x);
        var control = await scope.Start(_ => { });
        var filer = new CrystalFiler(control);
        Assert.Equal(CrystalResult.Success, await filer.PrepareAndCheck(CreateParam(control), new(new LocalFileConfiguration("data/data.th")) { NumberOfHistoryFiles = 1, }));
        Assert.Equal(CrystalResult.Success, await Save(filer, 1));
        rawFiler!.IsReadOnly = true;
        Assert.Equal(CrystalResult.FileOperationError, await filer.DeleteAll());
        rawFiler.IsReadOnly = false;

        // The crystal is used again.
        Assert.Equal(CrystalResult.Success, await Save(filer, 2));
        Assert.Equal(CrystalResult.Success, await filer.LimitNumberOfFiles());
        Assert.Single(Directory.GetFiles(scope.DataDirectory));
        Assert.Equal(2, (await Load(filer))?.First);
    }

    private static PrepareParam CreateParam(CrystalControl control)
        => (PrepareParam)typeof(PrepareParam).GetMethod("NoQuery", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(RecoveryData)).Invoke(null, [control])!;

    private static Task<CrystalResult> Save(CrystalFiler filer, int value)
    {
        var data = TinyhandSerializer.Serialize(new RecoveryData() { First = value, });
        return filer.Save(BytePool.RentedReadOnlyMemory.CreateFrom(data), new((ulong)value, FarmHash.Hash64(data), 0));
    }

    private static async Task<RecoveryData?> Load(CrystalFiler filer)
    {
        var result = await filer.LoadLatest<RecoveryData>(CreateParam(filer.CrystalControl), SaveFormat.Binary, default);
        Assert.Equal(result.Result.Data is null ? CrystalResult.NotFound : CrystalResult.Success, result.Result.Result);
        return result.Result.Data;
    }

    /// <summary>
    /// A local filer whose writes and deletions fail.
    /// </summary>
    private sealed class TornFiler : LocalFiler
    {
        public enum FailureMode
        {
            None,
            Unchanged,
            Incomplete,
        }

        public TornFiler(CrystalControl control)
            : base(control.Root)
        {
            typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);
        }

        public FailureMode Mode { get; set; }

        public bool IsReadOnly { get; set; }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if ((work.Type == FilerWork.WorkType.Write && this.Mode != FailureMode.None) ||
                (work.Type == FilerWork.WorkType.Delete && this.IsReadOnly))
            {
                if (work.Type == FilerWork.WorkType.Write && this.Mode == FailureMode.Incomplete)
                {
                    await File.WriteAllBytesAsync(work.Path, work.WriteData.Memory[..1], cancellationToken);
                }

                typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.FileOperationError);
                return;
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
