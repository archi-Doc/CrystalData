// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Crypto;
using CrystalData;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the results of <see cref="CrystalControl.TestAllJournals"/>, which other tests use to find changes that are not recorded.
/// </summary>
public class JournalVerificationTest
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task NothingIsLoadedForTheTest(bool hasJournal, bool isLoaded)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, NumberOfHistoryFiles = 2, StorageHistoryFiles = 2, LoadCrystals = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await Save(control, 1);
        await Save(control, 2);
        Assert.True(await control.TestAllJournals());
        await scope.Stop();

        control = await scope.Start(x => x.Add<RecoveryPoints>());
        var crystal = control.GetCrystal<RecoveryPoints>();
        if (isLoaded)
        {
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        }

        Assert.True(await control.TestAllJournals());
        Assert.Equal(isLoaded ? CrystalState.Prepared : CrystalState.Initial, crystal.State);
    }

    [Theory]
    [InlineData("StorageFile")]
    [InlineData("InvalidStorageFile")]
    [InlineData("InvalidSnapshot")]
    [InlineData("Journal")]
    [InlineData("JournalOfThePoint")]
    public async Task LostDataIsDetected(string lostFile)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, StorageHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        await Save(control, 1);
        var file = Assert.Single(scope.GetStorageFiles());
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)), x => File.ReadAllText(x).Contains('1'));
        await control.StoreJournal();
        var journal = Directory.GetFiles(scope.JournalDirectory);
        if (lostFile == "JournalOfThePoint")
        {// The crystal and the map are not changed.
            await Change(control.GetCrystal<RecoveryPoints>().Data.PointA, 5);
        }
        else
        {
            control.GetCrystal<RecoveryPoints>().Data.Value = 5;
        }

        await control.StoreJournal();
        var journalFile = Assert.Single(Directory.GetFiles(scope.JournalDirectory).Except(journal));
        await Save(control, 2);
        Assert.True(await control.TestAllJournals());
        switch (lostFile)
        {
            case "StorageFile":
                File.Delete(file);
                break;
            case "InvalidStorageFile":
                await File.WriteAllTextAsync(file, "Damaged", TestContext.Current.CancellationToken);
                break;
            case "InvalidSnapshot": // The content matches the hash in the file name, but is not the data.
                byte[] content = [0xC1, 0xC1,];
                var names = Path.GetFileName(snapshot).Split('.');
                Assert.True(Waypoint.TryParse(names[1], out var waypoint));
                names[1] = new Waypoint(waypoint.JournalPosition, FarmHash.Hash64(content), waypoint.Plane).ToBase32();
                File.Delete(snapshot);
                await File.WriteAllBytesAsync(Path.Combine(scope.DataDirectory, string.Join('.', names)), content, TestContext.Current.CancellationToken);
                break;
        }

        await scope.Crash();
        if (lostFile.StartsWith("Journal", StringComparison.Ordinal))
        {
            File.Delete(journalFile);
        }

        control = await scope.Start(x => x.Add<RecoveryPoints>(), false);
        Assert.False(await control.TestAllJournals());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((2, 2), (data.Value, (await data.PointA.TryGet())?.First)); // The test does not change the data.
    }

    private static async Task Save(CrystalControl control, int value)
    {
        var data = control.GetCrystal<RecoveryPoints>().Data;
        data.Value = value;
        await Change(data.PointA, value);
        await control.Store(TestContext.Current.CancellationToken);
    }

    private static async Task Change(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }
}
