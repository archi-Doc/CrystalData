// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class InlineEntry
{
    [Key(0)]
    public partial int Value { get; set; }

    /// <summary>
    /// Gets or sets the action that is called after the members are written.
    /// </summary>
    [IgnoreMember]
    public Action? Serialized { get; set; }

    [TinyhandOnSerialized]
    private void OnSerialized()
        => this.Serialized?.Invoke();
}

[TinyhandObject(Structural = true)]
public partial class InlineEntries
{
    [Key(0)]
    public Dictionary<int, InlineEntry> Entries { get; set; } = new();
}

[TinyhandObject(Structural = true)]
public partial class InlineRoot
{
    [Key(0)]
    public partial int First { get; set; }

    [Key(1, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<InlineEntries> point = new();

    [Key(2)]
    public partial int Last { get; set; }
}

/// <summary>
/// Verifies the storage points of a crystal without a storage, whose data is a part of the crystal.
/// </summary>
public class InlinePointTest
{
    public enum Operation
    {
        Set,
        Create,
        Delete,
    }

    [Theory]
    [InlineData(SaveFormat.Binary)]
    [InlineData(SaveFormat.Utf8)]
    public async Task CrystalIsNotSavedIfThePointCannotBeSerialized(SaveFormat format)
    {
        await using var scope = new RecoveryScope { HasStorage = false, SaveFormat = format, };
        var control = await scope.Start(x => x.Add<InlineRoot>());
        var crystal = control.GetCrystal<InlineRoot>();
        var root = crystal.Data;
        root.First = 1;
        root.Last = 2;
        InlineEntries data;
        using (var dataScope = await root.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Entries[1] = new() { Value = 3, };
            data.Entries[2] = new() { Value = 4, };
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(InlineRoot)));

        // The dictionary is changed while it is being serialized, as by a user who holds a scope of the point. The serialization fails after a part of the data has been written.
        data.Entries[1].Serialized = () => data.Entries[data.Entries.Count + 1] = new();
        root.First = 5;
        Assert.Equal(CrystalResult.SerializationFailed, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.WaitForFiler();
        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(InlineRoot))));

        await scope.Crash();
        control = await scope.Start(x => x.Add<InlineRoot>());
        root = control.GetCrystal<InlineRoot>().Data;
        Assert.Equal((5, 2), (root.First, root.Last));
        Assert.Equal([3, 4], (await root.Point.TryGet())!.Entries.Values.Select(x => x.Value));
    }

    [Theory]
    [InlineData(Operation.Set)]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Delete)]
    public async Task ReplacedDataIsSavedAfterTheDelay(Operation operation)
    {
        await using var scope = new RecoveryScope { HasStorage = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        data.PointA.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)));
        switch (operation)
        {
            case Operation.Set:
                data.PointA.Set(new() { First = 2, });
                break;

            case Operation.Create:
                using (var dataScope = await data.PointB.TryLock(AcquisitionMode.CreateOnly, x => new RecoveryData { First = 3, }))
                {
                    Assert.True(dataScope.IsCreated);
                }

                break;

            case Operation.Delete:
                await data.PointA.DeleteData();
                break;
        }

        // Nothing else is changed, so the save interval (1 hour) would be too late.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryPoints)) is not [{ } snapshot,] || snapshot == previous)
        {
            await Task.Delay(20, timeout.Token);
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        (int?, int?) expected = operation switch
        {
            Operation.Set => (2, null),
            Operation.Create => (1, 3),
            _ => (null, null),
        };

        Assert.Equal(expected, ((await data.PointA.TryGet())?.First, (await data.PointB.TryGet())?.First));
    }

    [Fact]
    public async Task ChangesAreNotRecordedInTheJournal()
    {// The behavior is documented. The data can have its own journal records only if there is a storage.
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var data = control.GetCrystal<RecoveryPoints>().Data;
        data.PointA.Set(new() { First = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        data.Value = 2;
        using (var dataScope = await data.PointA.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.First = 2;
        }

        await scope.Crash(); // Before the save delay
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        data = control.GetCrystal<RecoveryPoints>().Data;
        Assert.Equal((2, 1), (data.Value, (await data.PointA.TryGet())!.First));
    }
}
