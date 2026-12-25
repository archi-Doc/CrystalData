// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using ValueLink;

namespace CrashTest;

#pragma warning disable SA1600 // Elements should be documented
#pragma warning disable SA1611 // Element parameters should be documented
#pragma warning disable SA1618 // Generic type parameters should be documented

/// <summary>
/// An object whose data is changed and verified independently of the others.
/// </summary>
/// <param name="worker">The session.</param>
/// <param name="key">The unique name.</param>
public abstract class Target(Worker worker, string key)
{
    /// <summary>
    /// The state of an object that does not exist.
    /// </summary>
    public const string None = "-";

    /// <summary>
    /// The state of an object with default values.
    /// </summary>
    public const string Default = "0,0,0";

    private const int MaximumAttempts = 1_500;

    public string Key => key;

    /// <summary>
    /// Gets the semaphore that prevents other threads from changing the data at the same time.
    /// </summary>
    public SemaphoreSlim Gate { get; init; } = new(1, 1);

    /// <summary>
    /// Gets or sets the state in memory, or <see langword="null"/> if it is not known.
    /// </summary>
    public string? Expected { get; set; }

    /// <summary>
    /// Gets a value indicating whether the object belongs to a crystal that is created at run time.
    /// </summary>
    public bool IsRunTime { get; init; }

    /// <summary>
    /// Gets a value indicating whether a change changes the crystal itself. It can be lost at the moment when the crystal is released.
    /// </summary>
    public virtual bool IsInCrystal => false;

    /// <summary>
    /// Gets a value indicating whether a deletion changes the crystal itself.
    /// </summary>
    public virtual bool IsDeletedInCrystal => this.IsInCrystal;

    protected Worker Worker => worker;

    /// <summary>
    /// Converts the members to a state.
    /// </summary>
    /// <param name="first">The first member.</param>
    /// <param name="text">The text.</param>
    /// <param name="last">The last member.</param>
    /// <returns>The state.</returns>
    public static string ToState(int first, string? text, int last)
        => $"{first},{VersionedText.GetVersion(text)},{last}";

    /// <summary>
    /// Gets the state of a complete change.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <returns>The state.</returns>
    public static string ToState(int version)
        => $"{version},{version},{version}";

    /// <summary>
    /// Gets the current state.
    /// </summary>
    /// <returns>The state.</returns>
    public abstract Task<string> Read();

    /// <summary>
    /// Changes the data.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="length">The length of the text.</param>
    /// <returns><see langword="false"/> if nothing was changed.</returns>
    public abstract Task<bool> Change(int version, int length);

    /// <summary>
    /// Deletes the data.
    /// </summary>
    /// <returns><see langword="false"/> if nothing was changed.</returns>
    public virtual Task<bool> Delete()
        => Task.FromResult(false);

    /// <summary>
    /// Gets the identifier of the storage point.
    /// </summary>
    /// <returns>The identifier, or 0 if there is none.</returns>
    public virtual Task<ulong> GetPointId()
        => Task.FromResult(0ul);

    protected static string ToState(IVersioned? data)
        => data is null ? None : ToState(data.First, data.Text, data.Last);

    protected static void Apply(IVersioned data, int version, int length)
    {
        data.First = version;
        data.Text = VersionedText.Create(version, length);
        data.Last = version;
    }

    protected static void Apply(CommittedRecord.WriterClass writer, int version, int length)
    {
        writer.First = version;
        writer.Text = VersionedText.Create(version, length);
        writer.Last = version;
    }

    /// <summary>
    /// Waits before the next attempt, e.g. because the data is being released.
    /// </summary>
    /// <param name="attempt">The number of attempts.</param>
    /// <param name="reason">The reason why the attempt failed.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    protected Task Retry(int attempt, string reason)
        => attempt < MaximumAttempts ? Task.Delay(attempt < 5 ? 1 : 15) : throw new InvalidOperationException($"{key}: {reason}");

    /// <summary>
    /// Locks a storage point, and changes its data.
    /// </summary>
    /// <typeparam name="TData">The type of the data.</typeparam>
    /// <param name="getPoint">Gets the storage point, or <see langword="null"/> if its parent does not exist.</param>
    /// <param name="action">Changes the data. It returns <see langword="false"/> to try again.</param>
    /// <returns><see langword="true"/> if the data was changed; <see langword="false"/> if there is no parent; <see langword="null"/> if the storage point has been deleted.</returns>
    protected async Task<bool?> Lock<TData>(Func<Task<StoragePoint<TData>?>> getPoint, Func<TData, bool> action)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        for (var i = 0; true; i++)
        {
            if (await getPoint() is not { } point)
            {
                return false;
            }

            DataScopeResult result;
            using (var scope = await point.TryLock(AcquisitionMode.GetOrCreate, Worker.Timeout))
            {
                result = scope.Result;
                if (scope.IsValid && action(scope.Data))
                {
                    return true;
                }
            }

            if (result == DataScopeResult.Obsolete && i > 60)
            {// Otherwise, its parent has been released, and is loaded again.
                return null;
            }

            await this.Retry(result is DataScopeResult.Timeout or DataScopeResult.Shutdown ? MaximumAttempts : i, $"The storage point cannot be locked ({result}).");
        }
    }
}

