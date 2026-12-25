// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the recovery of the crystals created after <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.
/// </summary>
public class DynamicRecoveryTest
{
    [Fact]
    public async Task CrystalsAreRecoveredWhenLoaded()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var registered = control.GetCrystal<RecoveryPoints>();
        var shared = Create<RecoveryPoints>(scope, control, "Shared", scope.StorageDirectory);
        var separate = Create<RecoveryPoints>(scope, control, "Separate", scope.StorageDirectory + "2");
        var simple = Create<RecoveryData>(scope, control, "Simple");
        await Load(shared, separate, simple);
        await SetPoints(registered.Data, 10);
        await SetPoints(shared.Data, 20);
        await SetPoints(separate.Data, 30);
        simple.Data.First = 40;
        await control.Store(TestContext.Current.CancellationToken);

        await SetPoints(registered.Data, 11);
        await SetPoints(shared.Data, 21);
        await SetPoints(separate.Data, 31);
        simple.Data.First = 41;
        await scope.Crash();

        // The crystals are loaded one after another.
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoints(control.GetCrystal<RecoveryPoints>().Data, 11);
        control.GetCrystal<RecoveryPoints>().Data.Value = 12;
        simple = Create<RecoveryData>(scope, control, "Simple");
        Assert.Equal(41, simple.Data.First);
        separate = Create<RecoveryPoints>(scope, control, "Separate", scope.StorageDirectory + "2");
        await AssertPoints(separate.Data, 31);
        shared = Create<RecoveryPoints>(scope, control, "Shared", scope.StorageDirectory);
        await AssertPoints(shared.Data, 21);

        await SetPoints(shared.Data, 22);
        await SetPoints(separate.Data, 32);
        simple.Data.First = 42;
        await scope.Crash();

        // The crystals are loaded at the same time.
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(12, control.GetCrystal<RecoveryPoints>().Data.Value);
        shared = Create<RecoveryPoints>(scope, control, "Shared", scope.StorageDirectory);
        separate = Create<RecoveryPoints>(scope, control, "Separate", scope.StorageDirectory + "2");
        simple = Create<RecoveryData>(scope, control, "Simple");
        await Load(shared, separate, simple);
        await AssertPoints(shared.Data, 22);
        await AssertPoints(separate.Data, 32);
        Assert.Equal(42, simple.Data.First);
        await scope.Stop();

