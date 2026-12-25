// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Runtime.CompilerServices;
using Arc.Threading;
using CrystalData;
using CrystalData.UserInterface;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class DeletionData
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public partial string? Text { get; set; }

    [Key(2)]
    public partial RecoveryData? Child { get; set; }

    [Key(3, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ReleaseItem.GoshujinClass items = new();
}

/// <summary>
/// Verifies that a deleted crystal does not affect the other crystals and the next start, and that it is detached from the control.
/// </summary>
public class CrystalDeletionTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task DeletedRequiredCrystalStartsWithNewData()
    {
        var query = new TestQuery(AbortOrContinue.Abort);
        await using var scope = new RecoveryScope { HasStorage = false, UseQuery = true, Preparing = query.Register, };
        var control = await scope.Start(Register);
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        await scope.Stop();
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));

        control = await scope.Start(Register);
        Assert.Equal(0, control.GetCrystal<RecoveryData>().Data.First);
        Assert.Empty(query.Failures); // The data was deleted on purpose.

        // A lost file is still detected.
        control.GetCrystal<RecoveryData>().Data.First = 2;
        await scope.Stop();
        File.Delete(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))));
        Assert.Equal(CrystalResult.NotFound, await scope.TryStart(Register));
        Assert.Equal([CrystalResult.NotFound,], query.Failures);

        void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>() with { RequiredForLoading = true, });
    }

    [Theory]
    [InlineData(AbortOrContinue.Abort, 1)]
    [InlineData(AbortOrContinue.Continue, 1)]
    [InlineData(AbortOrContinue.Abort, 0)]
    [InlineData(AbortOrContinue.Continue, 0)]
    public async Task LostRequiredDataIsReplacedOnlyAfterConfirmation(AbortOrContinue answer, int histories)
    {
        var query = new TestQuery(answer);
        await using var scope = new RecoveryScope
        {
            HasStorage = false,
            NumberOfHistoryFiles = histories,
            UseQuery = true,
            Preparing = query.Register,
            Options = new() { SupplementFile = new LocalFileConfiguration("supplement"), BackupSupplementFile = new LocalFileConfiguration("backup-supplement"), },
        };
        var control = await scope.Start(Register);
        Assert.Empty(query.Failures); // The data has never been saved.
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        File.Delete(Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))));
        File.Delete(Path.Combine(scope.RootDirectory, "supplement")); // The backup also contains the information that the data was saved.

        var isAborted = answer == AbortOrContinue.Abort;
        Assert.Equal(isAborted ? CrystalResult.NotFound : CrystalResult.Success, await scope.TryStart(Register));
        Assert.Equal([CrystalResult.NotFound,], query.Failures);
        Assert.Equal(isAborted ? CrystalState.Initial : CrystalState.Prepared, scope.Control.GetCrystal<RecoveryData>().State);
        await scope.Stop();
        Assert.Equal(isAborted ? 0 : 1, scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)).Length); // No default data is saved after "Abort".

        void Register(RecoveryScope.Registration registration)
            => registration.Context.AddCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>() with { RequiredForLoading = true, });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrystalCreatedAtRunTimeIsSavedAfterItHasBeenConfiguredAgain(bool changesOnlyFile)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => { });
        var configuration = scope.GetConfiguration<RecoveryData>();
        var crystal = control.CreateCrystal<RecoveryData>(configuration);
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        crystal.Data.First = 1;
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        if (changesOnlyFile)
        {
            crystal.ConfigureFile(configuration.FileConfiguration);
        }
        else
        {
            crystal.Configure(configuration);
        }

        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        Assert.Equal(0, crystal.Data.First);
        crystal.Data.First = 2;
        await scope.Stop();

        control = await scope.Start(x => { });
        Assert.Equal(2, control.CreateCrystal<RecoveryData>(configuration).Data.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletedCrystalWithStorageStartsWithoutQuery(bool hasBackup)
    {
        var query = new TestQuery(AbortOrContinue.Abort);
        await using var scope = new RecoveryScope { HasBackup = hasBackup, UseQuery = true, Preparing = query.Register, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        await SetPoint(crystal.Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Assert.False(Directory.Exists(scope.StorageDirectory));
        await scope.Stop();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Empty(query.Failures); // Neither about the crystal nor about the metadata of its storage.
        var points = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Null(await points.PointA.TryGet());
        await SetPoint(points.PointA, 2);
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(2, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())?.First);
    }

    [Fact]
    public async Task DataIsSavedAgainAfterAFailedDeletion()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = ControlledFiler.RejectDeletion(x, scope.StorageDirectory);
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        crystal.Data.Value = 1;
        await SetPoint(crystal.Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.FileOperationError, await crystal.Delete()); // The snapshot of the crystal is deleted, but not the storage.
        filer!.Continue(ControlledFiler.WriteMode.Write);
        scope.Preparing = null;

        Assert.Equal(1, crystal.Data.Value);
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, control.GetCrystal<RecoveryPoints>().Data.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletedCrystalIsSkippedByLoadAllCrystals(bool deletesSecond)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(RegisterTwo);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        control.GetCrystal<RecoveryData2>().Data.Value = 2;
        await scope.Stop();

        scope.LoadCrystals = false;
        control = await scope.Start(RegisterTwo);
        ICrystal deleted = deletesSecond ? control.GetCrystal<RecoveryData2>() : control.GetCrystal<RecoveryData>();
        ICrystal remaining = deletesSecond ? control.GetCrystal<RecoveryData>() : control.GetCrystal<RecoveryData2>();
        Assert.Equal(CrystalResult.Success, await deleted.Delete());
        await control.LoadAllCrystals();
        Assert.Equal((CrystalState.Deleted, CrystalState.Prepared), (deleted.State, remaining.State));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationIsCompletedAfterACrystalWasDeleted(bool locksSecond)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(RegisterTwo);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        control.GetCrystal<RecoveryData2>().Data.Value = 2;
        await scope.Stop();
        using (new FileStream(Assert.Single(scope.GetSnapshots(scope.DataDirectory, locksSecond ? nameof(RecoveryData2) : nameof(RecoveryData))), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(RegisterTwo));
        }

        // The application deletes the other crystal, and tries again.
        control = scope.Control;
        ICrystal other = locksSecond ? control.GetCrystal<RecoveryData>() : control.GetCrystal<RecoveryData2>();
        Assert.Equal(CrystalResult.Success, await other.Delete());
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        Assert.Equal(locksSecond ? (0, 2) : (1, 0), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData2>().Data.Value));
    }

    [Theory]
    [InlineData(0)] // The data has the default values, so it is not changed by the deletion.
    [InlineData(1)]
    public async Task TemporaryDataIsNeitherRecordedNorSaved(int value)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = await Create(scope, control, value);
        var position = control.Journal!.GetCurrentPosition();
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        position += 16; // Only the mark that the earlier records are not necessary any more.
        Assert.Equal(position, control.Journal.GetCurrentPosition());
        Assert.Equal(0, crystal.Data.Value);
        crystal.Data.Value = 2;
        Assert.Equal(2, crystal.Data.Value);
        Assert.Equal(position, control.Journal.GetCurrentPosition());
        Assert.False(IsQueued(control, crystal)); // Otherwise the background task would store it at every save interval, forever.
        Assert.Equal(CrystalResult.Deleted, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(IsQueued(control, crystal));
    }

    [Fact]
    public async Task CrystalDeletedDuringTheBackgroundSaveIsNotQueued()
    {
        // The background task takes the crystals that are due from the queue, and saves them one after another.
        using var entered = new SemaphoreSlim(0);
        using var gate = new ManualResetEventSlim();
        await using var scope = new RecoveryScope { HasStorage = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        ICrystal<CallbackData>[] crystals = [CreateCrystal("a"), CreateCrystal("b"),];
        ICrystal<CallbackData>? blocked = default;
        foreach (var x in crystals)
        {
            Assert.Equal(CrystalResult.Success, await x.PrepareAndLoad(false));
            x.Data.Serialized = () =>
            {// The first save waits, so that the other crystal waits for its turn.
                if (Interlocked.CompareExchange(ref blocked, x, null) is null)
                {
                    entered.Release();
                    gate.Wait(TimeSpan.FromSeconds(30));
                }
            };
        }

        // Both crystals become due at the same time: the time is updated by the background task.
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds != time);
        crystals[0].Data.Value = 1;
        crystals[1].Data.Value = 1;
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var deleted = ReferenceEquals(blocked, crystals[0]) ? crystals[1] : crystals[0];
        Assert.Equal(CrystalResult.Success, await deleted.Delete());
        time = control.SystemTimeInSeconds; // It does not change while the background task waits.
        gate.Set();
        await WaitUntil(() => control.SystemTimeInSeconds != time); // Both crystals have been processed.
        Assert.False(IsQueued(control, deleted));

        ICrystal<CallbackData> CreateCrystal(string name)
            => control.CreateCrystal<CallbackData>(scope.GetConfiguration<CallbackData>(name));
    }

    [Fact]
    public async Task DeletedCrystalIsCollected()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var reference = await CreateReference();
        await WaitUntil(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !reference.IsAlive;
        });
        GC.KeepAlive(control);

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<WeakReference> CreateReference()
        {
            await Task.Yield(); // The caller must not keep the crystal in its frame.
            var crystal = await Create(scope, control, 1);
            Assert.Equal(CrystalResult.Success, await crystal.Delete());
            Assert.Equal(CrystalResult.Deleted, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
            return new(crystal);
        }
    }

    [Fact]
    public async Task DeletedCrystalIsSavedAfterItHasBeenConfiguredAgain()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        Dequeue(control, crystal);
        crystal.Configure(scope.GetConfiguration<RecoveryData>());
        Assert.True(IsQueued(control, crystal)); // Data that is not structural depends on the periodic save.
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        crystal.Data.Second = 2;
        await scope.Stop();
        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((0, 2), (data.First, data.Second));
    }

    [Fact]
    public async Task PointsOfADeletedCrystalAreNotSaved()
    {// Nothing would refer to the files.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        var points = crystal.Data;
        await SetPoint(points.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.Success, await crystal.Delete());
        foreach (var x in (StoragePoint<RecoveryData>[])[points.PointA, points.PointB, crystal.Data.PointA, crystal.Data.PointB,])
        {
            using var dataScope = await x.TryLock();
            Assert.Equal(DataScopeResult.Obsolete, dataScope.Result);
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.False(Directory.Exists(scope.StorageDirectory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoFileIsWrittenAfterEverythingHasBeenDeleted(bool isReleased)
    {// The deletion of a crystal is recorded in the journal.
        await using var scope = new RecoveryScope { HasBackup = true, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await SetPoint(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await (isReleased ? control.StoreAndRelease(TestContext.Current.CancellationToken) : control.Store(TestContext.Current.CancellationToken));
        await control.DeleteAll();
        foreach (var x in (string[])[scope.JournalDirectory, scope.JournalBackupDirectory,])
        {
            Assert.NotEmpty(Directory.GetFiles(x));
            control.DeleteDirectory(new LocalDirectoryConfiguration(x));
        }

        await control.StoreJournal(); // As the background task does every second
        await scope.WaitForFiler();
        Assert.Equal([], Directory.GetFiles(scope.RootDirectory, "*", SearchOption.AllDirectories).Where(x => !Path.GetFileName(x).StartsWith("CrystalData.Supplement", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The collection was closed by a release that could not be completed.
    public async Task DeletedValuesAreNotSavedAgain(bool isReleaseSuspended)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<DeletionData>());
        var crystal = control.GetCrystal<DeletionData>();
        var data = crystal.Data;
        data.Value = 1;
        data.Text = "1";
        data.Child = new() { First = 1, };
        AddItem(data, 1);
        using (var writer = isReleaseSuspended ? data.Items.TryLock(1) : null)
        {
            if (isReleaseSuspended)
            {
                Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
            }

            Assert.Equal(CrystalResult.Success, await crystal.Delete());
        }

        AssertDefault(crystal.Data);
        crystal.Configure(scope.GetConfiguration<DeletionData>());
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        AssertDefault(crystal.Data);
        AddItem(crystal.Data, 2);
        await scope.Stop();
        control = await scope.Start(x => x.Add<DeletionData>());
        data = control.GetCrystal<DeletionData>().Data;
        Assert.Equal(2, Assert.Single(data.Items.GetArray()).Id);
        Assert.Equal((0, null, null), (data.Value, data.Text, data.Child));

        static void AddItem(DeletionData data, int id)
        {
            using var writer = data.Items.TryLock(id, AcquisitionMode.CreateOnly);
            Assert.NotNull(writer?.Commit());
        }

        static void AssertDefault(DeletionData data)
        {
            Assert.Equal((0, null, null), (data.Value, data.Text, data.Child));
            Assert.Empty(data.Items.GetArray());
        }
    }

    private static void RegisterTwo(RecoveryScope.Registration registration)
    {
        registration.Add<RecoveryData>();
        registration.Add<RecoveryData2>();
    }

    /// <summary>
    /// Creates a crystal at run time, and saves it.
    /// </summary>
    private static async Task<ICrystal<RecoveryData2>> Create(RecoveryScope scope, CrystalControl control, int value)
    {
        var crystal = control.CreateCrystal<RecoveryData2>(scope.GetConfiguration<RecoveryData2>("dynamic"));
        crystal.Data.Value = value;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        return crystal;
    }

    private static async Task SetPoint(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }

    /// <summary>
    /// Gets a value indicating whether the crystal is in the queue of the background task that saves the crystals.
    /// </summary>
    private static bool IsQueued(CrystalControl control, ICrystal crystal)
    {
        var (lockObject, chain) = GetQueue(control);
        using (lockObject.EnterScope())
        {
            return chain.Cast<object>().Contains(crystal);
        }
    }

    /// <summary>
    /// Removes the crystal from the queue, as the background task does when the crystal is due.
    /// </summary>
    private static void Dequeue(CrystalControl control, ICrystal crystal)
    {
        var (lockObject, chain) = GetQueue(control);
        using (lockObject.EnterScope())
        {
            Assert.True((bool)chain.GetType().GetMethod("Remove", [chain.GetType().GetGenericArguments()[1],])!.Invoke(chain, [crystal])!);
            crystal.GetType().GetProperty("TimeForDataSaving")!.SetValue(crystal, 0);
        }
    }

    private static (SemaphoreLock LockObject, System.Collections.IEnumerable Chain) GetQueue(CrystalControl control)
    {
        var goshujin = typeof(CrystalControl).GetField("crystals", PrivateFlags)!.GetValue(control)!;
        return ((SemaphoreLock)goshujin.GetType().GetProperty("LockObject")!.GetValue(goshujin)!,
            (System.Collections.IEnumerable)goshujin.GetType().GetProperty("TimeForDataSavingChain")!.GetValue(goshujin)!);
    }
}
