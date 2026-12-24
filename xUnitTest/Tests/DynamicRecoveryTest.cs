// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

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