        // No recovery after the clean shutdown.
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        await AssertPoints(Create<RecoveryPoints>(scope, control, "Shared", scope.StorageDirectory).Data, 22);
        await AssertPoints(Create<RecoveryPoints>(scope, control, "Separate", scope.StorageDirectory + "2").Data, 32);
        Assert.Equal(42, Create<RecoveryData>(scope, control, "Simple").Data.First);
    }

    [Fact]
    public async Task ReloadedCrystalIsNotReplayedAgain()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => { });
        var crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
        await SetPoints(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await SetPoints(crystal.Data, 2);
        await scope.Crash();

        control = await scope.Start(x => { });
        crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
        await AssertPoints(crystal.Data, 2);
        await SetPoints(crystal.Data, 1); // The same data as the snapshot
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
        Assert.Equal(CrystalState.Initial, crystal.State);
        await AssertPoints(crystal.Data, 1);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task SnapshotsAheadOfTheJournalAreCorrected(bool isDynamic, int histories)
    {// The process ended after the snapshots had been saved, but before the journal was saved. The new records do not begin at the positions of these snapshots.
        const int Count = 5;
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = histories, };
        CrystalControl control = default!;
        ICrystal<RecoveryData>[] crystals = [];
        await Start();
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < Count; i++)
        {
            crystals[i].Data.First = i + 1;
            Assert.Equal(CrystalResult.Success, await crystals[i].StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash(false);
        await Start();
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal((i + 1, 0), (crystals[i].Data.First, crystals[i].Data.Second));
            crystals[i].Data.Second = i + 10;
        }

        Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData2>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken)); // It does not require the records of the others.
        for (var n = 0; n < 2; n++)
        {
            await scope.Crash();
            await Start();
            Assert.Equal(Enumerable.Range(0, Count).Select(x => (x + 1, x + 10)), crystals.Select(x => (x.Data.First, x.Data.Second)));
        }

        async Task Start()
        {
            scope.Preparing = isDynamic ? null : Create;
            control = await scope.Start(x => x.Add<RecoveryData2>(), false);
            if (isDynamic)
            {// The crystals are created after other data has been changed.
                for (var i = 0; i < 10; i++)
                {
                    control.GetCrystal<RecoveryData2>().Data.Value += 1_000;
                }

                Create(control);
            }
        }

        void Create(CrystalControl control)
            => crystals = Enumerable.Range(0, Count).Select(x => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>($"Data{x}"))).ToArray();
    }

    [Fact]
    public async Task ManyCrystalsAreRecoveredConcurrently()
    {
        const int Count = 40;
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => { });
        var crystals = CreateAll();
        for (var i = 0; i < Count; i++)
        {
            await SetPoints(crystals[i].Data, i);
        }

        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < Count; i += 2)
        {
            await SetPoints(crystals[i].Data, i + 1_000);
        }

        await scope.Crash();
        control = await scope.Start(x => { });
        crystals = CreateAll();
        await Parallel.ForAsync(0, Count, TestContext.Current.CancellationToken, async (i, _) => await AssertPoints(crystals[i].Data, i % 2 == 0 ? i + 1_000 : i));

        ICrystal<RecoveryPoints>[] CreateAll()
            => Enumerable.Range(0, Count).Select(x => Create<RecoveryPoints>(scope, control, $"Data{x}", scope.StorageDirectory + (x % 3))).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrystalsBeyondTheLimitOfTheSupplementAreRecovered(bool isCrashed)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData2>());
        var crystals = Create();
        for (var i = 0; i < crystals.Length; i++)
        {
            crystals[i].Data.First = i + 1;
        }

        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 0; i < crystals.Length; i++)
        {
            crystals[i].Data.Second = i + 2;
        }

        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<RecoveryData2>());
        crystals = Create();
        for (var i = 0; i < crystals.Length; i++)
        {
            Assert.Equal((i + 1, i + 2), (crystals[i].Data.First, crystals[i].Data.Second));
        }

        ICrystal<RecoveryData>[] Create()
            => Enumerable.Range(0, 120).Select(x => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>($"data{x}"))).ToArray();
    }

    [Fact]
    public async Task StorageOfNewCrystalIsRecovered()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => { });
        var crystal = Create<RecoveryPoints>(scope, control, "First", scope.StorageDirectory);
        await SetPoints(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await SetPoints(crystal.Data, 2);
        await scope.Crash();

        // The storage is prepared by a crystal without a snapshot.
        control = await scope.Start(x => { });
        var second = Create<RecoveryPoints>(scope, control, "Second", scope.StorageDirectory);
        await SetPoints(second.Data, 3);
        await AssertPoints(Create<RecoveryPoints>(scope, control, "First", scope.StorageDirectory).Data, 2);
        await AssertPoints(second.Data, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesGivenUpByACleanShutdownDoNotReturn(bool hasStorage)
    {
        await using var scope = new RecoveryScope();
        var storageDirectory = hasStorage ? scope.StorageDirectory : null;
        var control = await scope.Start(x => { });
        var crystal = Create<RecoveryPoints>(scope, control, "Data", storageDirectory);
        crystal.Data.Value = 1;
        await SetFirst(1);
        using (var dataScope = await crystal.Data.PointB.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 1;
        }

        await control.Store(TestContext.Current.CancellationToken);
        crystal.Data.Value = 2;
        await SetFirst(2);
        if (hasStorage)
        {// The file listed in the metadata of the storage is replaced.
            crystal.Data.PointB.Set(new() { First = 2, });
            Assert.True(await crystal.Data.PointB.StoreData(StoreMode.StoreOnly));
        }

        await scope.Crash();

        // The crystal is not loaded before the clean shutdown, so the changes in the journal are not applied.
        await scope.Start(x => { });
        await scope.Stop();
        control = await scope.Start(x => { });
        crystal = Create<RecoveryPoints>(scope, control, "Data", storageDirectory);
        Assert.Equal((1, 1, hasStorage ? null : 1), (crystal.Data.Value, (await crystal.Data.PointA.TryGet())?.First, (await crystal.Data.PointB.TryGet())?.First)); // Pins the documented limit for PointB.
        using (var dataScope = await crystal.Data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Second = 3;
        }

        await scope.Crash();
        control = await scope.Start(x => { });
        crystal = Create<RecoveryPoints>(scope, control, "Data", storageDirectory);
        var data = await crystal.Data.PointA.TryGet();
        Assert.Equal((1, 1, hasStorage ? 3 : 0), (crystal.Data.Value, data?.First, data?.Second)); // Without a storage, the data of the point is not journaled.

        async Task SetFirst(int value)
        {
            using var dataScope = await crystal.Data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangesThatWereGivenUpAreNotAppliedToAnOlderVersion(bool isPoint, bool isCrashed)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, StorageHistoryFiles = 2, };
        var control = await scope.Start(x => { });
        await Change(x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Change(x => x.Second = 2);
        await scope.Crash();

        // The crystal is not loaded before the clean shutdown, so the last change is given up.
        await scope.Start(x => { });
        await scope.Stop();
        control = await scope.Start(x => { }, false);
        var files = GetFiles();
        await Change(x => x.First = 3);
        await control.Store(TestContext.Current.CancellationToken);
        var latest = Assert.Single(GetFiles().Except(files));
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        File.Delete(latest);
        for (var i = 0; i < 2; i++)
        {
            control = await scope.Start(x => { }, false);
            await Change(x => Assert.Equal((3, 0), (x.First, x.Second)));
            await scope.Crash();
        }

        async Task Change(Action<RecoveryData> action)
        {
            if (!isPoint)
            {
                action(control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("Data")).Data);
                return;
            }

            using var dataScope = await control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>("Data")).Data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            action(dataScope.Data);
        }

        string[] GetFiles()
            => isPoint ? scope.GetStorageFiles() : scope.GetSnapshots(scope.DataDirectory, "Data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesOfAnUnsavedPointAreGivenUp(bool isChanged)
    {// The map contains the position of the unsaved change.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => { });
        var crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
        await Change(x => x.First = 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Change(x => x.Second = 2);
        Assert.Equal(CrystalResult.Success, await crystal.Storage.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash();
        await scope.Start(x => { });
        await scope.Stop();
        for (var i = 0; i < 3; i++)
        {
            control = await scope.Start(x => { }, false);
            crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
            await Change(x => Assert.Equal((isChanged && i > 0 ? 3 : 1, 0), (x.First, x.Second)));
            if (isChanged)
            {
                await Change(x => x.First = 3);
            }

            await scope.Crash();
        }

        async Task Change(Action<RecoveryData> action)
        {
            using var dataScope = await crystal.Data.PointA.TryLock();
            Assert.True(dataScope.IsValid);
            action(dataScope.Data);
        }
    }

    [Fact]
    public async Task SnapshotAheadOfTheJournalIsUsedAfterTheJournalHasAdvanced()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<LargeDocument>());
        var crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
        await SetPoints(crystal.Data, 1);
        await control.Store(TestContext.Current.CancellationToken);
        for (var i = 2; i < 10; i++)
        {
            await SetPoints(crystal.Data, i);
            if (i == 5)
            {
                await control.StoreJournal();
            }
        }

        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        var map = (IPersistable)crystal.Storage.GetType().GetField("mapCrystal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(crystal.Storage)!;
        Assert.Equal(CrystalResult.Success, await map.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash(false); // The journal has lost the latest records.

        control = await scope.Start(x => x.Add<LargeDocument>());
        var document = control.GetCrystal<LargeDocument>();
        for (var i = 0; i < 4; i++)
        {// The journal has advanced beyond the snapshots before they are loaded. Their positions are in the middle of a record.
            document.Data.Text = new('a', 5_000);
        }

        crystal = Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory);
        await AssertPoints(crystal.Data, 9);
        Assert.False(File.Exists(Path.Combine(scope.StorageDirectory, "KeepUnlistedFiles.txt"))); // No record is regarded as lost.
        await SetPoints(crystal.Data, 10);
        await scope.Crash();
        control = await scope.Start(x => x.Add<LargeDocument>());
        await AssertPoints(Create<RecoveryPoints>(scope, control, "Data", scope.StorageDirectory).Data, 10);
    }

    private static ICrystal<TData> Create<TData>(RecoveryScope scope, CrystalControl control, string name, string? storageDirectory = null)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
        => control.CreateCrystal<TData>(scope.GetConfiguration<TData>(name) with
        {
            StorageConfiguration = storageDirectory is null ? EmptyStorageConfiguration.Default : new SimpleStorageConfiguration(new LocalDirectoryConfiguration(storageDirectory)),
        });

    private static async Task Load(params ICrystal[] crystals)
    {
        var results = await Task.WhenAll(crystals.Select(x => Task.Run(() => x.PrepareAndLoad(false))));
        Assert.All(results, x => Assert.Equal(CrystalResult.Success, x));
    }

    private static async Task SetPoints(RecoveryPoints data, int value)
    {
        data.Value = value;
        using (var dataScope = await data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = value;
        }

        Assert.True(await data.PointA.StoreData(StoreMode.StoreOnly)); // The previous file is deleted, but the storage map is not saved.
        using (var dataScope = await data.PointB.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Second = value;
        }
    }

    private static async Task AssertPoints(RecoveryPoints data, int value)
    {
        Assert.Equal(value, data.Value);
        Assert.Equal(value, (await data.PointA.TryGet())?.First);
        Assert.Equal(value, (await data.PointB.TryGet())?.Second);
    }
}
