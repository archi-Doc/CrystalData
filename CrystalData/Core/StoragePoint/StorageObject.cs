// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Arc;
using CrystalData.Journal;
using Tinyhand.IO;

namespace CrystalData.Internal;

#pragma warning disable SA1202 // Elements should be ordered by access
#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
#pragma warning disable SA1401 // Fields should be private

/// <summary>
/// The internal state of a storage point: its data, its versions, and its lock. Applications use <see cref="StoragePoint{TData}"/>.
/// </summary>
[TinyhandObject(ExplicitKeysOnly = true)]
[ValueLinkObject]
public sealed partial class StorageObject : SemaphoreLock, IStructuralObject, IStructuralRoot, IDataUnlocker, IEquatable<StorageObject>
{
    // object:(16), protectionState:4, pointId:8, typeIdentifier:4, storageId:24x3, storageMap:8, onMemoryPrevious:8, onMemoryNext:8, saveQueueTime:4, saveQueuePrevious:8, saveQueueNext:8, data:8, owner:8, size:4, recordState:4, unsavedPosition:8, Goshujin:8, Link:4+4, SemaphoreLock:39

    /// <summary>
    /// The maximum number of versions for each storage point.
    /// </summary>
    public const int MaxHistories = 3;
    private const uint RecordAdding = 1;
    private const uint RecordAdded = 0x100;
    private const uint RecordAddingMask = RecordAdded - 1;
    private const int MaxStoreAttempts = 3;
    private const int MinimumReleaseInterval = 10; // The interval at which PinData() tries to complete a suspended release (milliseconds).
    private const int MaximumReleaseInterval = 1_000;
    private const int RecordOverhead = 32; // The maximum length of a record other than its value: header(4), locators and plane(1 + 5, 1 + 9), type(1).

    private static readonly TimeSpan MaximumLockTimeout = TimeSpan.FromDays(1); // The timeout of a timer is limited.

    #region FieldAndProperty

    internal DataControlState dataControlState; // Lock:StorageControl
    internal byte protectionState;
    private bool isStoredInParent; // Whether the parent was loaded or serialized with the data, so that its file can contain the only copy.
    private bool isUnrestorable; // Volatile, Lock:StorageControl (write) Whether the data was moved from the parent, but is neither recorded in the journal nor written to a storage file.
    private bool isFirstFilePending; // Volatile, Lock:StorageControl (write) Whether the object refers to its first file, which has not been written yet.
    private bool isJournalHeld; // Lock:StorageControl Whether a journal record that is not saved yet replaces the data in the parent, although the data cannot be restored without the parent.
    private volatile bool isReleaseSuspended; // Lock:this (write) Whether some RepeatableRead collections in the data are closed, although the data could not be released.
    internal bool isRecentlyUsed; // No lock: Whether the data has been used since StorageControl.ReleaseStorage() examined the object, see StorageControl.UpdateLink().

