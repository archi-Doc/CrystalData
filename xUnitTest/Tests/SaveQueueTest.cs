// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class SaveQueueNode
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Data", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<CallbackData> data = new();

    [Key(2, PropertyName = "Child", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<SaveQueueNode> child = new();
}

/// <summary>
/// Verifies which storage points are saved in the background: the changed ones, and once per save interval all of them, since some changes are not detected.
/// </summary>
public class SaveQueueTest
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task UnchangedStoragePointsAreNotSavedWithTheirParent()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<SaveQueueNode>());
        var crystal = control.GetCrystal<SaveQueueNode>();
        var root = crystal.Data;
        root.Child.Set(new());
        var child = (await root.Child.TryGet())!;
        root.Data.Set(new());
        child.Data.Set(new());
        await control.Store(TestContext.Current.CancellationToken);
        await WaitForSaveQueue(control);

        var count = 0;
        foreach (var x in new[] { root.Data, child.Data, })
        {
            (await x.TryGet())!.Serialized = () => Interlocked.Increment(ref count);
        }

        // The parents are a crystal and a storage point.
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SaveQueueNode)));
        var files = scope.GetStorageFiles();
        root.Value = 1;
        using (var dataScope = await root.Child.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 1;
        }

        await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(SaveQueueNode)).Any(x => x != snapshot) &&
            scope.GetStorageFiles().Except(files).Any());
        await WaitForSaveQueue(control);
        Assert.Equal(0, Volatile.Read(ref count));

        Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, Volatile.Read(ref count)); // The user saves the crystal with all storage points.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeThatIsNotDetectedIsSavedAfterTheInterval(bool isParentLoaded)
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<SaveQueueNode>());
        var crystal = control.GetCrystal<SaveQueueNode>();
        var root = crystal.Data;
        root.Child.Set(new());
        var point = isParentLoaded ? (await root.Child.TryGet())!.Data : root.Data;
        point.Set(new());
        await control.Store(TestContext.Current.CancellationToken);
        await WaitForSaveQueue(control);
        SetSaveInterval(crystal, 3);
        (await point.TryGet())!.Unrecorded = 1;
        await WaitUntil(() =>
        {
            root.Value++; // The crystal is saved more often than the interval.
            return IsSaved(point);
        });

        // The next interval
        (await point.TryGet())!.Unrecorded = 2;
        await WaitUntil(() => IsSaved(point));
    }

    [Fact]
    public async Task ChangeThatIsNotDetectedIsSavedAfterARelease()
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<CallbackData>());
        var crystal = control.GetCrystal<CallbackData>();
        crystal.Data.Value = 1;
        SetSaveInterval(crystal, 2);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData));
        crystal.Data.Unrecorded = 2; // Loaded again
        await WaitUntil(() => !snapshots.SequenceEqual(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData))));
        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.Equal((1, 2), (control.GetCrystal<CallbackData>().Data.Value, control.GetCrystal<CallbackData>().Data.Unrecorded));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDataIsSavedAfterTheDelay(bool isPinned)
    {
        await using var scope = CreateScope();
        var control = await scope.Start(x => x.Add<SaveQueueNode>());
        var point = control.GetCrystal<SaveQueueNode>().Data.Data;
        if (isPinned)
        {
            await point.PinData();
        }
        else
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsCreated);
        }

        await WaitUntil(() => IsSaved(point));
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<SaveQueueNode>());
        Assert.NotNull(await control.GetCrystal<SaveQueueNode>().Data.Data.TryGet());
    }

    /// <summary>
    /// Changes the save interval of a crystal without the minimum. It starts now.
    /// </summary>
    /// <param name="crystal">The crystal.</param>
    /// <param name="seconds">The interval in seconds.</param>
    internal static void SetSaveInterval(ICrystal crystal, int seconds)
    {
        crystal.GetType().GetField("saveIntervalInSeconds", PrivateFlags)!.SetValue(crystal, seconds);
        crystal.GetType().GetField("timeForFullSave", PrivateFlags)!.SetValue(crystal, crystal.CrystalControl.SystemTimeInSeconds + seconds);
    }

    private static RecoveryScope CreateScope()
        => new() { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };

    /// <summary>
    /// Waits until all storage points in the save queue have been saved.
    /// </summary>
    private static async Task WaitForSaveQueue(CrystalControl control)
    {
        var field = typeof(StorageControl).GetField("saveQueueHead", PrivateFlags)!;
        await WaitUntil(() => field.GetValue(control.StorageControl) is null);

        // The objects are removed before they are saved. The background task updates the time after it has processed the queue.
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds != time);
    }

    private static bool IsSaved<TData>(StoragePoint<TData> point)
        where TData : class
    {// Whether the latest storage file contains the data.
        var storageObject = typeof(StoragePoint<TData>).GetField("storageObject", PrivateFlags)!.GetValue(point)!;
        return (bool)storageObject.GetType().GetMethod("IsStored", PrivateFlags)!.Invoke(storageObject, null)!;
    }
}
