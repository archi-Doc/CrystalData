// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

public class WaybackRecoveryTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderDataIsNotMixedWithChangesAfterLostOnes(bool isPoint)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 3, StorageHistoryFiles = 3, };
        var control = await scope.Start(Register);
        await Change(x => (x.First, x.Second) = (1, 1));
        await control.Store(TestContext.Current.CancellationToken);

        // The process ends after the data has been saved, but before its last change has been written to the journal.
        await Change(x => x.First = 2);
        await control.StoreJournal();
        var books = Directory.GetFiles(scope.JournalDirectory);
        await Change(x => x.Second = 2);
        if (isPoint)
        {
            var storage = control.GetCrystal<RecoveryPoints>().Storage;
            Assert.True(await control.GetCrystal<RecoveryPoints>().Data.PointA.StoreData(StoreMode.StoreOnly));
            var map = (IPersistable)storage.GetType().GetField("mapCrystal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
            Assert.Equal(CrystalResult.Success, await map.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<RecoveryData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        await scope.Crash(false);
        foreach (var x in Directory.GetFiles(scope.JournalDirectory).Except(books))
        {// The journal is saved before the map, unless its directory is not available.
            File.Delete(x);
        }

        control = await scope.Start(Register);
        await AssertData(2, 2);
        await Change(x => x.First = 3);
        await scope.Crash();
        File.Delete(isPoint
            ? scope.GetStorageFiles().Single(x => SerializeHelper.TryDeserialize<RecoveryData>(File.ReadAllBytes(x), SaveFormat.Binary, false, default).Data is { Second: 2, })
            : scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData))[^1]);

        // The older file and the journal lack one change, so the later one is not applied.
        control = await scope.Start(Register);
        await AssertData(2, 1);
        await Change(x => x.Second = 4);
        await scope.Crash();
        control = await scope.Start(Register);
        await AssertData(2, 4);

        async Task Change(Action<RecoveryData> action)
        {
            if (isPoint)
            {
                using var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock();
                Assert.True(dataScope.IsValid);
                action(dataScope.Data);
            }
            else
            {
                action(control.GetCrystal<RecoveryData>().Data);
            }
        }

        async Task AssertData(int first, int second)
        {
            var data = isPoint ? await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet() : control.GetCrystal<RecoveryData>().Data;
            Assert.Equal((first, second), (data?.First, data?.Second));
        }

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryPoints>();
        }
    }

    [Fact]
    public async Task SnapshotAheadOfTheJournalThatCannotBeDeletedIsReplacedLater()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();
        Directory.Delete(scope.JournalDirectory, true);
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        ControlledFiler? filer = default;
        scope.Preparing = x => filer = ControlledFiler.RejectDeletion(x, snapshot);
        Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(x => x.Add<RecoveryData>())); // If it was left, it would be loaded again instead of later snapshots.
        Assert.Equal(CrystalState.Initial, scope.Control.GetCrystal<RecoveryData>().State);
        filer!.Continue(ControlledFiler.WriteMode.Write);
        scope.Preparing = null;

        control = scope.Control;
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        Assert.False(File.Exists(snapshot));
        Assert.Equal(1, control.GetCrystal<RecoveryData>().Data.First);
        control.GetCrystal<RecoveryData>().Data.Second = 2;
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));
    }

    [Fact]
    public async Task FailedWaybackSavePreservesOriginalSnapshotForRetry()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Wayback-").FullName;
        var dataDirectory = Path.Combine(directory, "data");
        var journalDirectory = Path.Combine(directory, "journal");
        var configuration = new CrystalConfiguration(new LocalFileConfiguration(Path.Combine(dataDirectory, "value.tinyhand")))
        {
            SaveFormat = SaveFormat.Utf8,
            NumberOfHistoryFiles = 1,
        };
        CrystalControl? control = null;
        string? blocker = null;
        try
        {
            control = CreateControl();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            control.GetCrystal<PersistenceData>().Data.Value = 123;
            await control.StoreAndRip(TestContext.Current.CancellationToken);
            control = null;

            var originalFile = Assert.Single(Directory.GetFiles(dataDirectory, "value.*.tinyhand"));
            var waypointText = Path.GetFileNameWithoutExtension(originalFile)["value.".Length..];
            Assert.True(Waypoint.TryParse(waypointText, out var originalWaypoint));
            Assert.True(originalWaypoint.JournalPosition > Waypoint.ValidJournalPosition);

            Directory.Delete(journalDirectory, true);
            var targetWaypoint = new Waypoint(Waypoint.ValidJournalPosition, originalWaypoint.Hash, originalWaypoint.Plane);
            blocker = Path.Combine(dataDirectory, $"value.{targetWaypoint.ToBase32()}.tinyhand");
            Directory.CreateDirectory(blocker);
            control = CreateControl();

            Assert.NotEqual(CrystalResult.Success, await control.PrepareAndLoad(false));
            Assert.True(File.Exists(originalFile));
            Assert.Equal(CrystalState.Initial, control.GetCrystal<PersistenceData>().State);

            Directory.Delete(blocker);
            blocker = null;
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            Assert.Equal(123, control.GetCrystal<PersistenceData>().Data.Value);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
            control = null;

            control = CreateControl();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            Assert.Equal(123, control.GetCrystal<PersistenceData>().Data.Value);
        }
        finally
        {
            if (blocker is not null && Directory.Exists(blocker))
            {
                Directory.Delete(blocker);
            }

            try
            {
                if (control is not null)
                {
                    await control.StoreAndRip(TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                TestHelper.TryDeleteDirectory(directory);
            }
        }

        CrystalControl CreateControl()
        {
            var product = new CrystalUnit.Builder().ConfigureCrystal(context =>
            {
                context.SetCrystalOptions(new CrystalOptions { DataDirectory = directory, });
                context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration(journalDirectory)));
                context.AddCrystal<PersistenceData>(configuration);
            }).Build();
            return product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        }
    }
}