    [Key(0)]
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered, GenerateValue = false)]
    private ulong pointId; // Lock:StorageControl

    [Key(1)]
    private uint typeIdentifier; // Lock:StorageControl

    [Key(2)]
    internal StorageId storageId0; // Lock:StorageControl

    [Key(3)]
    internal StorageId storageId1; // Lock:StorageControl

    [Key(4)]
    internal StorageId storageId2; // Lock:StorageControl

    internal StorageMap storageMap; // Lock:StorageControl

    internal StorageObject? onMemoryPrevious; // Lock:StorageControl
    internal StorageObject? onMemoryNext; // Lock:StorageControl

    internal int saveQueueTime; // Lock:StorageControl System time in seconds registered in the save queue
    internal StorageObject? saveQueuePrevious; // Lock:StorageControl
    internal StorageObject? saveQueueNext; // Lock:StorageControl

    private object? data; // Lock:this
    private IStructuralObject? owner; // The storage point that holds this object, if the storage is disabled, or if its identifier is recorded after the data has been moved.
    internal int size; // Lock:StorageControl

    private uint recordState; // Interlocked: the number of journal records being added (lower 8 bits), and the number of changes and records added (upper 24 bits).
    private ulong unsavedPosition; // Interlocked: the journal position of the first change that is not reflected in the latest storage file (0: none).

    /// <inheritdoc/>
    public IStructuralRoot? StructuralRoot
    {
        get => this;
        set { }
    }

    /// <inheritdoc/>
    public IStructuralObject? StructuralParent
    {
        get => default;
        set { }
    }

    /// <inheritdoc/>
    public int StructuralKey
    {
        get => -1;
        set { }
    }

    /// <summary>
    /// Gets the identifier of the storage point.
    /// </summary>
    public ulong PointId => this.pointId;

    /// <summary>
    /// Gets the identifier of the data type.
    /// </summary>
    public uint TypeIdentifier => this.typeIdentifier;

    /// <summary>
    /// Gets the estimated size of the data in memory, in bytes.
    /// </summary>
    public int Size => this.size;

    internal StorageControl storageControl => this.storageMap.StorageControl;

    internal bool IsEnabled => this.storageMap.IsEnabled;

    internal bool HasData => this.data is not null;

    /// <summary>
    /// Gets a value indicating whether the object belongs to the lists of <see cref="StorageControl"/>. The caller must hold the StorageControl lock.
    /// </summary>
    internal bool IsInMemory => this.data is not null && !this.IsDeleted;

    internal bool IsReplayed => this.storageMap.IsReplayed;

    /// <summary>
    /// Gets a value indicating whether the object is in one of the lists of <see cref="StorageControl"/>, which contain the objects to be saved and released.
    /// </summary>
    internal bool IsLinked => this.onMemoryNext is not null;

    /// <summary>
    /// Gets a value indicating whether the data could not be released, and some of its collections may reject new writers until the release is completed.
    /// </summary>
    internal bool IsReleaseSuspended => this.isReleaseSuspended;

    /// <summary>
    /// Gets a value indicating whether the data can be restored from the journal or the storage file, if it was moved from the parent.
    /// </summary>
    internal bool IsRestorable => !Volatile.Read(ref this.isUnrestorable);

    /// <summary>
    /// Gets a value indicating whether the object refers to its first file, which is being written.
    /// </summary>
    internal bool IsFirstFilePending => Volatile.Read(ref this.isFirstFilePending);

    /// <summary>
    /// Gets a value indicating whether the data was moved from the parent, and cannot be restored without it after a crash. In this case, the parent must not refer to this object in a saved journal or file.
    /// </summary>
    internal bool IsMoving => !this.IsRestorable || this.IsFirstFilePending;

    /// <summary>
    /// Gets a value indicating whether the file of the parent can contain the only copy of the data. In this case, the parent must not be saved before the data can be restored without it.
    /// </summary>
    internal bool IsStoredInParent => this.isStoredInParent;

    /// <summary>
    /// Gets the journal position of the first change that is not reflected in the latest storage file, or 0 if there is none.
    /// </summary>
    internal ulong UnsavedPosition => Volatile.Read(ref this.unsavedPosition);

    /// <summary>
    /// Gets a value indicating whether the in-memory <c>data</c> is pinned.
    /// </summary>
    internal bool IsPinned => this.dataControlState.HasFlag(DataControlState.Pinned);

    /// <summary>
    /// Gets a value indicating whether this object is not lockable.
    /// </summary>
    internal bool IsNotLockable => this.dataControlState.HasFlag(DataControlState.NotLockable);

    /// <summary>
    /// Gets a value indicating whether the data has been deleted.
    /// </summary>
    public bool IsDeleted => ObjectProtectionStateHelper.IsObsolete(this.protectionState);

    #endregion

    internal StorageObject()
    {
        this.storageMap = StorageMap.Disabled;
    }

    internal void Initialize(ulong pointId, uint typeIdentifier, StorageMap storageMap)
    {// Lock:StorageControl
        this.pointId = pointId;
        this.typeIdentifier = typeIdentifier;
        if (storageMap.IsEnabled && this.data is not null && !this.storageId0.IsValid)
        {// The data is moved from the parent.
            Volatile.Write(ref this.isUnrestorable, true); // Before the object is enabled, since it can be used by other threads.
        }

        Volatile.Write(ref this.storageMap, storageMap);
        Volatile.Write(ref this.owner, default);
    }

    /// <summary>
    /// Marks the object whose data was stored in the parent, so that the previous file of the parent is kept until the data can be restored without it.
    /// </summary>
    internal void SetStoredInParent()
        => this.isStoredInParent = true;

    /// <summary>
    /// Removes the reference to the latest storage file, so that the previous one is used. The caller must hold the StorageControl lock.
    /// </summary>
    /// <returns>The identifier of the removed file, or 0 if there was none.</returns>
    internal ulong RemoveLatestStorage()
    {
        var fileId = this.storageId0.FileId;
        this.storageId0 = this.storageId1;
        this.storageId1 = this.storageId2;
        this.storageId2 = default;
        return fileId;
    }

    /// <summary>
    /// Removes the references to all storage files, because they have been deleted. Data in memory must be saved again. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="isDeleted">Whether the object belongs to a deleted crystal.</param>
    internal void RemoveStorageFiles(bool isDeleted)
    {
        this.storageId0 = default;
        this.storageId1 = default;
        this.storageId2 = default;
        if (isDeleted)
        {
            ObjectProtectionStateHelper.ForceDelete(ref this.protectionState);
            this.dataControlState &= ~DataControlState.Pinned;
        }

        if (isDeleted || !this.HasData)
        {
            Interlocked.Exchange(ref this.unsavedPosition, 0);
            Volatile.Write(ref this.isUnrestorable, false);
        }
        else if (this.isFirstFilePending)
        {
            Volatile.Write(ref this.isUnrestorable, true);
        }

        this.SetFirstFilePending(false);
    }

    /// <summary>
    /// Determines whether an object is the data in memory. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="data">The object.</param>
    /// <returns><see langword="false"/> if the object has been released or replaced.</returns>
    internal bool IsData(object data)
        => this.data == data;

    /// <summary>
    /// Serializes the data to visit the storage points in it, see <see cref="SnapshotScope.GetStorageObjects{TData}(TData)"/>.
    /// </summary>
    internal void SerializeData()
    {
        if (this.data is IStructuralObject data)
        {
            TinyhandTypeIdentifier.TrySerializeRentMemory(this.typeIdentifier, data).RentMemory.Return();
        }
    }

    /// <summary>
    /// Updates whether the moved data can be restored without the parent. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="isRestorable">Whether the data is recorded in the journal, or the object refers to a storage file.</param>
    internal void SetRestorable(bool isRestorable)
    {
        if (isRestorable && this.isUnrestorable && this.isStoredInParent)
        {
            this.storageMap.Migration?.ReportMove();
        }

        Volatile.Write(ref this.isUnrestorable, !isRestorable);
    }

    /// <summary>
    /// Updates whether the first file has not been written yet. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="isFirstFilePending">Whether the file is being written.</param>
    internal void SetFirstFilePending(bool isFirstFilePending)
        => Volatile.Write(ref this.isFirstFilePending, isFirstFilePending);

    /// <summary>
    /// Sets the storage point whose identifier is recorded after the data has been moved, see <see cref="RecordPointId(IStructuralObject)"/>. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="storagePoint">The storage point that holds this object.</param>
    internal void SetPointToRecord(IStructuralObject storagePoint)
        => this.owner = storagePoint;

    /// <summary>
    /// Gets and removes the storage point set by <see cref="SetPointToRecord(IStructuralObject)"/>. The caller must hold the StorageControl lock.
    /// </summary>
    /// <returns>The storage point, or <see langword="null"/> if its identifier has been recorded, or the storage is disabled.</returns>
    internal IStructuralObject? TakePointToRecord()
    {
        if (!this.IsEnabled)
        {
            return default;
        }

        var storagePoint = this.owner;
        this.owner = default;
        return storagePoint;
    }

    /// <summary>
    /// Updates the state after the data has been moved or deleted. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="storagePoint">The storage point whose identifier must be recorded, or <see langword="null"/>.</param>
    /// <returns>Whether the journal does not have to wait for this object any more.</returns>
    internal bool CompleteMove(out IStructuralObject? storagePoint)
    {
        if (this.IsMoving)
        {
            storagePoint = default;
            return false;
        }

        storagePoint = this.TakePointToRecord();
        var isJournalHeld = this.isJournalHeld;
        this.isJournalHeld = false;
        return isJournalHeld;
    }

    /// <summary>
    /// Adds the object to those that the journal waits for, because a record that contains its identifier is about to be added. The caller must hold the StorageControl lock.
    /// </summary>
    /// <returns>Whether the object was added.</returns>
    internal bool TryHoldJournal()
    {
        if (this.isJournalHeld || !this.IsMoving)
        {
            return false;
        }

        this.isJournalHeld = true;
        if (this.isFirstFilePending)
        {// The file is recorded as written before the parent is recorded.
            this.AddStorageJournal();
        }

        return true;
    }

    /// <summary>
    /// Records in the journal of the parent that the data stored there has been moved to this object. Unlike the value of the point, the record does not replace another point that was assigned in the meantime.
    /// </summary>
    /// <param name="storagePoint">The storage point that holds this object.</param>
    internal void RecordPointId(IStructuralObject storagePoint)
    {
        if (storagePoint.TryGetJournalWriter(out var root, out var writer, true))
        {
            writer.Write(JournalRecordType.AddCustom);
            writer.Write(this.pointId);
            root.AddJournalAndDispose(ref writer);
        }
    }

    /// <summary>
    /// Sets the storage point that holds this object, so that the parent is saved when the data stored in it is changed.
    /// </summary>
    /// <param name="owner">The storage point.</param>
    internal void SetOwner(IStructuralObject owner)
    {
        if (this.owner == owner || this.IsEnabled)
        {
            return;
        }

        this.owner = owner;
        Interlocked.MemoryBarrier();
        if (this.IsEnabled)
        {// Moved to an enabled map: the object is saved independently, and must not keep the parent in memory.
            this.owner = default;
        }
    }

    internal async ValueTask<TData> PinData<TData>()
        where TData : class
    {
        var interval = MinimumReleaseInterval;
        while (true)
        {
            using (await this.EnterScopeAsync().ConfigureAwait(false))
            {
                if (this.IsDeleted)
                {
                    throw new InvalidOperationException("The storage point has been deleted, or the object that contains it has been released.");
                }

                if (!this.isReleaseSuspended || await this.StoreDataLocked(StoreMode.TryRelease, true).ConfigureAwait(false))
                {
                    if (this.data is null)
                    {// PrepareAndLoad
                        await this.PrepareAndLoadInternal<TData>().ConfigureAwait(false);
                    }

                    if (this.data is null)
                    {
                        this.SetDefaultData<TData>();
                    }

                    // Pin while holding the lock: otherwise the data can be released in between, which leaves a pinned object without data.
                    while (!this.storageControl.PinObject(this))
                    {// Another thread has moved the data from the parent to a map.
                    }

                    if (this.data is { } pinnedData && !this.IsDeleted)
                    {// Otherwise, the data has been deleted in the meantime, see DeleteData().
                        return (TData)pinnedData;
                    }
                }
            }

            // Some collections stay closed until their writers have finished and the data has been loaded again, so this instance must not be pinned.
            await Task.Delay(interval).ConfigureAwait(false);
            interval = Math.Min(interval * 2, MaximumReleaseInterval);
        }
    }

    internal void SerializeStoragePoint(ref TinyhandWriter writer, TinyhandSerializerOptions options)
    {
        if (options.IsSignatureMode)
        {// Signature
            writer.Write(0x8bc0a639u);
            writer.Write(this.pointId);
            return;
        }

        if (!this.IsEnabled && this.data is not null)
        {// Storage disabled
            this.isStoredInParent = true;
            if (!TinyhandTypeIdentifier.TrySerialize(ref writer, this.typeIdentifier, this.data, options))
            {// The writer can contain a part of the data (e.g. a collection was changed at the same time), so the parent must not be saved.
                throw new TinyhandException($"Failed to serialize the data of a storage point (TypeIdentifier={this.typeIdentifier}).");
            }
        }
        else
        {// In-class
            writer.Write(this.pointId);
        }
    }

    internal ValueTask<TData?> TryGet<TData>(TimeSpan timeout, CancellationToken cancellationToken)
        where TData : class
    {
        if (this.data is not { } data)
        {
            return this.LoadAndGet<TData>(timeout, cancellationToken);
        }
        else if (this.IsDeleted)
        {// Deleted
            return default;
        }

        this.storageControl.UpdateLink(this);
        return new((TData)data);
    }

    private async ValueTask<TData?> LoadAndGet<TData>(TimeSpan timeout, CancellationToken cancellationToken)
        where TData : class
    {
        if (!await this.EnterAsync(timeout, cancellationToken).ConfigureAwait(false))
        {// Timeout or cancellation
            return default;
        }

        try
        {
            if (this.IsDeleted)
            {// Deleted
                return default;
            }

            if (this.data is null)
            {// PrepareAndLoad
                await this.PrepareAndLoadInternal<TData>().ConfigureAwait(false);
            }

            return this.data is null ? default : (TData)this.data;
        }
        finally
        {
            this.Exit();
        }
    }

    internal ValueTask<DataScope<TData>> TryLock<TData>(IStructuralObject storagePoint, AcquisitionMode acquisitionMode, TimeSpan timeout, CancellationToken cancellationToken, Func<IStructuralObject, TData>? factory)
        where TData : class
    {
        if (this.data is not null && !cancellationToken.IsCancellationRequested && this.TryEnter())
        {// The data is usually available, so that an asynchronous method is not necessary.
            if (this.data is TData data &&
                !this.isReleaseSuspended &&
                !this.IsNotLockable &&
                acquisitionMode != AcquisitionMode.CreateOnly &&
                !this.storageControl.IsDisposed &&
                ObjectProtectionStateHelper.TryProtect(ref this.protectionState))
            {
                this.storageControl.UpdateLink(this);
                return new(new DataScope<TData>(DataScopeResult.Retrieved, data, this, storagePoint));
            }

            this.Exit();
        }

        return this.LoadAndLock(storagePoint, acquisitionMode, timeout, cancellationToken, factory);
    }

    private async ValueTask<DataScope<TData>> LoadAndLock<TData>(IStructuralObject storagePoint, AcquisitionMode acquisitionMode, TimeSpan timeout, CancellationToken cancellationToken, Func<IStructuralObject, TData>? factory)
        where TData : class
    {
        var result = DataScopeResult.Retrieved;

        if (this.IsDeleted)
        {// Deleted
            return new(DataScopeResult.Obsolete);
        }

        if (this.storageControl.IsDisposed)
        {// Rip
            return new(DataScopeResult.Shutdown);
        }

        if (!await this.EnterAsync(timeout, cancellationToken).ConfigureAwait(false))
        {// Timeout or cancellation
            return new(DataScopeResult.Timeout);
        }

        if (this.storageControl.IsDisposed)
        {
            this.Exit();
            return new(DataScopeResult.Shutdown);
        }

        if (this.IsNotLockable &&
            acquisitionMode != AcquisitionMode.GetOnlyIgnoreState)
        {
            this.Exit();
            return new(DataScopeResult.NotLockable);
        }

        // Unprotected -> Protected
        if (!ObjectProtectionStateHelper.TryProtect(ref this.protectionState))
        {// Protected(?) or Deleted
            this.Exit();
            return new(DataScopeResult.Obsolete);
        }

        try
        {
            if (this.isReleaseSuspended)
            {
                await this.CompleteRelease().ConfigureAwait(false);
            }

            if (this.data is null)
            {// PrepareAndLoad
                await this.PrepareAndLoadInternal<TData>().ConfigureAwait(false);
            }
            else
            {// Already loaded
                this.storageControl.UpdateLink(this);
            }

            if (this.data is not null)
            {// Data loaded
                if (acquisitionMode == AcquisitionMode.CreateOnly)
                {
                    this.Unlock();
                    return new(DataScopeResult.AlreadyExists);
                }

                // Get or GetOrCreate
            }
            else
            {// Data not loaded
                if (acquisitionMode == AcquisitionMode.GetOnly || acquisitionMode == AcquisitionMode.GetOnlyIgnoreState)
                {// Get only
                    this.Unlock();
                    return new(DataScopeResult.NotFound);
                }
                else
                {// Create or GetOrCreate -> Reconstruct
                    if (factory is null)
                    {
                        this.SetDefaultData<TData>();
                    }
                    else
                    {// Unlike the default data, the created data is recorded, since subsequent records are based on it.
                        this.SetDataInternal(factory(storagePoint), true);
                    }

                    result = DataScopeResult.Created;
                }
            }

            if (this.storageControl.IsDisposed)
            {// StoreAndRip() only waits for the data that was in memory when it started.
                this.Unlock();
                return new(DataScopeResult.Shutdown);
            }

            if (this.data is not { } lockedData || this.IsDeleted)
            {// Deleted in the meantime, see DeleteData().
                this.Unlock();
                return new(DataScopeResult.Obsolete);
            }

            return new(result, (TData)lockedData, this, storagePoint);
        }
        catch
        {
            this.Unlock();
            throw;
        }
    }

    /// <summary>
    /// Releases the lock. It is called by <see cref="DataScope{TData}"/>.
    /// </summary>
    public void Unlock()
    {// Lock:this
        // Protected -> Unprotected
        ObjectProtectionStateHelper.Unprotect(ref this.protectionState);

        this.Exit();
    }

    /// <summary>
    /// Releases the lock, and marks the data as deleted. It is called by <see cref="DataScope{TData}"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the data was marked; <see langword="false"/> if it had been deleted before.</returns>
    public bool UnlockAndDelete()
    {// Lock:this
        // -> Deleted
        var deleted = ObjectProtectionStateHelper.TryMarkPendingDeletion(ref this.protectionState);
        this.Exit();

        return deleted;
    }

    /// <summary>
    /// Returns the identifiers of the storage point and its versions as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"PointId={this.pointId}, TypeIdentifier={this.typeIdentifier}, {this.storageId0}, {this.storageId1}, {this.storageId2}";

    /// <summary>
    /// Determines whether two objects have the same identifiers and versions. The data is not compared.
    /// </summary>
    /// <param name="other">The other object.</param>
    /// <returns><see langword="true"/> if the objects are equal; otherwise, <see langword="false"/>.</returns>
    public bool Equals(StorageObject? other)
    {
        if (other is null)
        {
            return false;
        }

        return this.pointId == other.pointId &&
            this.typeIdentifier == other.typeIdentifier &&
            this.storageId0.Equals(ref other.storageId0) &&
            this.storageId1.IsSameFile(ref other.storageId1) &&
            this.storageId2.IsSameFile(ref other.storageId2);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => (int)this.pointId;

    internal void DeleteLatestStorageForTest()
    {
        this.storageControl.DeleteLatestStorageForTest(this);
    }

    internal void Set<TData>(TData data)
        where TData : class
    {
        using (this.EnterScope())
        {
            if (!ObjectProtectionStateHelper.TryProtect(ref this.protectionState))
            {// Protected or Deleted
                return;
            }

            try
            {
                this.SetDataInternal(data, true);
            }
            finally
            {
                ObjectProtectionStateHelper.Unprotect(ref this.protectionState);
            }
        }
    }

    internal async Task<bool> TestJournal(SimpleJournal journal)
    {
        var storage = this.storageMap.Storage;
        object? previousData = default;

        for (var i = MaxHistories - 1; i >= 0; i--)
        {
            var storageId = this.GetStorageId(i);
            if (!storageId.IsValid ||
                !storage.StorageMap.IsReferenced(this.pointId, storageId.FileId))
            {// Not stored, or the point was stored or deleted after the map was saved.
                continue;
            }

            var result = await storage.GetObjectAsync(storageId.FileId, storageId.Hash).ConfigureAwait(false);
            object? currentData;
            try
            {
                if (result.IsFailure)
                {
                    return false;
                }

                currentData = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span, SerializeHelper.BinaryOptions);
                if (currentData is null)
                {
                    return false;
                }

                if (previousData is not null)
                {// Compare with previous data
                    bool isEqual;
                    if (previousData is IEquatableObject equatableObject)
                    {// Use IEquatableObject if possible
                        isEqual = equatableObject.ObjectEquals(currentData);
                    }
                    else
                    {// Otherwise, compare serialized data
                        var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, previousData);
                        isEqual = rentMemory.Span.SequenceEqual(result.Data.Span);
                        rentMemory.Return();
                    }

                    if (!isEqual)
                    {// Different data
                        return false;
                    }
                }
            }
            finally
            {
                result.Return();
            }

            if (journal.IsDeleted(storageId.JournalPosition))
            {// The records have been deleted because of the capacity, so the next version cannot be compared.
                previousData = default;
                continue;
            }

            var upperLimit = i == 0 ? 0ul : this.GetStorageId(i - 1).JournalPosition;
            var plane = this.storageMap.CrystalObject is { } crystalObject ? crystalObject.Plane : 0;
            var restoreResult = await journal.TryRestoreData(storageId.JournalPosition, upperLimit, currentData, this.TypeIdentifier, plane, this.PointId).ConfigureAwait(false);
            if (restoreResult.Data is null || (restoreResult.Result.IsFailure() && restoreResult.GapPosition == 0))
            {
                return false;
            }

            previousData = restoreResult.Result.IsSuccess() ? restoreResult.Data : default; // If a change was too large for the journal, the next version cannot be compared.
        }

        return true;
    }

    #region IStructuralRoot

    bool IStructuralRoot.TryGetJournalWriter(JournalType journalType, out TinyhandWriter writer)
    {
        if (this.IsDeleted)
        {// The point no longer exists in the map.
            writer = default;
            return false;
        }

        if (!ReplayScope.IsActive &&
            this.TryGetJournalWriter(journalType, out _, out writer))
        {
            return true;
        }

        this.OnChanged(0); // Not recorded. AddToSaveQueue() is not called for some changes (e.g. changes of a collection).
        writer = default;
        return false;
    }

    ulong IStructuralRoot.AddJournalAndDispose(ref TinyhandWriter writer)
    {
        if (this.storageMap.CrystalControl?.Journal is { } journal)
        {
            Interlocked.Add(ref this.recordState, RecordAdding);
            try
            {
                if (this.UnsavedPosition == 0)
                {// Set before the record is added, so that the position never follows the record.
                    Interlocked.CompareExchange(ref this.unsavedPosition, journal.GetCurrentPosition(), 0);
                }

                var position = journal.Add(ref writer);
                if (position == 0 && this.TryGetJournalWriter(JournalType.Record, out _, out writer))
                {// The change is too large. The data is saved as soon as possible, since later changes cannot be restored without it.
                    JournalGap.Write(ref writer);
                    position = journal.Add(ref writer);
                    this.storageControl.AddToSaveQueue(this, true);
                }

                return position;
            }
            finally
            {
                Interlocked.Add(ref this.recordState, RecordAdded - RecordAdding);
                this.AddToSaveQueueOrOwner(0); // Some changes are only recorded (e.g. records of a collection), and do not call AddToSaveQueue().
            }
        }
        else
        {
            return 0;
        }
    }

    private bool TryGetJournalWriter(JournalType journalType, [NotNullWhen(true)] out IJournal? journal, out TinyhandWriter writer)
        => this.storageMap.TryGetJournalWriter(this.pointId, journalType, out journal, out writer);

    /// <summary>
    /// Records the latest storage file. The caller must hold the StorageControl lock, so that the map is not saved in between.
    /// </summary>
    internal void AddStorageJournal()
        => this.AddStorageJournal(this.storageMap, this.pointId, this.isFirstFilePending && !this.isJournalHeld); // If the journal waits for the object, the record is saved after the file has been written.

    private void AddStorageJournal(StorageMap storageMap, ulong pointId, bool isPending)
    {
        if (storageMap.TryGetJournalWriter(pointId, JournalType.Record, out var journal, out var writer))
        {
            writer.Write(JournalRecordType.AddCustom);
            TinyhandSerializer.SerializeObject(ref writer, this.storageId0);
            if (isPending)
            {// The file has not been written yet. The record is added again without this value after the file has been written (always missing in version 0.56.0 and earlier).
                writer.Write(true);
            }

            journal.Add(ref writer);
        }
    }

    /// <summary>
    /// Sets the first storage file of an object that has not been moved to the map yet. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="pointId">The new identifier of the object.</param>
    /// <param name="storageMap">The map to which the object is moved.</param>
    /// <param name="file">The file returned by <see cref="CreateFirstFile(StorageMap)"/>.</param>
    internal void SetFirstFile(ulong pointId, StorageMap storageMap, StorageMigration.MovedFile file)
    {
        this.storageId0 = file.StorageId;
        this.SetFirstFilePending(true);
        this.AddStorageJournal(storageMap, pointId, true);
        storageMap.Migration!.AddFile(file, this);
        storageMap.Migration.ReportMove();
    }

    /// <summary>
    /// Records the deletion of the point. The caller must hold the StorageControl lock, so that the map is not saved in between.
    /// </summary>
    internal void AddDeleteJournal()
    {
        if (this.TryGetJournalWriter(JournalType.Record, out var journal, out var writer))
        {
            writer.Write(JournalRecordType.Delete);
            journal.Add(ref writer);
        }
    }

    /// <summary>
    /// Records that the changes since a missing one have been discarded by the replay of the journal, so that new changes can be restored.
    /// </summary>
    /// <param name="gapPosition">The journal position of the missing change.</param>
    internal void DiscardChanges(ulong gapPosition)
    {
        if (this.IsDeleted)
        {
            return;
        }

        this.storageControl.Logger?.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Discarded, $"PointId = {this.pointId}");
        if (this.TryGetJournalWriter(JournalType.Record, out var journal, out var writer))
        {
            JournalGap.WriteDiscarded(ref writer, gapPosition);
            journal.Add(ref writer);
        }
    }

    /// <summary>
    /// Clears the unsaved position unless records were added while the data was being stored. The caller must hold the StorageControl lock.
    /// </summary>
    /// <param name="recordState">The record state obtained before the data was serialized.</param>
    /// <param name="journalPosition">The journal position obtained before the data was serialized.</param>
    internal void UpdateUnsavedPosition(uint recordState, ulong journalPosition)
    {
        if (this.UnsavedPosition == 0)
        {
            return;
        }

        if (this.IsUnchanged(recordState))
        {// No record was added.
            Interlocked.Exchange(ref this.unsavedPosition, 0);
            if (this.IsUnchanged(recordState))
            {
                return;
            }
        }

        // The records added while the data was being stored follow this position.
        Interlocked.Exchange(ref this.unsavedPosition, journalPosition);
    }

    internal void LimitJournalPosition(ulong journalPosition, IJournal journal, uint plane)
    {
        if (this.storageId1.IsValid && this.storageId0.JournalPosition.CircularCompareTo(journalPosition) > 0)
        {// Later changes must not be applied to an older file, which lacks the lost ones.
            this.storageId0 = new(JournalGap.Add(journal, plane, this.pointId), this.storageId0.FileId, this.storageId0.Hash);
        }
        else
        {
            Limit(ref this.storageId0);
        }

        Limit(ref this.storageId1);
        Limit(ref this.storageId2);

        void Limit(ref StorageId storageId)
        {
            if (storageId.JournalPosition.CircularCompareTo(journalPosition) > 0)
            {
                storageId = new(journalPosition, storageId.FileId, storageId.Hash);
            }
        }
    }

    void IStructuralRoot.AddToSaveQueue(int delaySeconds)
    {
        // The delay time for Storage saving is configured collectively in StorageControl (CrystalControl.DefaultSaveDelaySeconds).
        /*if (this.storageMap.CrystalControl is { } crystalControl)
        {
            if (delaySeconds == 0)
            {
                delaySeconds = crystalControl.DefaultSaveDelaySeconds;
            }
        }*/

        this.OnChanged(delaySeconds);
    }

    private void OnChanged(int delaySeconds)
    {
        Interlocked.Add(ref this.recordState, RecordAdded); // Also makes the change visible to the thread that saves the data before the save queue is checked.
        this.AddToSaveQueueOrOwner(delaySeconds);
    }

    private void AddToSaveQueueOrOwner(int delaySeconds)
    {
        if (this.IsEnabled)
        {
            this.storageControl.AddToSaveQueue(this);
        }
        else
        {// The data is stored in the parent.
            this.owner?.StructuralRoot?.AddToSaveQueue(delaySeconds);
        }
    }

    private bool IsUnchanged(uint recordState)
        => (recordState & RecordAddingMask) == 0 && Volatile.Read(ref this.recordState) == recordState;

    #endregion

    #region IStructuralObject

    /// <summary>
    /// Saves the data for its storage point, which is called by a user, or because the parent is being saved.
    /// </summary>
    /// <param name="storeMode">The persistence and release mode.</param>
    /// <returns>Whether the data was saved, and released if requested. It is also <see langword="true"/> if the data is saved separately from its parent.</returns>
    internal Task<bool> StorePointData(StoreMode storeMode)
    {
        var context = StoreContext.Current;
        if (context is not null)
        {
            if (context.IncludesStorageObjects && this.IsRestorable && (this.IsLinked || (this.data is null && this.IsEnabled)))
            {// StorageControl saves and releases it, or has just released it, so the parent does not have to wait if it is locked.
                return Task.FromResult(true);
            }
            else if (context.ReleaseMode != StoreMode.StoreOnly)
            {// The parent is being released, see StoreContext.ReleaseMode.
                if (storeMode != StoreMode.StoreOnly)
                {// The collections of the parent are being closed. A point with its own file has already been released, and if it was locked since then, it does not depend on the parent.
                    return this.IsEnabled ? Task.FromResult(true) : this.CloseInlineData(storeMode);
                }

                storeMode = context.ReleaseMode;
            }
        }

        if (storeMode == StoreMode.StoreOnly)
        {
            if (this.data is null)
            {// There is nothing to save. Data that is being loaded or created by another thread is regarded as loaded or created later.
                return Task.FromResult(true);
            }
            else if (context?.IsBackground == true)
            {
                return this.StoreInBackground();
            }
        }

        return this.StoreData(storeMode);
    }

    /// <summary>
    /// Saves the data unless it is locked.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the lock.</param>
    /// <param name="cancellationToken">A token to end the wait.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/>, <see cref="CrystalResult.NotStarted"/> if the object is locked, or <see cref="CrystalResult.DataIsLocked"/> if the data or its children could not be saved.
    /// </returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<CrystalResult> TryStoreData(TimeSpan timeout = default, CancellationToken cancellationToken = default)
    {
        if (!this.TryEnter() &&
            (timeout <= TimeSpan.Zero || !await this.EnterAsync(timeout, cancellationToken).ConfigureAwait(false)))
        {
            return CrystalResult.NotStarted;
        }

        try
        {
            return await this.StoreDataLocked(StoreMode.StoreOnly, true).ConfigureAwait(false) ? CrystalResult.Success : CrystalResult.DataIsLocked;
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Saves the data with its parent in the background, because changes may not have been detected. If it is locked, it is saved separately after the lock has been released.<br/>
    /// If it was moved from the parent, and has not been saved since then, the parent must not be saved without it.
    /// </summary>
    private async Task<bool> StoreInBackground()
    {
        var result = await this.TryStoreData().ConfigureAwait(false);
        if (result == CrystalResult.NotStarted)
        {
            if (this.IsEnabled)
            {// The changes of locked data may not have been detected.
                this.storageControl.AddToSaveQueue(this);
            }

            return this.IsRestorable;
        }

        return result.IsSuccess();
    }

    /// <summary>
    /// Saves the data and its children, and releases the data if requested.
    /// </summary>
    /// <param name="storeMode">The persistence and release mode.</param>
    /// <param name="keepWritable">Whether data that is a collection continues to accept new writers if it has a writer, and cannot be released now. Otherwise, the caller must try it again, or call <see cref="StorageControl.AddToReleaseQueue(StorageObject)"/>.</param>
    /// <returns>Whether the data was saved, and released if requested.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled while waiting for the lock.</exception>
    internal async Task<bool> StoreData(StoreMode storeMode, bool keepWritable = true)
    {
        if (storeMode == StoreMode.TryRelease)
        {
            if (!this.TryEnter())
            {// Already locked
                return false;
            }
        }
        else
        {
            // await this.EnterAsync().ConfigureAwait(false);
            var cancellationToken = StoreContext.GetCancellationToken();
            if (!await this.EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        try
        {
            return await this.StoreDataLocked(storeMode, keepWritable).ConfigureAwait(false);
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Saves and releases the data unless the object is locked, even if a collection in the data has a writer. Changes that the writer commits later are lost.
    /// </summary>
    /// <returns><see langword="true"/> if data was released.</returns>
    internal async Task<bool> TryForceRelease()
    {
        if (!this.TryEnter())
        {
            return false;
        }

        try
        {
            var hasData = this.data is not null;
            return await this.StoreDataLocked(StoreMode.ForceRelease, false).ConfigureAwait(false) && hasData;
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Completes a suspended release unless the object is locked. It is tried again as long as <see cref="IsReleaseSuspended"/> is <see langword="true"/>.
    /// </summary>
    /// <returns>A task that represents the operation.</returns>
    internal async Task TryCompleteRelease()
    {
        if (!this.TryEnter())
        {
            return;
        }

        try
        {
            if (this.isReleaseSuspended && await this.StoreDataLocked(StoreMode.TryRelease, true).ConfigureAwait(false) && this.IsPinned)
            {// Pinned during the suspension. The data must stay in memory.
                await this.PrepareAndLoadInternal<object>().ConfigureAwait(false);
            }
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Closes the collections in the data that is stored in the parent, because the parent is being released.
    /// </summary>
    /// <param name="storeMode">The release mode.</param>
    /// <returns><see langword="false"/> if the data is locked, or a collection has a writer.</returns>
    private async Task<bool> CloseInlineData(StoreMode storeMode)
    {
        if (!this.TryEnter())
        {
            if (storeMode == StoreMode.TryRelease)
            {
                return false;
            }

            var cancellationToken = StoreContext.GetCancellationToken();
            if (!await this.EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        try
        {
            return this.data is not IStructuralObject structuralObject ||
                await structuralObject.StoreData(storeMode).ConfigureAwait(false);
        }
        finally
        {
            this.Exit();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> StoreDataLocked(StoreMode storeMode, bool keepWritable)
    {
        if (this.data is not { } dataCopy)
        {// A node without data is normally not linked. It is unlinked in any case, since StorageControl regards linked nodes as data in memory.
            this.ReleaseAfterStore(storeMode);
            return true;
        }

        if (!this.IsReplayed)
        {// The remaining records in the journal would be regarded as already reflected in the new file.
            return false;
        }

        if (!this.IsEnabled)
        {// Storage disabled: the data is serialized inline in the parent, so it is the only copy and is not released here.
         // (It is released with the parent. Releasing it here loses it if the parent is not saved, e.g. another point is locked.)
            // Store children
            StoreContext.SetReleaseMode(storeMode);
            return dataCopy is not IStructuralObject structuralObject ||
                await structuralObject.StoreData(StoreMode.StoreOnly).ConfigureAwait(false);
        }

        if (storeMode == StoreMode.StoreOnly || (this.IsPinned && !this.isReleaseSuspended))
        {// Pinned data stays in memory, so its collections must not be closed. If some were already closed when it was pinned, the release is completed, and the data is loaded again.
            StoreContext.SetReleaseMode(StoreMode.StoreOnly);
            return (await this.StoreObject(dataCopy, StoreMode.StoreOnly).ConfigureAwait(false)).Result;
        }

        if (keepWritable && storeMode == StoreMode.TryRelease && dataCopy is IRepeatableReadSemaphore semaphore)
        {
            using (semaphore.LockObject.EnterScope())
            {
                if (semaphore.IsValid && !semaphore.CanRelease)
                {// Cannot release because a WriterClass is still present.
                    return false;
                }
            }
        }

        StoreContext.SetReleaseMode(storeMode);
        try
        {
            var structuralObject = dataCopy as IStructuralObject;
            var isClosed = this.isReleaseSuspended;
            if (isClosed && !await structuralObject!.StoreData(storeMode).ConfigureAwait(false))
            {// A collection still has a writer, so it is not necessary to serialize the data.
                return false;
            }

            for (var i = 1; true; i++)
            {
                if (isClosed)
                {// The release must be completed as soon as possible: the children are only saved, and a locked child is saved later.
                    StoreContext.Current = StoreContext.Background;
                }

                var (result, recordState) = await this.StoreObject(dataCopy, storeMode).ConfigureAwait(false);
                if (!result)
                {// A child is locked.
                    return false;
                }

                if (!isClosed && structuralObject is not null)
                {// The collections are closed after the data has been saved, so that a failure or a locked child does not affect them. From now on, the data must be released, because a member collection cannot be opened again.
                    this.isReleaseSuspended = true;
                    if (!await structuralObject.StoreData(storeMode).ConfigureAwait(false))
                    {// A collection has a writer.
                        return false;
                    }
                }

                isClosed = true;
                using (this.storageControl.LowestLockObject.EnterScope())
                {// A storage point in the data gets its identifier either before the check, or not at all, see StorageControl.GetOrCreate().
                    if (this.IsUnchanged(recordState) || (storeMode == StoreMode.ForceRelease && i >= MaxStoreAttempts))
                    {
                        this.ReleaseAfterStore(storeMode);
                        return true;
                    }
                }

                if (i >= MaxStoreAttempts)
                {// The data continues to be changed.
                    return false;
                }
            }
        }
        finally
        {
            if (this.data is not null)
            {
                this.storageControl.AddToSaveQueue(this); // The data can contain changes that were not detected.
                if (this.isReleaseSuspended && keepWritable)
                {
                    this.SuspendRelease();
                }
            }
        }
    }

    /// <summary>
    /// Saves the data and its children.
    /// </summary>
    /// <param name="dataCopy">The data to be saved.</param>
    /// <param name="storeMode">The persistence and release mode, which has been set for the children with <see cref="StoreContext.SetReleaseMode(StoreMode)"/>.</param>
    /// <returns>Whether the data was saved, and the record state obtained before the data was serialized.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(bool Result, uint RecordState)> StoreObject(object dataCopy, StoreMode storeMode)
    {
        // The journal position is obtained before serialization (as CrystalObject does), so that records added during the store are replayed.
        var recordState = Volatile.Read(ref this.recordState);
        var currentPosition = this.storageMap.GetJournalPosition();
        var numberOfFailures = this.storageMap.Migration!.NumberOfFailures;

        // Serialize and get hash.
        BytePool.RentedMemory rentMemory;
        using (SnapshotScope.Enter())
        {
            (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.typeIdentifier, dataCopy);
        }

        using var memoryScope = rentMemory;
        if (rentMemory.IsEmpty)
        {// No data
            throw new IOException($"Failed to serialize storage point {this.pointId}.");
        }

        // Store children (code is redundant because it is placed after serialization)
        if (dataCopy is IStructuralObject structuralObject)
        {
            if (!await structuralObject.StoreData(StoreMode.StoreOnly).ConfigureAwait(false))
            {
                return (false, recordState);
            }
        }

        var dataSize = rentMemory.Span.Length;
        var hash = FarmHash.Hash64(rentMemory.Span);
        do
        {// The files of this object can be the only copies of data that is moved from it. Its own first file may also be unfinished, and must be written before the data is released.
            var migrationResult = await this.storageMap.Migration.WaitForFiles(numberOfFailures, StoreContext.GetCancellationToken()).ConfigureAwait(false);
            if (migrationResult.IsFailure())
            {
                throw new IOException($"Failed to store storage point {this.pointId}: {migrationResult}.");
            }
        }
        while (hash == this.storageId0.Hash && this.IsMoving); // After a failure, another thread that serializes the parent can add the first file again in the meantime.

        if (storeMode == StoreMode.StoreOnly)
        {
            this.storageControl.SetStorageSize(this, dataSize);
        }

        StorageId storageId;
        do
        {
            storageId = default;
            if (hash != this.storageId0.Hash)
            {// Different data
                // Put
                var putResult = await this.storageMap.Storage.PutObjectAsync(out var fileId, rentMemory.ReadOnly).ConfigureAwait(false);
                if (putResult.IsFailure())
                {// The new file is not referenced, so remove it (otherwise each retry leaks a file entry and its storage usage).
                    this.storageMap.Storage.DeleteAndForget(ref fileId);
                    throw new IOException($"Failed to store storage point {this.pointId}: {putResult}.");
                }

                storageId = new StorageId(currentPosition, fileId, hash);
            }
        }
        while (!this.storageControl.CompleteStore(this, storageId, recordState, currentPosition) && !this.IsDeleted); // Update storage id and journal. The file is written again if the directory has been deleted in the meantime with another crystal that uses it.

        if (this.protectionState == (byte)ObjectProtectionState.Deleted)
        {// The deletion did not wait for the lock, see DeleteData().
            this.storageControl.EraseStorage(this, false);
        }

        return (true, recordState);
    }

    private void ReleaseAfterStore(StoreMode storeMode)
    {
        if (storeMode != StoreMode.StoreOnly && (!this.IsPinned || this.isReleaseSuspended))
        {
            this.data = null; // Before the object is unlinked, so that UpdateLink() does not add it again.
            this.storageControl.Release(this);
            this.isReleaseSuspended = false;
        }
    }

    /// <summary>
    /// Keeps the data that could not be released. Some of its collections may already reject new writers, so the release is completed by the background task.
    /// </summary>
    private void SuspendRelease()
    {// Lock:this
        if (this.data is IRepeatableReadSemaphore semaphore)
        {// Releasing, or Obsolete if the data could not be saved after its collections were closed.
            using (semaphore.LockObject.EnterScope())
            {
                semaphore.State = GoshujinState.Valid;
            }
        }

        this.storageControl.AddToReleaseQueue(this);
    }

    /// <summary>
    /// Completes the suspended release, so that the data is loaded again and accepts new writers.
    /// </summary>
    private async Task CompleteRelease()
    {// Lock:this
        try
        {
            await this.StoreDataLocked(StoreMode.TryRelease, true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {// The data is still available.
            this.storageControl.Logger?.GetWriter(LogLevel.Error)?.Write(ex.Message);
        }
    }

    /// <summary>
    /// Applies a journal record to this object.
    /// </summary>
    /// <param name="reader">The reader positioned at the record.</param>
    /// <param name="position">The journal position of the record, or 0 to restore only the storage files.</param>
    /// <param name="includeMap">Whether the record was added after the map was saved.</param>
    /// <returns><see langword="true"/> if the record was applied, or is already reflected in the data.</returns>
    internal bool ProcessJournalRecord(ref TinyhandReader reader, ulong position, bool includeMap)
    {
        reader.TryPeekJournalRecord(out var record);
        if (record == JournalRecordType.Delete)
        {// Delete storage (the records of child objects are added separately).
            reader.Advance(1);
            if (includeMap)
            {
                ObjectProtectionStateHelper.ForceDelete(ref this.protectionState);
                this.data = default;
                this.storageMap.ClearReplayedPosition(this);
                this.storageMap.TryResumeChanges(this, out _);
                this.storageControl.EraseStorage(this, false);
            }

            return true;
        }
        else if (record == JournalRecordType.AddCustom)
        {// Storage id
            reader.Advance(1);
            var storageId = TinyhandSerializer.DeserializeObject<StorageId>(ref reader);
            if (!storageId.IsValid)
            {// All files had been lost, so the following changes are based on new data. If the map was saved later, it can already refer to a new file.
                if (includeMap || !this.storageId0.IsValid)
                {
                    this.storageControl.Release(this);
                    this.data = default;
                    this.RemoveStorageFiles(false);
                    this.storageMap.ClearReplayedPosition(this);
                    this.storageMap.TryResumeChanges(this, out _);
                }
            }
            else if (includeMap && (this.data is null || this.isFirstFilePending || !this.IsLost(storageId)))
            {// If the file has been lost, or was replaced and deleted later, the restored data is still based on the previous file, and is saved again.
                if (this.isFirstFilePending && storageId.FileId != this.storageId0.FileId)
                {// The first file could not be written.
                    this.storageControl.RemoveLatestStorage(this);
                }

                this.isFirstFilePending = !reader.End && reader.ReadBoolean(); // Objects whose first file was not written are removed after the replay.
                var isFallback = this.storageControl.AddStorage(this, storageId);
                var isSkipped = this.storageMap.TryResumeChanges(this, out var replayedPosition);
                if (isFallback && position != 0)
                {// An older file was used, because the later ones had been lost. The changes that follow this file precede the replay, so CompleteReplay() restores them.
                    this.storageControl.Release(this);
                    this.data = default;
                    this.unsavedPosition = storageId.JournalPosition;
                    this.storageMap.SetReplayedPosition(this, position);
                }
                else if ((isSkipped || this.storageMap.TryGetReplayedPosition(this, out replayedPosition)) &&
                    replayedPosition.CircularCompareTo(storageId.JournalPosition) < 0)
                {// The replayed changes are reflected in the storage file.
                    this.unsavedPosition = 0;
                    if (!this.IsStored())
                    {// The file is loaded when necessary.
                        this.storageMap.ClearReplayedPosition(this);
                        this.storageControl.Release(this);
                        this.data = default;
                    }
                }
                else if (isSkipped)
                {// Some of the changes that have not been applied follow the file, so the data is restored by CompleteReplay().
                    this.storageMap.SetReplayedPosition(this, replayedPosition);
                    this.storageControl.Release(this);
                    this.data = default;
                }
            }

            return true;
        }
        else if (record != JournalRecordType.Value &&
            record != JournalRecordType.Key &&
            record != JournalRecordType.Locator &&
            record != JournalRecordType.AddItem &&
            record != JournalRecordType.DeleteItem &&
            !JournalGap.IsMark(ref reader))
        {
            return false;
        }

        if (position == 0 ||
            position.CircularCompareTo(this.storageId0.JournalPosition) < 0)
        {// The change is reflected in the storage file.
            return true;
        }

        bool result;
        if (record == JournalRecordType.Value)
        {
            reader.Advance(1);
            var newData = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, ref reader, SerializeHelper.BinaryOptions);
            if (newData is null)
            {
                return false;
            }

            this.data = newData;
            if (newData is IStructuralObject structuralObject)
            {
                structuralObject.SetupStructure(this);
            }

            this.storageMap.TryResumeChanges(this, out _);
            result = true;
        }
        else if ((this.data is not null || !this.storageMap.TryGetReplayedPosition(this, out _)) &&
            this.storageMap.TrySkipRecord(this, ref reader, position))
        {// The data lacks an earlier change.
            return true;
        }
        else
        {// Key or Locator
            if (this.data is null &&
                (this.storageMap.TryGetReplayedPosition(this, out _) || !this.PrepareForJournal()))
            {// The storage file is not available. It may have been replaced by a later one, so the data is restored by CompleteReplay() if necessary.
                this.SetReplayedPosition(position);
                return true;
            }

            result = this.data is IStructuralObject structuralObject && structuralObject.ProcessJournalRecord(ref reader);
        }

        this.SetReplayedPosition(position);
        this.storageControl.UpdateLink(this); // Link the restored data, since only linked objects are stored.
        this.storageControl.AddToSaveQueue(this);
        return result;
    }

    private void SetReplayedPosition(ulong position)
    {// The first position is the start of the replay if the data must be restored later.
        this.storageMap.SetReplayedPosition(this, position);
        if (this.unsavedPosition == 0)
        {
            this.unsavedPosition = position;
        }
    }

    /// <summary>
    /// Restores the data from the storage file and the journal if the file was not available during the replay.
    /// </summary>
    /// <param name="waitForLock">Whether to wait if the object is locked. A user who has locked the object also restores the data.</param>
    /// <returns><see langword="true"/> if the changes in the journal are reflected in the data.</returns>
    internal async Task<bool> CompleteReplay(bool waitForLock)
    {
        if (!this.TryEnter())
        {
            if (!waitForLock)
            {
                return false;
            }

            await this.EnterAsync().ConfigureAwait(false);
        }

        try
        {
            if (this.data is not null || this.IsDeleted)
            {// Already applied
                return true;
            }

            // The changes are restored from the journal when the data is loaded. Some of the replayed ones can be included in a later file.
            this.unsavedPosition = Arc.BaseHelper.CircularMax(this.unsavedPosition, this.storageId0.JournalPosition);
            try
            {
                await this.PrepareAndLoadInternal<object>().ConfigureAwait(false);
            }
            catch (IOException ex)
            {// The file exists but cannot be read. Try again when the data is requested.
                this.storageControl.Logger?.GetWriter(LogLevel.Error)?.Write(ex.Message);
            }

            return this.data is not null;
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Deletes the object after the journal has been applied, because its first file was not written before the crash. The parent still contains the data, which is moved again.
    /// </summary>
    internal void DeleteUnfinishedMove()
    {
        ObjectProtectionStateHelper.ForceDelete(ref this.protectionState);
        this.data = default;
        this.storageMap.ClearReplayedPosition(this);
        this.storageControl.EraseStorage(this, true);
    }

    #endregion

    DataControlState IDataUnlocker.GetControlState()
    {
        return this.dataControlState;
    }

    void IDataUnlocker.SetControlState(DataControlState state)
    {
        while (!this.storageControl.SetDataControlState(this, state))
        {// Another thread has moved the data from the parent to a map.
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PrepareAndLoadInternal<TData>()
        where TData : class
    {// Lock:this
        if (this.data is not null)
        {// Already loaded
            return;
        }

        if (!this.storageId0.IsValid)
        {// Not stored
            return;
        }

        var storage = this.storageMap.Storage;
        var numberOfLostFiles = 0; // The lost files are removed after the journal has been read. Otherwise, the next attempt would use the older data without the changes.
        var storageId = this.storageId0;
        CrystalMemoryOwnerResult result = default;
        while (storageId.IsValid)
        {
            result = await storage.GetObjectAsync(storageId.FileId, storageId.Hash).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                break;
            }
            else if (result.Result.IsUnreadable())
            {// The file may exist, so the storage id must be kept (otherwise the data is lost or replaced with older data).
                throw new IOException($"Failed to load storage point {this.pointId}: {result.Result}.");
            }

            numberOfLostFiles++;
            storageId = this.GetStorageId(numberOfLostFiles);
        }

        var isLost = numberOfLostFiles > 0;
        if (isLost)
        {// The latest data may be in a file that is not listed in the metadata.
            await storage.KeepUnlistedFiles().ConfigureAwait(false);
        }

        var isUnsaved = isLost || this.UnsavedPosition != 0; // The storage file does not reflect the latest changes.
        if (result.IsFailure)
        {
            this.RemoveLatestFiles(numberOfLostFiles);
            this.unsavedPosition = 0;
            this.LogStorageState(CrystalDataHashed.StorageControl.StorageNotReconstructed, LogLevel.Error, typeof(TData));
            return;
        }

        // Deserialize
        try
        {
            TData? data;
            if (typeof(TData) == typeof(object))
            {// // If the type is object, use the TypeIdentifier instead.
                data = (TData?)TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span, SerializeHelper.BinaryOptions);
            }
            else
            {
                TinyhandSerializer.TryDeserialize<TData>(result.Data.Span, out data, SerializeHelper.BinaryOptions);
            }

            if (data is null)
            {
                this.RemoveLatestFiles(numberOfLostFiles);
                this.LogStorageState(CrystalDataHashed.StorageControl.StorageNotReconstructed, LogLevel.Error, typeof(TData));
                return;
            }

            if (isUnsaved)
            {// Since the storage was lost, attempt to reconstruct it using the existing data and the journal.
                var isRestored = false;
                var journalPosition = isLost ? storageId.JournalPosition : this.UnsavedPosition;
                var isIncomplete = isLost && this.storageMap.Journal is { } currentJournal && journalPosition.CircularCompareTo(currentJournal.GetStartingPosition()) < 0;
                if (isIncomplete)
                {// The first changes after the older file have been deleted from the journal, so none of them can be restored. New changes are based on this file.
                    journalPosition = this.storageMap.GetJournalPosition();
                }
                else if (this.storageMap.Journal is { } journal)
                {
                    var plane = this.storageMap.CrystalObject is { } crystalObject ? crystalObject.Plane : 0;
                    var restoreResult = await journal.TryRestoreData(journalPosition, 0ul, data, this.TypeIdentifier, plane, this.PointId).ConfigureAwait(false);
                    if (restoreResult.Result.IsUnreadable())
                    {// The latest data can be restored later.
                        throw new IOException($"Failed to restore storage point {this.pointId} from the journal: {restoreResult.Result}.");
                    }

                    if (restoreResult.Data is TData restoredData)
                    {
                        data = restoredData;
                        isRestored = restoreResult.Result.IsSuccess();
                        if (restoreResult.GapPosition != 0)
                        {
                            this.DiscardChanges(restoreResult.GapPosition);
                        }
                    }
                }

                this.unsavedPosition = journalPosition; // The restored data is not stored yet. The older file must not be saved in the map without this position.
                (this.storageMap.CrystalObject as ICrystalInternal)?.RequireJournal(journalPosition);
                this.RemoveLatestFiles(numberOfLostFiles, journalPosition);
                if (isRestored)
                {// Successfully restored
                    this.LogStorageState(CrystalDataHashed.StorageControl.StorageReconstructed, LogLevel.Warning, data.GetType());
                }
                else
                {// Could not restore
                    this.LogStorageState(CrystalDataHashed.StorageControl.StorageNotReconstructed, LogLevel.Error, data.GetType());
                }

                this.SetDataInternal(data, false, result.Data.Length);
                this.storageControl.AddToSaveQueue(this, isLost || !isRestored); // The older file and the journal are the only copy of the data. If some records have been lost, later changes can be restored only after it is stored.
                return;
            }

            this.SetDataInternal(data, false, result.Data.Length);
        }
        finally
        {
            result.Return();
        }
    }

    private void RemoveLatestFiles(int count, ulong journalPosition = 0)
    {
        for (var i = 0; i < count; i++)
        {
            this.storageControl.RemoveLatestStorage(this, journalPosition);
        }
    }

    private StorageId GetStorageId(int index)
        => index switch
        {// 0: the latest version
            0 => this.storageId0,
            1 => this.storageId1,
            2 => this.storageId2,
            _ => default,
        };

    private void LogStorageState(ulong hash, LogLevel logLevel, Type dataType)
    {
        if (this.storageControl.Logger?.GetWriter(logLevel) is { } writer)
        {
            writer.Write(hash, $"Type = {dataType.Name}, PointId = {this.pointId}");
        }
    }

    private bool PrepareForJournal()
    {// Lock:?
        if (this.data is not null)
        {// Already loaded
            return true;
        }

        var storage = this.storageMap.Storage;
        if (this.storageId0.IsValid)
        {
            var result = storage.GetObjectAsync(this.storageId0.FileId, this.storageId0.Hash).ConfigureAwait(false).GetAwaiter().GetResult();
            if (result.IsSuccess)
            {
                this.data = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span, SerializeHelper.BinaryOptions);
            }

            result.Return();
        }
        else
        {
            this.data = TinyhandTypeIdentifier.TryReconstruct(this.TypeIdentifier);
        }

        if (this.data is IStructuralObject structuralObject)
        {
            structuralObject.SetupStructure(this);
        }

        return this.data is not null;
    }

    private bool IsLost(StorageId storageId)
    {// Whether neither the file nor its backup is valid. A file that may be readable later is not lost.
        var result = this.storageMap.Storage.GetObjectAsync(storageId.FileId, storageId.Hash).ConfigureAwait(false).GetAwaiter().GetResult();
        result.Return();
        return result.IsFailure && !result.Result.IsUnreadable();
    }

    private bool IsStored()
    {// Whether the data is identical to the latest storage file.
        if (this.data is null)
        {
            return false;
        }

        var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, this.data);
        var hash = FarmHash.Hash64(rentMemory.Span);
        rentMemory.Return();
        return hash == this.storageId0.Hash;
    }

    internal TData? GetData<TData>()
        where TData : class
        => this.data as TData;

    internal void SetTypeIdentifier<TData>()
        where TData : class
        => this.typeIdentifier = TinyhandTypeIdentifier.GetTypeIdentifier<TData>();

    [MemberNotNull(nameof(data))]
    private void SetDefaultData<TData>()
        where TData : class
    {
        this.SetDataInternal(TinyhandSerializer.Reconstruct<TData>(), false);
        this.storageControl.AddToSaveQueue(this); // The data is not recorded, and is not saved with its parent.
    }

    /// <summary>
    /// Sets the data that has been loaded or created, unless the current data is pinned.
    /// </summary>
    /// <typeparam name="TData">The type of the data.</typeparam>
    /// <param name="newData">The new data.</param>
    /// <param name="recordJournal">Whether to record the data, and to save it after the delay.</param>
    /// <param name="size">The size of the file from which the data was loaded. The size of created data is determined when it is recorded or saved.</param>
    [MemberNotNull(nameof(data))]
    private void SetDataInternal<TData>(TData newData, bool recordJournal, int size = 0)
        where TData : class
    {// Lock:this
        if (this.IsPinned && this.data is not null)
        {// Pinned (the data is only null after a suspended release has been completed)
#pragma warning disable CS8774 // Member must have a non-null value when exiting.
            return;
#pragma warning restore CS8774 // Member must have a non-null value when exiting.
        }

        if (newData is IStructuralObject structuralObject)
        {
            structuralObject.SetupStructure(this);
        }

        this.data = newData!; // TryGet() can return the data from now on, without the lock.
        this.isReleaseSuspended = false;
        if (!this.IsEnabled)
        {// The data is stored in the parent.
            if (recordJournal)
            {// The new data is not recorded, so the parent is saved after the delay.
                this.OnChanged(0);
            }

            return;
        }

        if (!recordJournal)
        {
            this.storageControl.MoveToRecent(this, size);
            return;
        }

        var rentMemory = TinyhandSerializer.SerializeToRentMemory(newData);
        this.storageControl.MoveToRecent(this, rentMemory.Length);
        this.RecordData(rentMemory.Span);
        rentMemory.Return();
    }

    /// <summary>
    /// Records the data that was moved from the parent to an enabled map, and adds it to the save queue.<br/>
    /// If the file of the parent can contain the only copy, data that cannot be recorded is written to a storage file immediately. <see cref="StorageMigration"/> waits for it before the parent is saved.
    /// </summary>
    /// <param name="isLocked">Whether the caller holds the lock of this object. Otherwise, the data can be changed at the same time by the user who has locked it.</param>
    internal void RecordInlineData(bool isLocked)
    {
        if (this.data is not { } inlineData)
        {
            return;
        }

        if (!this.IsRestorable)
        {
            var migration = this.storageMap.Migration!;
            var hasPoints = inlineData is IStructuralObject; // The data can contain other storage points.
            var numberOfFiles = migration.NumberOfFiles;
            var numberOfFailures = migration.NumberOfFailures;
            var recordState = Volatile.Read(ref this.recordState);
            var journalPosition = this.storageMap.GetJournalPosition();
            BytePool.RentedMemory rentMemory;
            using (SnapshotScope.Enter())
            {
                (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, inlineData);
            }

            this.storageControl.SetStorageSize(this, rentMemory.Length);
            var isRecordable = isLocked || !this.isStoredInParent;
            if (hasPoints && (numberOfFiles != migration.NumberOfFiles || numberOfFailures != migration.NumberOfFailures))
            {// The data of other points has been moved from this data, and is being written. The file of this data is completed after these files, but a record could be saved before them.
                this.isStoredInParent = true;
                isRecordable = false;
            }

            if (isRecordable && this.RecordData(rentMemory.Span, this.isStoredInParent))
            {
                this.storageControl.CompleteMove(this);
            }
            else if (this.isStoredInParent && migration.CreateFile(rentMemory, journalPosition, hasPoints ? numberOfFailures : default(int?)) is { } file)
            {
                this.storageControl.CompleteStore(this, file.StorageId, recordState, journalPosition, file);
            }

            rentMemory.Return();
        }

        this.storageControl.UpdateLink(this);
        this.storageControl.AddToSaveQueue(this, this.isStoredInParent && !this.IsRestorable); // The data can have been changed in the meantime.
    }

    /// <summary>
    /// Creates the first file of data that is moved to an enabled map while it is locked by a user, who can change it at the same time.<br/>
    /// Changes are recorded as soon as the object is enabled, and can only be replayed if the location of the file has been recorded before.
    /// </summary>
    /// <param name="storageMap">The map to which the data is moved.</param>
    /// <returns>The file, or <see langword="null"/> if the parent does not contain the only copy, or the data could not be serialized.</returns>
    internal StorageMigration.MovedFile? CreateFirstFile(StorageMap storageMap)
    {
        if (!this.isStoredInParent || this.data is not { } inlineData)
        {
            return default;
        }

        var journalPosition = storageMap.GetJournalPosition();
        var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, inlineData); // It includes the data of other points, since the storage is not enabled yet.
        var file = storageMap.Migration!.CreateFile(rentMemory, journalPosition);
        rentMemory.Return();
        return file;
    }

    /// <summary>
    /// Records the complete data, and adds the object to the save queue. Large data is not recorded, but saved as soon as possible.
    /// </summary>
    /// <param name="span">The serialized data.</param>
    /// <param name="hasFile">Whether large data is written to a storage file immediately, so that later changes can be restored.</param>
    /// <returns><see langword="true"/> if the data was recorded.</returns>
    private bool RecordData(ReadOnlySpan<byte> span, bool hasFile = false)
    {
        var recorded = false;
        var isUrgent = false;
        if (this.storageMap.Journal is { } journal)
        {
            var isRecordable = span.Length > 0 && span.Length + RecordOverhead <= journal.MaxRecordLength;
            if ((isRecordable || !hasFile) &&
                ((IStructuralRoot)this).TryGetJournalWriter(JournalType.Record, out var writer))
            {
                if (isRecordable)
                {
                    writer.Write(JournalRecordType.Value);
                    writer.WriteRaw(span);
                    recorded = true;
                }
                else
                {
                    JournalGap.Write(ref writer);
                    isUrgent = true;
                }

                ((IStructuralRoot)this).AddJournalAndDispose(ref writer);
            }
        }

        this.storageControl.AddToSaveQueue(this, isUrgent);
        return recorded;
    }

    internal async Task DeleteData(DateTime forceDeleteAfter)
    {
        var entered = await this.EnterBefore(forceDeleteAfter).ConfigureAwait(false);
        try
        {
            var dataToDelete = this.data;
            for (var i = 0; dataToDelete is null && i < MaxHistories; i++)
            {// Load the data to delete the child objects. If the latest file is lost, an older one can also refer to them.
                var storageId = this.GetStorageId(i);
                if (!storageId.IsValid)
                {
                    break;
                }

                var result = await this.storageMap.Storage.GetObjectAsync(storageId.FileId, storageId.Hash).ConfigureAwait(false);
                try
                {
                    if (result.IsSuccess)
                    {
                        dataToDelete = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span, SerializeHelper.BinaryOptions);
                    }
                    else if (result.Result.IsUnreadable())
                    {// The file may exist, and the child objects could not be found any more after the deletion.
                        var message = $"Failed to load storage point {this.pointId} to delete it: {result.Result}.";
                        if (!this.IsDeleted)
                        {
                            throw new IOException(message);
                        }

                        // The object has already been removed from its collection, so the deletion cannot be repeated.
                        this.storageControl.Logger?.GetWriter(LogLevel.Error)?.Write(message);
                        break;
                    }
                }
                finally
                {
                    result.Return();
                }
            }

            ObjectProtectionStateHelper.ForceDelete(ref this.protectionState);
            this.data = default;
            this.isReleaseSuspended = false;

            if (dataToDelete is IStructuralObject structuralObject)
            {
                structuralObject.SetupStructure(this);
                await structuralObject.DeleteData(forceDeleteAfter, false).ConfigureAwait(false);
            }

            if (this.storageControl.TakePointToRecord(this) is { } storagePoint)
            {// Otherwise, the deleted data would be restored from the previous version of the parent.
                this.RecordPointId(storagePoint);
            }

            // To record that a StoragePoint (StorageObject) has been deleted, the journal should be written except during journal replay.
            while (!this.storageControl.EraseStorage(this, true))
            {// Another thread has moved the data from the parent to a map.
            }

            if (!this.IsEnabled)
            {// The data was stored in the parent.
                this.AddToSaveQueueOrOwner(0);
            }
        }
        finally
        {
            if (entered)
            {
                this.Exit();
            }
        }
    }

    /// <summary>
    /// Acquires the lock, or gives up at the specified time.
    /// </summary>
    /// <param name="utc">The UTC time after which the lock is not necessary, or <see langword="default"/> to wait without a limit.</param>
    /// <returns>Whether the lock was acquired.</returns>
    private async ValueTask<bool> EnterBefore(DateTime utc)
    {
        if (utc == default)
        {
            return await this.EnterAsync().ConfigureAwait(false);
        }

        while (!this.TryEnter())
        {
            var timeout = utc - DateTime.UtcNow;
            if (timeout <= TimeSpan.Zero)
            {
                return false;
            }
            else if (timeout > MaximumLockTimeout)
            {
                timeout = MaximumLockTimeout;
            }

            if (await this.EnterAsync(timeout).ConfigureAwait(false))
            {
                return true;
            }
        }

        return true;
    }

    /*internal bool Compare(StorageObject other)
    {
        if (this.pointId != other.pointId ||
            this.typeIdentifier != other.typeIdentifier)
        {
            return false;
        }

        if (this.storageId0.Equals(ref other.storageId0))
        {
            return true;
        }

        this.PrepareForJournal();
        other.PrepareForJournal();
        if (this.data is null || other.data is null)
        {
            return false;
        }

        var (_, r1) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, this.data);
        var (_, r2) = TinyhandTypeIdentifier.TrySerializeRentMemory(other.TypeIdentifier, other.data);
        var result = r1.Span.SequenceEqual(r2.Span);
        r1.Return();
        r2.Return();

        return result;
    }*/
}
