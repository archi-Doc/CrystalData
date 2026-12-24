// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class CallbackData
{
    /// <summary>
    /// Gets or sets a value indicating whether the serialization fails.
    /// </summary>
    public static bool IsBroken { get; set; }

    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public int Unrecorded { get; set; } // The changes are not recorded in the journal.

    /// <summary>
    /// Gets or sets the action that is called after the members are written.
    /// </summary>
    [IgnoreMember]
    public Action? Serialized { get; set; }

    [TinyhandOnSerializing]
    private void OnSerializing()
    {
        if (IsBroken)
        {
            throw new InvalidOperationException("The data cannot be serialized.");
        }
    }

    [TinyhandOnSerialized]
    private void OnSerialized()
        => this.Serialized?.Invoke();
}

[TinyhandObject(Structural = true)]
public partial class CallbackRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<CallbackData> point = new();
}

/// <summary>
/// Verifies that data is not lost when it cannot be saved, or is changed while it is being saved.
/// </summary>
public sealed class SaveFailureTest : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAfterTheSerializationOfCrystalIsSaved(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, HasStorage = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var data = control.GetCrystal<CallbackData>().Data;
        data.Value = 1;
        ChangeOnce(data, 2);
        await control.Store(TestContext.Current.CancellationToken);
        if (!journal)
        {// The change is saved in the background.
            var previous = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)));
            await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)).Any(x => x != previous));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.Equal(2, control.GetCrystal<CallbackData>().Data.Value);
    }

    [Fact]
    public async Task SnapshotContainsTheChangeRecordedBeforeItsPosition()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var data = control.GetCrystal<CallbackData>().Data;
        data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);

        // No record was added, so the snapshot needs a new position. It follows the change made after the serialization.
        data.Unrecorded = 1;
        ChangeOnce(data, 2);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        data = control.GetCrystal<CallbackData>().Data;
        Assert.Equal((2, 1), (data.Value, data.Unrecorded));
    }

    [Theory]
    [InlineData(StoreMode.StoreOnly)]
    [InlineData(StoreMode.TryRelease)]
    [InlineData(StoreMode.ForceRelease)]
    public async Task ChangeAfterTheSerializationOfPointIsRecovered(StoreMode mode)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<CallbackRoot>());
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        CallbackData data;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Value = 1;
        }

        ChangeOnce(data, 2);
        Assert.True(await point.StoreData(mode));
        Assert.Equal(mode == StoreMode.StoreOnly, control.StorageControl.MemoryUsage > 0);
        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackRoot>());
        Assert.Equal(2, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuouslyChangedPointIsReleasedOnlyByForce(bool isCrashed)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<CallbackRoot>());
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        var data = await GetData(point);
        data.Serialized = () => data.Value++;
        Assert.False(await point.StoreData(StoreMode.TryRelease));
        Assert.Same(data, await point.TryGet());
        Assert.True(await point.StoreData(StoreMode.ForceRelease));
        data.Serialized = null;
        var value = data.Value;
        Assert.True(value > 2);

        // The last change exists only in the journal.
        var restored = (await point.TryGet())!;
        Assert.NotSame(data, restored);
        Assert.Equal(value, restored.Value);
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<CallbackRoot>());
        Assert.Equal(value, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value);
    }

    [Fact]
    public async Task FailedReleaseIsRetriedOncePerSecond()
    {
        await using var scope = new RecoveryScope { Options = new() { MemoryUsageLimit = 1, }, };
        var control = await scope.Start(x => x.Add<CallbackRoot>());
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        var attempts = new ConcurrentQueue<int>();
        CallbackData data;
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            data = dataScope.Data;
            data.Value = 2;
            data.Serialized = () =>
            {
                attempts.Enqueue(control.SystemTimeInSeconds);
                throw new InvalidOperationException("The data cannot be serialized.");
            };
        }

        await WaitUntil(() => attempts.Count >= 3);
        Assert.Same(data, await point.TryGet());
        data.Serialized = null;
        await WaitUntil(() => control.StorageControl.MemoryUsage == 0);
        Assert.Equal(attempts.Distinct(), attempts);
        await scope.Stop();
        control = await scope.Start(x => x.Add<CallbackRoot>());
        Assert.Equal(2, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value);
    }

    [Fact]
    public async Task SerializationFailureDoesNotReplaceTheData()
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<CallbackData>().Data;
        var point = control.GetCrystal<CallbackRoot>().Data.Point;
        var pointData = await GetData(point);
        data.Value = 1;
        pointData.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)));
        var file = Assert.Single(scope.GetStorageFiles());

        data.Value = 2;
        pointData.Value = 2;
        CallbackData.IsBroken = true;
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => point.StoreData(StoreMode.ForceRelease));
        Assert.Equal(CrystalResult.SerializationFailed, await control.GetCrystal<CallbackData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.Same(data, control.GetCrystal<CallbackData>().Data);
        Assert.Same(pointData, await point.TryGet());
        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData))));
        Assert.Equal(file, Assert.Single(scope.GetStorageFiles()));

        // The background task tries again after the delay.
        CallbackData.IsBroken = false;
        await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)).Any(x => x != snapshot) && scope.GetStorageFiles().Any(x => x != file));
        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal(2, control.GetCrystal<CallbackData>().Data.Value);
        Assert.Equal(2, (await control.GetCrystal<CallbackRoot>().Data.Point.TryGet())!.Value);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<CallbackData>();
            registration.Add<CallbackRoot>();
        }
    }

    [Fact]
    public async Task NewDataIsSavedAfterTheInitialSerializationFailed()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        CallbackData.IsBroken = true;
        var control = await scope.Start(x => x.Add<CallbackData>());
        CallbackData.IsBroken = false;
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)));
        control.GetCrystal<CallbackData>().Data.Value = 1;
        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.Equal(1, control.GetCrystal<CallbackData>().Data.Value);
    }

    [Theory]
    [InlineData(StoreMode.TryRelease)]
    [InlineData(StoreMode.ForceRelease)]
    public async Task RootCollectionAcceptsChangesAfterFailedRelease(StoreMode mode)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        var crystal = control.GetCrystal<ReleaseItem.GoshujinClass>();
        var items = crystal.Data;
        AddItem(items, 1);
        await scope.WaitForFiler();
        Directory.Move(scope.DataDirectory, scope.DataDirectory + "-moved");
        await File.WriteAllTextAsync(scope.DataDirectory, "Blocks the directory", TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.Same(items, crystal.Data);
        AddItem(items, 2);

        File.Delete(scope.DataDirectory);
        Directory.Move(scope.DataDirectory + "-moved", scope.DataDirectory);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.Equal(CrystalState.Initial, crystal.State);
        Assert.NotSame(items, crystal.Data); // Loaded again
        AddItem(crystal.Data, 3);
        await scope.Crash();
        control = await scope.Start(x => x.Add<ReleaseItem.GoshujinClass>());
        Assert.Equal([1, 2, 3], control.GetCrystal<ReleaseItem.GoshujinClass>().Data.GetArray().Select(x => x.Value).Order());

        static void AddItem(ReleaseItem.GoshujinClass items, int id)
        {
            using var writer = items.TryLock(id, AcquisitionMode.CreateOnly);
            Assert.NotNull(writer);
            writer.Value = id;
            Assert.NotNull(writer.Commit());
        }
    }

    public void Dispose()
        => CallbackData.IsBroken = false;

    private static async Task<CallbackData> GetData(StoragePoint<CallbackData> point)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        return dataScope.Data;
    }

    private static void ChangeOnce(CallbackData data, int value)
        => data.Serialized = () =>
        {
            data.Serialized = null;
            data.Value = value;
        };

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }
}
