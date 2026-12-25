// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Reflection;
using Arc.Threading;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;
using static xUnitTest.TestHelper;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class CallbackData
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public int Unrecorded { get; set; } // The changes are not recorded in the journal.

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
public partial class CallbackRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<CallbackData> point = new();
}

/// <summary>
/// The callback also affects objects that the test cannot access yet. It is shared by the process, so only <see cref="SaveFailureTest"/> uses this type.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class SharedCallbackData
{
    /// <summary>
    /// Gets or sets the action that is called after the members are written. If it throws an exception, the data cannot be serialized.
    /// </summary>
    public static Action? Serialized { get; set; }

    [Key(0)]
    public partial int Value { get; set; }

    [TinyhandOnSerialized]
    private void OnSerialized()
        => Serialized?.Invoke();
}

[TinyhandObject(Structural = true)]
public partial class SharedCallbackRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<SharedCallbackData> point = new();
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
        {// The change is saved in the background, which can start at any time from now on.
            await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)).Any(x => GetValue(x) == 2));
        }

        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.Equal(2, control.GetCrystal<CallbackData>().Data.Value);
    }

    [Theory]
    [InlineData(false, StoreMode.TryRelease)]
    [InlineData(true, StoreMode.TryRelease)]
    [InlineData(true, StoreMode.ForceRelease)]
    public async Task ChangeAfterTheSerializationOfCrystalIsSavedBeforeTheRelease(bool journal, StoreMode mode)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var crystal = control.GetCrystal<CallbackData>();
        var data = crystal.Data;
        data.Value = 1;
        ChangeOnce(data, 2);
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(mode, TestContext.Current.CancellationToken));
        Assert.Equal(CrystalState.Initial, crystal.State);
        Assert.NotSame(data, crystal.Data);
        Assert.Equal(2, crystal.Data.Value);

        // The same applies to the methods of the control.
        data = crystal.Data;
        data.Value = 3;
        ChangeOnce(data, 4);
        await control.StoreAndRelease(TestContext.Current.CancellationToken);
        Assert.NotSame(data, crystal.Data);
        Assert.Equal(4, crystal.Data.Value);
        await scope.Stop();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.Equal(4, control.GetCrystal<CallbackData>().Data.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuouslyChangedCrystalIsReleasedOnlyByForce(bool journal)
    {
        await using var scope = new RecoveryScope { HasJournal = journal, HasStorage = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var crystal = control.GetCrystal<CallbackData>();
        var data = crystal.Data;
        data.Serialized = () => data.Value++;
        Assert.Equal(CrystalResult.DataIsLocked, await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken));
        Assert.Equal(CrystalState.Prepared, crystal.State);
        Assert.Same(data, crystal.Data);

        // The data stays in memory, so that the reference can still be used, and the last change is saved in the background.
        data.Serialized = null;
        data.Value = 100;
        await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(CallbackData)).Any(x => GetValue(x) == 100));
        var time = control.SystemTimeInSeconds;
        await WaitUntil(() => control.SystemTimeInSeconds >= time + 2);
        Assert.Same(data, crystal.Data);
        var value = data.Value;

        data.Serialized = () => data.Value++;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.ForceRelease, TestContext.Current.CancellationToken));
        Assert.Equal(CrystalState.Initial, crystal.State);
        Assert.NotSame(data, crystal.Data);
        Assert.True(crystal.Data.Value > value);
    }

    [Fact]
    public async Task ChangeDuringTheFirstSnapshotIsRecovered()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.CreateCrystal<SharedCallbackData>(scope.GetConfiguration<SharedCallbackData>());
        using var serialized = new SemaphoreSlim(0);
        using var resume = new ManualResetEventSlim();
        SharedCallbackData.Serialized = () =>
        {
            serialized.Release();
            resume.Wait(TimeSpan.FromSeconds(30));
        };

        // The first thread creates the data, and waits after the serialization for the first snapshot.
        var loading = Task.Run(() => crystal.Data, TestContext.Current.CancellationToken);
        Assert.True(await serialized.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        SharedCallbackData.Serialized = null;

        // The second thread gets the data when its changes are recorded, so it waits for the first one.
        var change = Task.Run(() => crystal.Data.Value = 1, TestContext.Current.CancellationToken);
        await Task.WhenAny(change, Task.Delay(100, TestContext.Current.CancellationToken));
        Assert.False(change.IsCompleted);
        resume.Set();
        await change;
        Assert.Equal(1, (await loading).Value);
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryData>());
        crystal = control.CreateCrystal<SharedCallbackData>(scope.GetConfiguration<SharedCallbackData>());
        Assert.Equal(1, crystal.Data.Value);
    }

    [Fact]
    public async Task CallerThatBlocksItsSynchronizationContextCanSave()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var crystal = control.GetCrystal<CallbackData>();
        var data = crystal.Data;
        data.Value = 1;
        using var serialized = new SemaphoreSlim(0);
        using var resume = new ManualResetEventSlim();
        data.Serialized = () =>
        {
            data.Serialized = null;
            serialized.Release();
            resume.Wait(TimeSpan.FromSeconds(30));
        };

        // Another save is in progress, so the method returns before it is completed.
        var otherSave = Task.Run(() => crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(await serialized.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Task<bool> save;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new BlockedContext());
        try
        {
            save = crystal.StoreData(StoreMode.StoreOnly);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.False(save.IsCompleted);
        resume.Set();
        Assert.Equal(CrystalResult.Success, await otherSave);
        Assert.True(await save.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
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

    [Fact]
    public async Task ChangeOfAnotherThreadDuringASaveIsRestored()
    {// A setter must assign the value before it adds the record (Tinyhand 0.153.0). Otherwise, the position of the snapshot can follow the record of a change that the snapshot does not contain.
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>(), false);
        var crystal = control.GetCrystal<CallbackData>();
        var data = crystal.Data;
        data.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);

        // The setter takes this lock after it has added the record, to update the time of the next save. The lock suspends the thread at this point.
        var crystals = typeof(CrystalControl).GetField("crystals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
        var lockObject = (SemaphoreLock)crystals.GetType().GetProperty("LockObject")!.GetValue(crystals)!;
        var isLocked = false;
        Thread? setter = default;
        data.Unrecorded = 1; // No record has been added since the last snapshot, so the data is serialized twice.
        data.Serialized = () =>
        {
            data.Serialized = null;
            var position = control.Journal!.GetCurrentPosition();
            lockObject.Enter();
            isLocked = true;
            setter = new Thread(() => data.Value = 2);
            setter.Start();
            Assert.True(SpinWait.SpinUntil(() => control.Journal.GetCurrentPosition() != position, TimeSpan.FromSeconds(10)));
        };

        try
        {
            Assert.Equal(CrystalResult.Success, await crystal.StoreData(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            if (isLocked)
            {
                lockObject.Exit();
            }
        }

        Assert.True(setter!.Join(TimeSpan.FromSeconds(10)));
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
    public async Task FailedSavesOfManyCrystalsAreRepeatedOncePerSecond()
    {
        await using var scope = new RecoveryScope { HasStorage = false, Options = new() { SaveDelay = TimeSpan.Zero, }, };
        var control = await scope.Start(_ => { });
        var attempts = new ConcurrentQueue<(int Crystal, int Time)>();
        var list = new List<CallbackData>();
        for (var i = 0; i < 40; i++)
        {// More than one batch
            var id = i;
            var data = control.CreateCrystal<CallbackData>(scope.GetConfiguration<CallbackData>(id.ToString())).Data;
            data.Serialized = () =>
            {
                attempts.Enqueue((id, control.SystemTimeInSeconds));
                throw new InvalidOperationException("The data cannot be serialized.");
            };
            data.Value = 1;
            list.Add(data);
        }

        await WaitUntil(() => attempts.Count >= 3 * list.Count);
        list.ForEach(x => x.Serialized = null);
        Assert.Equal(attempts.Distinct(), attempts);
    }

    [Fact]
    public async Task SerializationFailureDoesNotReplaceTheData()
    {
        await using var scope = new RecoveryScope { Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<SharedCallbackData>().Data;
        var point = control.GetCrystal<SharedCallbackRoot>().Data.Point;
        var pointData = await GetData(point);
        data.Value = 1;
        pointData.Value = 1;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData)));
        var file = Assert.Single(scope.GetStorageFiles());

        SharedCallbackData.Serialized = ThrowException;
        data.Value = 2;
        pointData.Value = 2;
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => point.StoreData(StoreMode.ForceRelease));
        Assert.Equal(CrystalResult.SerializationFailed, await control.GetCrystal<SharedCallbackData>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        Assert.Same(data, control.GetCrystal<SharedCallbackData>().Data);
        Assert.Same(pointData, await point.TryGet());
        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData))));
        Assert.Equal(file, Assert.Single(scope.GetStorageFiles()));

        // The background task tries again after the delay.
        SharedCallbackData.Serialized = null;
        await WaitUntil(() => scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData)).Any(x => x != snapshot) && scope.GetStorageFiles().Any(x => x != file));
        await scope.Crash();
        control = await scope.Start(Register);
        Assert.Equal(2, control.GetCrystal<SharedCallbackData>().Data.Value);
        Assert.Equal(2, (await control.GetCrystal<SharedCallbackRoot>().Data.Point.TryGet())!.Value);

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<SharedCallbackData>();
            registration.Add<SharedCallbackRoot>();
        }
    }

    [Fact]
    public async Task ShutdownIsNotCleanIfACrystalCannotBeSerialized()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<CallbackData>());
        var data = control.GetCrystal<CallbackData>().Data;
        data.Value = 1;
        data.Serialized = ThrowException;
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => scope.Stop());
        data.Serialized = null;
        await scope.Crash();
        control = await scope.Start(x => x.Add<CallbackData>());
        Assert.False(control.CrystalSupplement.IsRip);
        Assert.Equal(1, control.GetCrystal<CallbackData>().Data.Value);
    }

    [Fact]
    public async Task SnapshotAheadOfTheJournalIsKeptIfTheDataCannotBeSerialized()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<SharedCallbackData>());
        control.GetCrystal<SharedCallbackData>().Data.Value = 1;
        await scope.Stop();
        Directory.Delete(scope.JournalDirectory, true);
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData)));

        SharedCallbackData.Serialized = ThrowException;
        Assert.Equal(CrystalResult.SerializationFailed, await scope.TryStart(x => x.Add<SharedCallbackData>()));
        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData))));
        SharedCallbackData.Serialized = null;
        Assert.Equal(CrystalResult.Success, await scope.Control.PrepareAndLoad(false));
        Assert.Equal(1, scope.Control.GetCrystal<SharedCallbackData>().Data.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotIsKeptIfTheDataThatIsMovedFromItCannotBeSerialized(bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, HasStorage = false, };
        var control = await scope.Start(x => x.Add<SharedCallbackRoot>());
        var data = await GetData(control.GetCrystal<SharedCallbackRoot>().Data.Point);
        data.Value = 1;
        await scope.Stop();

        // The data is moved to the storage when the crystal is saved. Until then, the snapshot contains the only copy.
        scope.HasStorage = true;
        control = await scope.Start(x => x.Add<SharedCallbackRoot>());
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackRoot)));
        SharedCallbackData.Serialized = ThrowException;
        await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
        Assert.Equal(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackRoot))));
        await scope.Crash();

        SharedCallbackData.Serialized = null;
        control = await scope.Start(x => x.Add<SharedCallbackRoot>());
        Assert.Equal(1, (await control.GetCrystal<SharedCallbackRoot>().Data.Point.TryGet())!.Value);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.NotEqual(snapshot, Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackRoot))));
        await scope.Crash(false);
        control = await scope.Start(x => x.Add<SharedCallbackRoot>());
        Assert.Equal(1, (await control.GetCrystal<SharedCallbackRoot>().Data.Point.TryGet())!.Value);
    }

    [Fact]
    public async Task NewDataIsSavedAfterTheInitialSerializationFailed()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        SharedCallbackData.Serialized = ThrowException;
        var control = await scope.Start(x => x.Add<SharedCallbackData>());
        SharedCallbackData.Serialized = null;
        Assert.Empty(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData)));
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(SharedCallbackData)));
        control.GetCrystal<SharedCallbackData>().Data.Value = 1;
        await scope.Crash();
        control = await scope.Start(x => x.Add<SharedCallbackData>());
        Assert.Equal(1, control.GetCrystal<SharedCallbackData>().Data.Value);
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
        => SharedCallbackData.Serialized = null;

    private static void ThrowException()
        => throw new InvalidOperationException("The data cannot be serialized.");

    private static int GetValue(string path)
    {
        try
        {// The filer must be able to delete the file at the same time.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return SerializeHelper.TryDeserialize<CallbackData>(bytes, SaveFormat.Utf8, false, default).Data?.Value ?? 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {// The file is being written, or has been deleted.
            return 0;
        }
    }

    private static async Task<TData> GetData<TData>(StoragePoint<TData> point)
        where TData : class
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

    /// <summary>
    /// Represents a thread that never executes the posted continuations, because it waits for the result.
    /// </summary>
    private sealed class BlockedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