/// <summary>
/// The members of a crystal.
/// </summary>
public sealed class ObjectTarget(Worker worker, string key, Func<string> get, Action<int, int> set) : Target(worker, key)
{
    public override bool IsInCrystal => true;

    public override Task<string> Read()
        => Task.FromResult(get());

    public override Task<bool> Change(int version, int length)
    {
        set(version, length);
        return Task.FromResult(true);
    }
}

/// <summary>
/// A storage point. If <paramref name="replace"/> is not <see langword="null"/>, it can be deleted, and is replaced afterwards.
/// </summary>
public sealed class PointTarget<TData>(Worker worker, string key, Func<Task<StoragePoint<TData>?>> getPoint, Action? replace = null) : Target(worker, key)
    where TData : class, IVersioned, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
{
    public override bool IsDeletedInCrystal => true;

    public override async Task<string> Read()
        => await getPoint() is { } point ? ToState(await point.TryGet(Worker.Timeout, default)) : None;

    public override async Task<bool> Change(int version, int length)
    {
        var result = await this.Lock(getPoint, ChangeData);
        if (result is null && replace is not null)
        {// The previous process ended after the storage point had been deleted, and before it was replaced.
            this.Worker.Replace(replace);
            result = await this.Lock(getPoint, ChangeData);
        }

        return result == true;

        bool ChangeData(TData data)
        {
            Apply(data, version, length);
            return true;
        }
    }

    public override async Task<bool> Delete()
    {
        if (replace is null || await getPoint() is not { } point)
        {
            return false;
        }

        await point.DeleteData();
        this.Worker.Replace(replace);
        return true;
    }

    public override async Task<ulong> GetPointId()
        => (await getPoint())?.PointId ?? 0;
}

/// <summary>
/// A storage point whose data is a string, and is replaced as a whole.
/// </summary>
public sealed class TextTarget(Worker worker, string key, Func<StoragePoint<string>> getPoint, Action replace) : Target(worker, key)
{
    public override bool IsDeletedInCrystal => true;

    public override async Task<string> Read()
        => await getPoint().TryGet(Worker.Timeout, default) is { } text ? ToState(VersionedText.GetVersion(text)) : None;

    public override async Task<bool> Change(int version, int length)
    {
        for (var i = 0; i < 60; i++)
        {
            getPoint().Set(VersionedText.Create(version, length));
            if (await this.Read() == ToState(version))
            {
                return true;
            }

            await this.Retry(i, string.Empty);
        }

        // See PointTarget.
        this.Worker.Replace(replace);
        getPoint().Set(VersionedText.Create(version, length));
        var state = await this.Read();
        return state == ToState(version) ? true : throw new InvalidOperationException($"{this.Key}: The data cannot be set ({state}).");
    }

    public override async Task<bool> Delete()
    {
        await getPoint().DeleteData();
        this.Worker.Replace(replace);
        return true;
    }

    public override Task<ulong> GetPointId()
        => Task.FromResult(getPoint().PointId);
}

/// <summary>
/// A record of a collection that is a crystal.
/// </summary>
public sealed class RecordTarget(Worker worker, string key, int id, Func<CommittedRecord.GoshujinClass> getRecords) : Target(worker, key)
{
    public override Task<string> Read()
        => Task.FromResult(ToState(getRecords().TryGet(id)));

    public override Task<bool> Change(int version, int length)
        => this.Write(x => Apply(x, version, length));

    public override Task<bool> Delete()
        => this.Write(x => x.Delete());

    internal static string ToState(CommittedRecord? record)
        => record is null ? None : ToState(record.First, record.Text, record.Last);

    internal static bool TryWrite(CommittedRecord.GoshujinClass records, int id, Action<CommittedRecord.WriterClass> action)
    {
        using var writer = records.TryLock(id, AcquisitionMode.GetOrCreate);
        if (writer is null)
        {// The collection is being released.
            return false;
        }

        action(writer);
        return writer.Commit() is not null || records.TryGet(id) is null;
    }

