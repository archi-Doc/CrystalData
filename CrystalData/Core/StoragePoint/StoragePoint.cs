// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CrystalData.Internal;
using Tinyhand.IO;

namespace CrystalData;

#pragma warning disable SA1204 // Static elements should appear before instance elements
#pragma warning disable SA1401 // Fields should be private

/// <summary>
/// Holds data that is saved in its own file, loaded at the first access, and released when too much memory is used.
/// </summary>
/// <typeparam name="TData">The data type: a class that Tinyhand can serialize, including <c>byte[]</c>, <see cref="string"/>, and a <c>GoshujinClass</c>.</typeparam>
/// <remarks>
/// <b>Declaration</b>: use it as a member of a class with <c>[TinyhandObject(Structural = true)]</c>, and set <see cref="CrystalConfiguration.StorageConfiguration"/> of the crystal.
/// Without a storage, the data is saved as a part of the crystal, and its changes are not recorded in the journal.<br/>
/// <b>Reading</b>: <see cref="TryGet()"/>. <b>Changing</b>: <see cref="TryLock(AcquisitionMode, Func{IStructuralObject, TData}?)"/>.
/// Do not keep a reference to the data, and do not change it outside a scope: changes of an object that has been released are not saved.<br/>
/// <b>Threads</b>: the methods can be called by several threads, but the data is only protected in a scope.<br/>
/// <b>Saving</b>: changes of structural data are saved automatically. If <typeparamref name="TData"/> is not structural, call <see cref="AddToSaveQueue()"/> after a change.<br/>
/// <b>Deleting</b>: call <see cref="DeleteData(DateTime, bool)"/>. Removing or replacing the storage point does not delete its files.<br/>
/// <b>Derived classes</b>: use keys from 1, because key 0 is reserved. A derived class always needs a storage; without it, the data is not saved.
/// </remarks>
/// <example>
/// <code>
/// [TinyhandObject(Structural = true)]
/// public partial class Document
/// {
///     [Key(0)]
///     public partial StoragePoint&lt;Content&gt; Content { get; set; } = new();
/// }
///
/// using (var scope = await document.Content.TryLock(AcquisitionMode.GetOrCreate))
/// {
///     if (scope.IsValid)
///     {
///         scope.Data.Text = "Hello";
///     }
/// }
///
/// var content = await document.Content.TryGet(); // null if there is no data.
/// </code>
/// </example>
[TinyhandObject(ExplicitKeysOnly = true, ReservedKeyCount = 1)]
public partial class StoragePoint<TData> : ITinyhandSerializable<StoragePoint<TData>>, ITinyhandReconstructable<StoragePoint<TData>>, ITinyhandCloneable<StoragePoint<TData>>, IStructuralObject, IDataLocker<TData>
    where TData : class
{// object:16, ulong:8, StorageObject:8, Structural: 20
    #region FiendAndProperty

    /// <summary>
    /// The identifier of the data in the storage. Do not change it.
    /// </summary>
    [Key(0)]
    protected ulong pointId; // Lock:StorageControl

    private StorageObject? storageObject; // Lock:StorageControl

    private bool isPointIdUnrecorded; // Whether the data was moved to a storage map, but the identifier may not have been recorded in the journal of the parent.

    /// <summary>
    /// Gets the identifier of the data in the storage, or 0 if no data has been assigned.
    /// </summary>
    public ulong PointId => this.pointId;

    ref byte IDataLocker<TData>.GetProtectionStateRef() => ref this.GetOrCreateStorageObject().protectionState;

    /// <summary>
    /// Gets the identifier of <typeparamref name="TData"/>, which is saved with the data.
    /// </summary>
    public uint TypeIdentifier => TinyhandTypeIdentifier.GetTypeIdentifier<TData>();

    /// <summary>
    /// Gets a value indicating whether the data has its own file. It is <see langword="false"/> if the crystal has no storage, or if this object does not belong to a crystal yet.
    /// </summary>
    public bool IsEnabled => this.GetOrCreateStorageObject().IsEnabled;

    /// <summary>
    /// Gets a value indicating whether the data is locked by a scope, or by an operation such as saving.
    /// </summary>
    public bool IsLocked => this.storageObject?.IsLocked == true;

    /// <summary>
    /// Gets a value indicating whether the data has been deleted. A deleted storage point cannot be used again.
    /// </summary>
    public bool IsDeleted => this.storageObject?.IsDeleted == true;

    /// <summary>
    /// Gets a value indicating whether the data always stays in memory, see <see cref="PinData"/>.
    /// </summary>
    public bool IsPinned => this.storageObject?.IsPinned == true;

    /// <summary>
    /// Gets a value indicating whether locking has been disabled with <c>scope.SetControlState(DataControlState.NotLockable)</c>. Only <see cref="AcquisitionMode.GetOnlyIgnoreState"/> can still lock the data.
    /// </summary>
    public bool IsNotLockable => this.storageObject?.IsNotLockable == true;

    #endregion

    static StoragePoint()
    {
        // Generated structural replay resolves closed generic members through the formatter registry.
        if (Tinyhand.Resolvers.GeneratedResolver.Instance.TryGetFormatter<StoragePoint<TData>>() is null)
        {
            Tinyhand.Resolvers.GeneratedResolver.Instance.SetFormatter(new Tinyhand.Formatters.TinyhandObjectFormatter<StoragePoint<TData>>());
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="StoragePoint{TData}"/> class without data.
    /// </summary>
    public StoragePoint()
    {
    }

    /// <summary>
    /// Replaces the data. Prefer <see cref="TryLock(AcquisitionMode, Func{IStructuralObject, TData}?)"/>, because other code can still use the old object.
    /// </summary>
    /// <param name="data">The new data.</param>
    /// <remarks>This method waits until the data is not locked. It has no effect if the data is pinned, or if <see cref="TryLock(AcquisitionMode, Func{IStructuralObject, TData}?)"/> would return <see cref="DataScopeResult.Obsolete"/>.</remarks>
    public void Set(TData data)
        => this.GetOrCreateStorageObject().Set(data);

    #region IDataLocker

    /// <summary>
    /// Gets the data without locking it, and loads it if necessary. It never creates data.
    /// </summary>
    /// <param name="timeout">The maximum time to wait if the data is not in memory. <see cref="TimeSpan.Zero"/> does not wait for a lock.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The data, or <see langword="null"/> if there is no data, if it has been deleted, or after a timeout or a cancellation.</returns>
    /// <remarks>
    /// The result is the live object. While another thread changes it in a scope, you can see a part of the changes. For consistent data, use <see cref="TryLock(AcquisitionMode, Func{IStructuralObject, TData}?)"/> with <see cref="AcquisitionMode.GetOnly"/>.
    /// </remarks>
    /// <exception cref="IOException">A file that is required exists but cannot be read. Try it again later.</exception>
    public ValueTask<TData?> TryGet(TimeSpan timeout, CancellationToken cancellationToken)
        => this.GetOrCreateStorageObject().TryGet<TData>(timeout, cancellationToken);

    /// <summary>
    /// Gets the data without locking it, and loads it if necessary. It never creates data, and waits up to <see cref="ValueLinkSettings.LockTimeout"/> (1 second).
    /// </summary>
    /// <returns>The data, or <see langword="null"/> if there is no data, if it has been deleted, or after the timeout.</returns>
    /// <remarks>
    /// The result is the live object. While another thread changes it in a scope, you can see a part of the changes. For consistent data, use <see cref="TryLock(AcquisitionMode, Func{IStructuralObject, TData}?)"/> with <see cref="AcquisitionMode.GetOnly"/>.
    /// </remarks>
    /// <exception cref="IOException">A file that is required exists but cannot be read. Try it again later.</exception>
    public ValueTask<TData?> TryGet()
        => this.GetOrCreateStorageObject().TryGet<TData>(ValueLinkSettings.LockTimeout, default);

    /*/// <summary>
    /// Asynchronously gets the data associated with this storage point, or creates it if it does not exist.
    /// </summary>
    /// <returns>
    /// A <see cref="ValueTask{TData}"/> representing the asynchronous operation. The result contains the data.
    /// </returns>
    public ValueTask<TData> GetOrCreate()
        => this.GetOrCreateStorageObject().GetOrCreate<TData>();*/

    /// <summary>
    /// Loads or creates the data, and locks it, so that it can be changed.
    /// </summary>
    /// <param name="acquisitionMode">
    /// <see cref="AcquisitionMode.GetOrCreate"/>, <see cref="AcquisitionMode.GetOnly"/> to fail if there is no data, or <see cref="AcquisitionMode.CreateOnly"/> to fail if there is data.
    /// </param>
    /// <param name="timeout">The maximum time to wait for the lock. <see cref="TimeSpan.Zero"/> does not wait.</param>
    /// <param name="cancellationToken">A token to cancel the wait. The result is <see cref="DataScopeResult.Timeout"/>.</param>
    /// <param name="factory">Creates the new data from this storage point. By default, the data is created with default values.</param>
    /// <returns>
    /// The scope. <b>Check <see cref="DataScope{TData}.IsValid"/>, and always dispose the scope.</b> <see cref="DataScope{TData}.Result"/> is the reason of a failure:
    /// <see cref="DataScopeResult.NotFound"/>, <see cref="DataScopeResult.AlreadyExists"/>, <see cref="DataScopeResult.Timeout"/>, <see cref="DataScopeResult.Obsolete"/> (deleted, or never used before the object that contains this storage point was released: get this storage point again),
    /// <see cref="DataScopeResult.NotLockable"/> (see <see cref="IsNotLockable"/>), or <see cref="DataScopeResult.Shutdown"/> (<see cref="CrystalControl.StoreAndRip(CancellationToken)"/> has started).
    /// </returns>
    /// <remarks>
    /// The lock is not reentrant. A scope can be held across <see langword="await"/>, but dispose it before you save this storage point or the crystal that contains it.
    /// Do not copy the scope. If you lock a parent and a child, always lock the parent first.
    /// </remarks>
    /// <exception cref="IOException">A file that is required exists but cannot be read. Try it again later.</exception>
    public ValueTask<DataScope<TData>> TryLock(AcquisitionMode acquisitionMode, TimeSpan timeout, CancellationToken cancellationToken = default, Func<IStructuralObject, TData>? factory = default)
        => this.GetOrCreateStorageObject().TryLock<TData>(this, acquisitionMode, timeout, cancellationToken, factory);

    /// <summary>
    /// Loads or creates the data, and locks it, so that it can be changed. It waits up to <see cref="ValueLinkSettings.LockTimeout"/> (1 second) for the lock.
    /// </summary>
    /// <param name="acquisitionMode">
    /// <see cref="AcquisitionMode.GetOrCreate"/> (default), <see cref="AcquisitionMode.GetOnly"/> to fail if there is no data, or <see cref="AcquisitionMode.CreateOnly"/> to fail if there is data.
    /// </param>
    /// <param name="factory">Creates the new data from this storage point. By default, the data is created with default values.</param>
    /// <returns>
    /// The scope. <b>Check <see cref="DataScope{TData}.IsValid"/>, and always dispose the scope.</b> <see cref="DataScope{TData}.Result"/> is the reason of a failure:
    /// <see cref="DataScopeResult.NotFound"/>, <see cref="DataScopeResult.AlreadyExists"/>, <see cref="DataScopeResult.Timeout"/>, <see cref="DataScopeResult.Obsolete"/> (deleted, or never used before the object that contains this storage point was released: get this storage point again),
    /// <see cref="DataScopeResult.NotLockable"/> (see <see cref="IsNotLockable"/>), or <see cref="DataScopeResult.Shutdown"/> (<see cref="CrystalControl.StoreAndRip(CancellationToken)"/> has started).
    /// </returns>
    /// <remarks>
    /// The lock is not reentrant. A scope can be held across <see langword="await"/>, but dispose it before you save this storage point or the crystal that contains it.
    /// Do not copy the scope. If you lock a parent and a child, always lock the parent first.
    /// </remarks>
    /// <exception cref="IOException">A file that is required exists but cannot be read. Try it again later.</exception>
    /// <example>
    /// <code>
    /// using (var scope = await point.TryLock())
    /// {
    ///     if (scope.IsValid)
    ///     {
    ///         scope.Data.Text = "Hello";
    ///     }
    ///     else
    ///     {
    ///         Console.WriteLine($"Not locked: {scope.Result}");
    ///     }
    /// }
    /// </code>
    /// </example>
    public ValueTask<DataScope<TData>> TryLock(AcquisitionMode acquisitionMode = AcquisitionMode.GetOrCreate, Func<IStructuralObject, TData>? factory = default)
        => this.GetOrCreateStorageObject().TryLock<TData>(this, acquisitionMode, ValueLinkSettings.LockTimeout, default, factory);

    /// <summary>
    /// Releases the lock. The scope calls it when it is disposed: dispose the scope instead of calling this method.
    /// </summary>
    public void Unlock() => this.GetOrCreateStorageObject().Unlock();

    /// <summary>
    /// Loads or creates the data, and keeps it in memory. It does not lock the data.
    /// </summary>
    /// <returns>The data. It is not released until it is unpinned.</returns>
    /// <remarks>
    /// Pinned data does not count for <see cref="CrystalOptions.MemoryUsageLimit"/>. To unpin it, lock it and call <c>scope.SetControlState(DataControlState.None)</c>.<br/>
    /// If a release of the data has begun, but waits for a writer of a <c>RepeatableRead</c> collection in the data, this method also waits for it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The storage point has been deleted, or was never used before the object that contains it was released.</exception>
    /// <exception cref="IOException">A file that is required cannot be read or written. Try it again later.</exception>
    public ValueTask<TData> PinData()
        => this.GetOrCreateStorageObject().PinData<TData>();

    /// <summary>
    /// Saves the data after <see cref="CrystalOptions.SaveDelay"/>. Call it after changes that are not detected, for example of a <c>byte[]</c>.
    /// </summary>
    public void AddToSaveQueue()
        => ((IStructuralRoot)this.GetOrCreateStorageObject()).AddToSaveQueue();

    #endregion

    /// <summary>
    /// Determines whether the data of two storage points is equal, using <see cref="object.Equals(object)"/>. The data is loaded synchronously if necessary.
    /// </summary>
    /// <param name="other">The other storage point.</param>
    /// <returns><see langword="true"/> if the data is equal, or if both have no data; otherwise, <see langword="false"/>.</returns>
    public bool DataEquals(StoragePoint<TData> other)
    {
        var data = this.GetDataSynchronously();
        var otherData = other.GetDataSynchronously();
        if (data is null)
        {
            return otherData is null;
        }
        else
        {
            return data.Equals(otherData);
        }
    }

    /// <summary>
    /// Determines whether the data is equal to an object, using <see cref="object.Equals(object)"/>. The data is loaded synchronously if necessary.
    /// </summary>
    /// <param name="otherData">The object to compare, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the data is equal, or if there is no data and <paramref name="otherData"/> is <see langword="null"/>; otherwise, <see langword="false"/>.</returns>
    public bool DataEquals(TData? otherData)
    {
        var data = this.GetDataSynchronously();
        if (data is null)
        {
            return otherData is null;
        }
        else
        {
            return data.Equals(otherData);
        }
    }

    /// <summary>
    /// Deletes the latest version in the storage, to simulate a damaged file. This method is for tests.
    /// </summary>
    public void DeleteLatestStorageForTest()
        => this.GetOrCreateStorageObject().DeleteLatestStorageForTest();

    #region IStructuralObject

    IStructuralRoot? IStructuralObject.StructuralRoot { get; set; }

    IStructuralObject? IStructuralObject.StructuralParent { get; set; }

    int IStructuralObject.StructuralKey { get; set; }

    /// <summary>
    /// Saves the data now, and optionally removes it from memory.
    /// </summary>
    /// <param name="storeMode">
    /// <see cref="StoreMode.StoreOnly"/> to keep the data in memory,
    /// <see cref="StoreMode.TryRelease"/> to release it if it is not locked, or
    /// <see cref="StoreMode.ForceRelease"/> to wait for the lock, and to release it even if a <c>RepeatableRead</c> collection has a writer. Changes that the writer commits later are lost.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the data was saved, or has not changed; <see langword="false"/> if it is in use, and was not saved or released.
    /// </returns>
    /// <remarks>
    /// <see cref="StoreMode.TryRelease"/> also fails if a storage point in the data is locked, or a <c>RepeatableRead</c> collection in the data has a writer.
    /// In the second case, collections that are members of the data accept new writers only after the writer has finished, and the background task has released the data. Pinned data is saved, but stays in memory.<br/>
    /// Without a storage (<see cref="IsEnabled"/> is <see langword="false"/>), the data is not saved by this method. Save the crystal that contains it.<br/>
    /// Dispose your scopes before you await this method. Otherwise, it waits forever.<br/>
    /// The journal and the metadata of the storage are not saved. After a crash, new data can therefore be missing. Call <see cref="CrystalControl.Store(CancellationToken)"/> if everything must be on the disk.
    /// </remarks>
    /// <exception cref="IOException">The data cannot be saved.</exception>
    public Task<bool> StoreData(StoreMode storeMode)
    {
        if (this.storageObject is { } storageObject)
        {
            return storageObject.StorePointData(storeMode);
        }
        else
        {
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Waits until the data is not locked, and deletes it with its files, including the storage points in the data.
    /// </summary>
    /// <param name="forceDeleteAfter">The UTC time after which the scopes of this storage point, and of the storage points in the data, are ignored. By default, there is no limit.</param>
    /// <param name="writeJournal">Not used.</param>
    /// <returns>A task that completes when the data has been deleted.</returns>
    /// <remarks>
    /// Do not call this method while you hold a scope of this storage point, because it waits for the scope. Call <c>scope.UnlockAndDelete()</c> instead.<br/>
    /// The files are deleted when the journal, or the metadata of the storage if there is no journal, has been saved. A crash before that restores the data.<br/>
    /// The storage point cannot be used again: assign a new <see cref="StoragePoint{TData}"/>.
    /// </remarks>
    /// <exception cref="IOException">The file exists but cannot be read, so the storage points in the data cannot be found. Call this method again.</exception>
    public virtual Task DeleteData(DateTime forceDeleteAfter = default, bool writeJournal = true)
        => ReplayScope.IsActive ? Task.CompletedTask : this.GetOrCreateStorageObject().DeleteData(forceDeleteAfter); // The deletion of the point has its own journal record.

    /*void IStructuralObject.SetupStructure(IStructuralObject? parent, int key)
    {
        ((IStructuralObject)this).StructuralRoot = parent?.StructuralRoot;

        if (this.storageObject is not null)
        {
            if (parent?.StructuralRoot is ICrystal crystal)
            {
                StorageControl.Default.GetOrCreate<TData>(ref this.pointId, ref this.storageObject, crystal.Storage.StorageMap);
            }

            ((IStructuralObject)this.storageObject).SetupStructure(parent, key);
        }
    }*/

    bool IStructuralObject.ProcessJournalRecord(ref TinyhandReader reader)
    {
        if (reader.TryReadJournalRecord(out JournalRecordType record))
        {
            if (record == JournalRecordType.Value)
            {
                this.pointId = reader.ReadUInt64();
                this.storageObject = null;
                return true;
            }
            else if (record == JournalRecordType.AddCustom)
            {// The data of this point was moved to the storage, see StorageObject.RecordPointId(). It is ignored if another point was assigned in the meantime.
                var pointId = reader.ReadUInt64();
                if (this.pointId == 0)
                {
                    this.pointId = pointId;
                    this.storageObject = null;
                }

                return true;
            }
        }

        return false;
    }

    #endregion

    Task IDataLocker<TData>.DeletePoint(DateTime forceDeleteAfter, bool writeJournal)
        => ReplayScope.IsActive ? Task.CompletedTask : this.GetOrCreateStorageObject().DeleteData(forceDeleteAfter);

    #region Tinyhand

    static void ITinyhandSerializable<StoragePoint<TData>>.Serialize(ref TinyhandWriter writer, scoped ref StoragePoint<TData>? v, TinyhandSerializerOptions options)
    {
        if (v is null)
        {
            writer.WriteNil();
        }
        else if (SnapshotScope.StorageObjects is { } storageObjects)
        {// The point may not have been accessed since the journal was applied to its data.
            var storageMap = v.GetStorageMap();
            if ((v.storageObject ?? storageMap.StorageControl.TryGet(v.pointId, storageMap)) is { } x)
            {
                storageObjects.Add(x);
            }

            writer.Write(v.pointId);
        }
        else if (v.storageObject is null)
        {// In-class
            writer.Write(v.pointId);
        }
        else
        {// StorageObject (In-class or Storage disabled)
            var storageObject = v.storageObject;
            if (!storageObject.IsEnabled && storageObject.HasData && !ReplayScope.IsActive)
            {
                var storageMap = v.GetStorageMap();
                if (storageMap.IsEnabled)
                {// Assign a new PointId and move it to the appropriate StorageMap.
                    var entered = storageObject.TryEnter(); // The data can be moved while it is locked (e.g. an object is added to a crystal in the scope).
                    v.MoveToStorageMap(storageObject, storageMap, entered);
                    if (entered)
                    {
                        storageObject.Exit();
                    }
                }
            }
            else if (!storageObject.IsRestorable && storageObject.IsStoredInParent && !ReplayScope.IsActive)
            {// Another thread is moving the data, or its file could not be written.
                storageObject.RecordInlineData(false);
            }

            storageObject.SerializeStoragePoint(ref writer, options);
            if (storageObject.IsMoving && storageObject.IsStoredInParent && !SnapshotScope.IsActive && !ReplayScope.IsActive)
            {// The parent is probably written to the journal (e.g. it is added to a collection). This is tested after the identifier has been written, since another thread can move the data in between.
                storageObject.storageControl.HoldJournal(storageObject);
            }
        }
    }

    static unsafe void ITinyhandSerializable<StoragePoint<TData>>.Deserialize(ref TinyhandReader reader, scoped ref StoragePoint<TData>? v, TinyhandSerializerOptions options)
    {
        if (reader.TryReadNil())
        {
            v = default;
            return;
        }

        v ??= new();
        if (reader.TryReadUInt64(out var pointId))
        {
            // If the type is interger, it is treated as PointId; otherwise, deserialization is attempted as TData (since TData is not expected to be of interger type, this should generally work without issue).
            v.pointId = pointId;
            v.storageObject = null;
        }
        else
        {
            v.SetInlineData(TinyhandSerializer.Deserialize<TData>(ref reader, options) ?? TinyhandSerializer.Reconstruct<TData>(options), true);
        }
    }

    static unsafe void ITinyhandReconstructable<StoragePoint<TData>>.Reconstruct([NotNull] scoped ref StoragePoint<TData>? v, TinyhandSerializerOptions options)
    {
        v ??= new();
    }

    static unsafe StoragePoint<TData>? ITinyhandCloneable<StoragePoint<TData>>.Clone(scoped ref StoragePoint<TData>? v, TinyhandSerializerOptions options)
    {
        if (v is null)
        {
            return null;
        }

        var obj = new StoragePoint<TData>();
        if (v.storageObject is { IsEnabled: false, HasData: true, } storageObject)
        {// The point holds the only copy of the data.
            obj.SetInlineData(TinyhandSerializer.Clone(storageObject.GetData<TData>(), options)!, storageObject.IsStoredInParent);
        }
        else
        {
            obj.pointId = v.pointId;
            if (v.storageObject is { IsMoving: true, } movingObject)
            {// It is necessary to serialize the copy, see HoldJournal().
                obj.storageObject = movingObject;
            }
        }

        return obj;
    }

    #endregion

    private TData? GetDataSynchronously()
    {
        var task = this.TryGet();
        return task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
    }

    private StorageObject GetOrCreateStorageObject()
    {
        var storageObject = Volatile.Read(ref this.storageObject);
        if (storageObject is not null && storageObject.IsEnabled)
        {
            if (this.isPointIdUnrecorded)
            {
                this.TryRecordPointId(storageObject);
            }

            return storageObject;
        }

        var storageMap = this.GetStorageMap();
        if (ReplayScope.IsActive)
        {// The restored data can refer to a point that does not exist in the current map.
            return storageObject ?? storageMap.StorageControl.TryGet(this.pointId, storageMap) ?? CreateDisabledStorageObject();
        }

        if (storageObject is not null)
        {
            if (!storageMap.IsEnabled || storageObject.IsDeleted)
            {
                storageObject.SetOwner(this);
                return storageObject;
            }
            else if (storageObject.HasData || this.pointId == 0)
            {// The data was set before the point belonged to a crystal, or was loaded from the parent.
                if (storageObject.TryEnter())
                {// If the data is in use, it is moved at the next access or when the parent is saved.
                    try
                    {
                        this.MoveToStorageMap(storageObject, storageMap, true);
                        if (storageObject.IsEnabled)
                        {
                            this.TryRecordPointId(storageObject);
                        }
                        else if (!storageObject.HasData)
                        {
                            return CreateObsoleteStorageObject();
                        }
                    }
                    finally
                    {
                        storageObject.Exit();
                    }
                }

                return storageObject;
            }
            else if (storageObject.IsLocked)
            {
                return storageObject;
            }

            Volatile.Write(ref this.storageObject, null); // The point was accessed while it did not belong to a crystal.
        }

        var previousPointId = this.pointId;
        storageMap.StorageControl.GetOrCreate<TData>(ref this.pointId, ref this.storageObject, storageMap, this);
        storageObject = this.storageObject;
        if (storageObject is null)
        {
            return CreateObsoleteStorageObject();
        }

        storageObject.SetTypeIdentifier<TData>(); // If the TypeIdentifier is changed, serialization becomes impossible, so update it.
        if (!storageMap.IsEnabled)
        {
            storageObject.SetOwner(this);
        }

        if (this.pointId != previousPointId)
        {
            this.TryRecordPointId(storageObject);
        }

        return storageObject;
    }

    private static StorageObject CreateDisabledStorageObject()
    {
        ulong pointId = 0;
        StorageObject? storageObject = null;
        StorageMap.Disabled.StorageControl.GetOrCreate<TData>(ref pointId, ref storageObject, StorageMap.Disabled);
        storageObject!.SetTypeIdentifier<TData>(); // If the TypeIdentifier is changed, serialization becomes impossible, so update it.
        return storageObject;
    }

    /// <summary>
    /// Creates the object of a point without an identifier whose parent has been released. New data would be lost without notice, since the parent is not saved again.
    /// </summary>
    private static StorageObject CreateObsoleteStorageObject()
    {
        var storageObject = CreateDisabledStorageObject();
        ObjectProtectionStateHelper.ForceDelete(ref storageObject.protectionState);
        return storageObject;
    }

    private void SetInlineData(TData data, bool isStoredInParent)
    {// The data is stored in the parent until it is moved to a storage map.
        var storageObject = CreateDisabledStorageObject();
        storageObject.Set(data);
        storageObject.SetOwner(this);
        if (isStoredInParent)
        {
            storageObject.SetStoredInParent();
        }

        this.pointId = 0;
        this.storageObject = storageObject;
    }

    /// <summary>
    /// Moves the data stored in the parent to the storage map, so that it is saved independently and its changes are recorded.
    /// </summary>
    private void MoveToStorageMap(StorageObject storageObject, StorageMap storageMap, bool isLocked)
    {
        StorageObject? reference = storageObject;
        var file = isLocked ? default : storageObject.CreateFirstFile(storageMap);
        if (!storageMap.StorageControl.GetOrCreate<TData>(ref this.pointId, ref reference, storageMap, this, file) && file is not null)
        {// Another thread has moved the data.
            storageMap.Migration!.DiscardFile(file);
        }

        if (!storageObject.IsEnabled)
        {// The parent has been released, so the data stays in it.
            return;
        }

        storageObject.RecordInlineData(isLocked);
        this.isPointIdUnrecorded = true;
    }

    /// <summary>
    /// Records the identifier in the journal of the parent. If the data cannot be restored yet, the parent must keep the previous data, and the identifier is recorded later.
    /// </summary>
    private void TryRecordPointId(StorageObject storageObject)
    {
        if (!storageObject.storageControl.TryPostponeRecord(storageObject, this) &&
            ((IStructuralObject)this).TryGetJournalWriter(out var root, out var writer, true))
        {
            writer.Write(JournalRecordType.Value);
            writer.Write(this.pointId);
            root.AddJournalAndDispose(ref writer);
        }

        this.isPointIdUnrecorded = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StorageMap GetStorageMap()
    {
        if (((IStructuralObject)this).StructuralRoot is ICrystal crystal)
        {
            return crystal.Storage.StorageMap;
        }
        else if (((IStructuralObject)this).StructuralRoot is StorageObject storageObject)
        {
            return storageObject.storageMap;
        }
        else
        {
            return StorageMap.Disabled;
        }
    }
}