    private async Task<bool> Write(Action<CommittedRecord.WriterClass> action)
    {
        for (var i = 0; !TryWrite(getRecords(), id, action); i++)
        {
            await this.Retry(i, "The collection does not accept writers.");
        }

        return true;
    }
}

/// <summary>
/// A record of a collection that is the data of a storage point.
/// </summary>
public sealed class StoredRecordTarget(Worker worker, string key, int id, Func<StoragePoint<CommittedRecord.GoshujinClass>> getPoint) : Target(worker, key)
{
    public override async Task<string> Read()
        => RecordTarget.ToState((await getPoint().TryGet(Worker.Timeout, default))?.TryGet(id));

    public override Task<bool> Change(int version, int length)
        => this.Write(x => Apply(x, version, length));

    public override Task<bool> Delete()
        => this.Write(x => x.Delete());

    public override Task<ulong> GetPointId()
        => Task.FromResult(getPoint().PointId);

    private async Task<bool> Write(Action<CommittedRecord.WriterClass> action)
        => await this.Lock(() => Task.FromResult<StoragePoint<CommittedRecord.GoshujinClass>?>(getPoint()), x => RecordTarget.TryWrite(x, id, action)) == true
            ? true
            : throw new InvalidOperationException($"{this.Key}: The storage point has been deleted.");
}

/// <summary>
/// An object of a collection that is a crystal.
/// </summary>
public sealed class ItemTarget(Worker worker, string key, int id, Func<Item.GoshujinClass> getItems) : Target(worker, key)
{
    public override bool IsInCrystal => true;

    /// <summary>
    /// Gets or sets the storage point in the object.
    /// </summary>
    public Target Point { get; set; } = default!;

    public override Task<string> Read()
    {
        var items = getItems();
        using (items.LockObject.EnterScope())
        {
            return Task.FromResult(ToState(items.IdChain.FindFirst(id)));
        }
    }

    public Task<StoragePoint<Content>?> GetPoint()
    {
        var items = getItems();
        using (items.LockObject.EnterScope())
        {
            return Task.FromResult(items.IdChain.FindFirst(id)?.Point);
        }
    }

    public override Task<bool> Change(int version, int length)
    {
        var items = getItems();
        using (items.LockObject.EnterScope())
        {
            var item = items.IdChain.FindFirst(id);
            var isNew = item is null;
            item ??= new() { Id = id, };
            Apply(item, version, length);
            if (isNew)
            {
                items.Add(item);
            }
        }

        return Task.FromResult(true);
    }

    public override async Task<bool> Delete()
    {
        if (await this.GetPoint() is not { } point)
        {
            return false;
        }

        if (this.Point.Expected != None)
        {
            SessionLog.Write(SessionLog.DeletionStarted, this.Point.Key);
        }

        await point.DeleteData();
        if (this.Point.Expected != None)
        {
            SessionLog.Write(SessionLog.DeletionCompleted, this.Point.Key);
            this.Point.Expected = None;
        }

        var items = getItems();
        using (items.LockObject.EnterScope())
        {
            items.IdChain.FindFirst(id)!.Goshujin = default;
        }

        return true;
    }
}

/// <summary>
/// A storage point of a collection that is a crystal.
/// </summary>
public sealed class NumberedPointTarget(Worker worker, string key, int id, Func<NumberedPoint.GoshujinClass> getPoints) : Target(worker, key)
{
    public override async Task<string> Read()
        => getPoints().GetObject(id) is { } point ? ToState(await point.TryGet(Worker.Timeout, default)) : None;

    public override async Task<bool> Change(int version, int length)
    {
        for (var i = 0; true; i++)
        {
            DataScopeResult result;
            using (var scope = await getPoints().TryLock(id, AcquisitionMode.GetOrCreate, Worker.Timeout))
            {
                result = scope.Result;
                if (scope.IsValid)
                {
                    Apply(scope.Data, version, length);
                    return true;
                }
            }

            await this.Retry(result is DataScopeResult.Timeout or DataScopeResult.Shutdown ? int.MaxValue : i, $"The storage point cannot be locked ({result}).");
        }
    }

    public override async Task<bool> Delete()
    {
        for (var i = 0; true; i++)
        {
            var result = await getPoints().Delete(id);
            if (result == DataScopeResult.Deleted || (result == DataScopeResult.NotFound && getPoints().GetObject(id) is null))
            {
                return true;
            }

            await this.Retry(result == DataScopeResult.NotFound ? int.MaxValue : i, $"The storage point cannot be deleted ({result}).");
        }
    }

    public override Task<ulong> GetPointId()
        => Task.FromResult(getPoints().GetObject(id)?.PointId ?? 0);
}
