// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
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
    private const int RecordOverhead = 32; // The maximum length of a record other than its value: header(4), locators and plane(1 + 5, 1 + 9), type(1).

    #region FieldAndProperty

    internal DataControlState dataControlState; // Lock:StorageControl
    internal byte protectionState;
    private bool isStoredInParent; // Whether the parent was loaded or serialized with the data, so that its file can contain the only copy.
    private bool isUnrestorable; // Volatile, Lock:StorageControl (write) Whether the data was moved from the parent, but is neither recorded in the journal nor written to a storage file.
    private bool isReleaseSuspended; // Lock:this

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
    private IStructuralObject? owner; // The storage point that holds this object, if the storage is disabled.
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
        using (await this.EnterScopeAsync().ConfigureAwait(false))
        {
            if (this.IsDeleted)
            {
                throw new InvalidOperationException("Deleted storage points cannot be pinned.");
            }

            if (this.isReleaseSuspended)
            {
                await this.CompleteRelease().ConfigureAwait(false);
            }

            if (this.data is null)
            {// PrepareAndLoad
                await this.PrepareAndLoadInternal<TData>().ConfigureAwait(false);
            }

            if (this.data is null)
            {
                this.SetDataInternal(TinyhandSerializer.Reconstruct<TData>(), false, default);
            }

            // Pin while holding the lock: otherwise the data can be released in between, which leaves a pinned object without data.
            this.storageControl.PinObject(this);
            return (TData)this.data;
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
            TinyhandTypeIdentifier.TrySerialize(ref writer, this.typeIdentifier, this.data, options);
        }
        else
        {// In-class
            writer.Write(this.pointId);
        }
    }

    internal async ValueTask<TData?> TryGet<TData>(TimeSpan timeout, CancellationToken cancellationToken)
        where TData : class
    {
        if (this.data is { } data)
        {
            if (this.IsDeleted)
            {// Deleted
                return default;
            }

            this.storageControl.UpdateLink(this);
            return (TData)data;
        }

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

    internal async ValueTask<DataScope<TData>> TryLock<TData>(IStructuralObject storagePoint, AcquisitionMode acquisitionMode, TimeSpan timeout, CancellationToken cancellationToken, Func<IStructuralObject, TData>? factory)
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
                        this.SetDataInternal(TinyhandSerializer.Reconstruct<TData>(), false, default);
                    }
                    else
                    {// Unlike the default data, the created data is recorded, since subsequent records are based on it.
                        this.SetDataInternal(factory(storagePoint), true, default);
                    }

                    result = DataScopeResult.Created;
                }
            }

            return new(result, (TData)this.data, this, storagePoint);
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
            this.storageId1.Equals(ref other.storageId1) &&
            this.storageId2.Equals(ref other.storageId2);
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
                this.SetDataInternal(data, true, default);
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
            var storageId = i switch
            {
                0 => this.storageId0,
                1 => this.storageId1,
                2 => this.storageId2,
                _ => throw new InvalidOperationException(),
            };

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

                currentData = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span);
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

            var upplerLimit = i switch
            {
                0 => 0ul,
                1 => this.storageId0.JournalPosition,
                2 => this.storageId1.JournalPosition,
                _ => throw new InvalidOperationException(),
            };

            if (journal.IsDeleted(storageId.JournalPosition))
            {// The records have been deleted because of the capacity, so the next version cannot be compared.
                previousData = default;
                continue;
            }

            var plane = this.storageMap.CrystalObject is { } crystalObject ? crystalObject.Plane : 0;
            previousData = await journal.RestoreData(storageId.JournalPosition, upplerLimit, currentData, this.TypeIdentifier, plane, this.PointId).ConfigureAwait(false);
            if (previousData is null)
            {
                return false;
            }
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

                return journal.Add(ref writer);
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
        => this.AddStorageJournal(this.storageMap, this.pointId);

    private void AddStorageJournal(StorageMap storageMap, ulong pointId)
    {
        if (storageMap.TryGetJournalWriter(pointId, JournalType.Record, out var journal, out var writer))
        {
            writer.Write(JournalRecordType.AddCustom);
            TinyhandSerializer.SerializeObject(ref writer, this.storageId0);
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
        this.AddStorageJournal(storageMap, pointId);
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

    internal void LimitJournalPosition(ulong journalPosition)
    {
        Limit(ref this.storageId0);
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
        if (StoreContext.Current is { } context)
        {
            if (context.IncludesStorageObjects && this.IsLinked && this.IsRestorable)
            {// StorageControl saves and releases it, so the parent does not have to wait if it is locked.
                return Task.FromResult(true);
            }
            else if (context.IsBackground && storeMode == StoreMode.StoreOnly)
            {
                return this.StoreInBackground();
            }
        }

        return this.StoreData(storeMode);
    }

    /// <summary>
    /// Saves the data unless it is locked.
    /// </summary>
    /// <param name="completeRelease">Whether to complete the release if it was suspended.</param>
    /// <param name="timeout">The maximum time to wait for the lock.</param>
    /// <param name="cancellationToken">A token to end the wait.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/>, <see cref="CrystalResult.NotStarted"/> if the object is locked, or <see cref="CrystalResult.DataIsLocked"/> if the data or its children could not be saved or released.
    /// </returns>
    internal async Task<CrystalResult> TryStoreData(bool completeRelease, TimeSpan timeout = default, CancellationToken cancellationToken = default)
    {
        if (!this.TryEnter() &&
            (timeout <= TimeSpan.Zero || !await this.EnterAsync(timeout, cancellationToken).ConfigureAwait(false)))
        {
            return CrystalResult.NotStarted;
        }

        try
        {
            var storeMode = completeRelease && this.isReleaseSuspended ? StoreMode.TryRelease : StoreMode.StoreOnly;
            return await this.StoreDataLocked(storeMode, true).ConfigureAwait(false) ? CrystalResult.Success : CrystalResult.DataIsLocked;
        }
        finally
        {
            this.Exit();
        }
    }

    /// <summary>
    /// Saves the data with its parent in the background. If it is locked, it is saved separately after the lock has been released.<br/>
    /// If it was moved from the parent, and has not been saved since then, the parent must not be saved without it.
    /// </summary>
    private async Task<bool> StoreInBackground()
    {
        var result = await this.TryStoreData(false).ConfigureAwait(false);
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
    /// <param name="keepWritable">Whether the data continues to accept new writers if it cannot be released now.</param>
    /// <returns>Whether the data was saved, and released if requested.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled while waiting for the lock.</exception>
    internal async Task<bool> StoreData(StoreMode storeMode, bool keepWritable = false)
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
            var cancellationToken = StoreContext.GetCancellationToken(storeMode);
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

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> StoreDataLocked(StoreMode storeMode, bool keepWritable)
    {
        if (this.data is not { } dataCopy)
        {// A node without data can still be linked (e.g. TryGet() moved it to recent during a release), so it is unlinked to finish ReleaseObjects().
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
            return dataCopy is not IStructuralObject structuralObject ||
                await structuralObject.StoreData(storeMode).ConfigureAwait(false);
        }

        if (storeMode == StoreMode.StoreOnly || this.IsPinned)
        {// Pinned data stays in memory, so its collections must not be released.
            return (await this.StoreObject(dataCopy, StoreMode.StoreOnly).ConfigureAwait(false)).Result;
        }

        if (keepWritable && dataCopy is IRepeatableReadSemaphore semaphore)
        {
            using (semaphore.LockObject.EnterScope())
            {
                if (semaphore.IsValid && !semaphore.CanRelease)
                {// Cannot release because a WriterClass is still present.
                    return false;
                }
            }
        }

        var isUrgent = false;
        try
        {
            for (var i = 1; true; i++)
            {
                var (result, recordState) = await this.StoreObject(dataCopy, storeMode).ConfigureAwait(false);
                if (result && (this.IsUnchanged(recordState) || (storeMode == StoreMode.ForceRelease && i >= MaxStoreAttempts)))
                {
                    this.ReleaseAfterStore(storeMode);
                    return true;
                }
                else if (!result || i >= MaxStoreAttempts)
                {// A child is locked, or the data continues to be changed.
                    isUrgent = true;
                    return false;
                }
            }
        }
        finally
        {
            if (this.data is not null)
            {
                this.SuspendRelease(keepWritable, isUrgent);
            }
        }
    }

    /// <summary>
    /// Saves the data and its children.
    /// </summary>
    /// <param name="dataCopy">The data to be saved.</param>
    /// <param name="storeMode">The persistence and release mode of the children.</param>
    /// <returns>Whether the data was saved, and the record state obtained before the data was serialized.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(bool Result, uint RecordState)> StoreObject(object dataCopy, StoreMode storeMode)
    {
        // The journal position is obtained before serialization (as CrystalObject does), so that records added during the store are replayed.
        var recordState = Volatile.Read(ref this.recordState);
        var currentPosition = this.storageMap.GetJournalPosition();
        var numberOfFailures = this.storageMap.Migration!.NumberOfFailures;

        // Serialize and get hash.
        (_, var rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.typeIdentifier, dataCopy);
        using var memoryScope = rentMemory;
        if (rentMemory.IsEmpty)
        {// No data
            throw new IOException($"Failed to serialize storage point {this.pointId}.");
        }

        // Store children (code is redundant because it is placed after serialization)
        if (dataCopy is IStructuralObject structuralObject)
        {
            if (!await structuralObject.StoreData(storeMode).ConfigureAwait(false))
            {
                return (false, recordState);
            }
        }

        // The files of this object can be the only copies of data that is moved from it. Its own first file may also be unfinished, and must be written before the data is released.
        var migrationResult = await this.storageMap.Migration.WaitForFiles(numberOfFailures, StoreContext.GetCancellationToken(storeMode)).ConfigureAwait(false);
        if (migrationResult.IsFailure())
        {
            throw new IOException($"Failed to store storage point {this.pointId}: {migrationResult}.");
        }

        var dataSize = rentMemory.Span.Length;
        var hash = FarmHash.Hash64(rentMemory.Span);
        if (storeMode == StoreMode.StoreOnly)
        {
            this.storageControl.SetStorageSize(this, dataSize);
        }

        StorageId storageId = default;
        if (hash != this.storageId0.Hash)
        {// Different data
            // Put
            ulong fileId = 0;
            var putResult = await this.storageMap.Storage.PutAsync(ref fileId, rentMemory.ReadOnly).ConfigureAwait(false);
            if (putResult.IsFailure())
            {// The new file is not referenced, so remove it (otherwise each retry leaks a file entry and its storage usage).
                this.storageMap.Storage.DeleteAndForget(ref fileId);
                throw new IOException($"Failed to store storage point {this.pointId}: {putResult}.");
            }

            storageId = new StorageId(currentPosition, fileId, hash);
        }

        // Update storage id and journal
        this.storageControl.CompleteStore(this, storageId, recordState, currentPosition);
        return (true, recordState);
    }

    private void ReleaseAfterStore(StoreMode storeMode)
    {
        if (storeMode != StoreMode.StoreOnly && !this.IsPinned)
        {
            this.storageControl.Release(this, false);
            this.data = null;
            this.isReleaseSuspended = false;
        }
    }

    /// <summary>
    /// Keeps the data that could not be released. Some of its collections may already reject new writers, so the release is completed later.
    /// </summary>
    private void SuspendRelease(bool keepWritable, bool isUrgent)
    {// Lock:this
        this.isReleaseSuspended = true;
        if (keepWritable && this.data is IRepeatableReadSemaphore semaphore)
        {// Releasing, or Obsolete if the write failed after the children were stored.
            using (semaphore.LockObject.EnterScope())
            {
                semaphore.State = GoshujinState.Valid;
            }
        }

        this.storageControl.AddToSaveQueue(this, isUrgent);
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

    void IStructuralObject.SetupStructure(IStructuralObject? parent, int key)
    {
        ((IStructuralObject)this).SetParentAndKey(parent, key);

        if (this.data is IStructuralObject structuralObject)
        {
            structuralObject.SetupStructure(this);
        }
    }

    internal Task DeleteData(DateTime forceDeleteAfter, bool writeJournal)
        => this.DeleteObject(forceDeleteAfter, true); // To record that a StoragePoint (StorageObject) has been deleted, the journal should be written except during journal replay.

    bool IStructuralObject.ProcessJournalRecord(ref TinyhandReader reader)
        => this.ProcessJournalRecord(ref reader, 0, true);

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
                this.storageControl.EraseStorage(this, false);
            }

            return true;
        }
        else if (record == JournalRecordType.AddCustom)
        {// Storage id
            reader.Advance(1);
            if (includeMap)
            {
                var storageId = TinyhandSerializer.DeserializeObject<StorageId>(ref reader);
                this.storageControl.AddStorage(this, storageId);
                if (this.storageMap.TryGetReplayedPosition(this, out var replayedPosition) &&
                    replayedPosition.CircularCompareTo(storageId.JournalPosition) < 0)
                {// The replayed changes are reflected in the storage file.
                    this.unsavedPosition = 0;
                    if (!this.IsStored())
                    {// The file is loaded when necessary.
                        this.storageMap.ClearReplayedPosition(this);
                        this.storageControl.Release(this, false);
                        this.data = default;
                    }
                }
            }

            return true;
        }
        else if (record != JournalRecordType.Value &&
            record != JournalRecordType.Key &&
            record != JournalRecordType.Locator &&
            record != JournalRecordType.AddItem &&
            record != JournalRecordType.DeleteItem)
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
            var newData = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, ref reader);
            if (newData is null)
            {
                return false;
            }

            this.data = newData;
            if (newData is IStructuralObject structuralObject)
            {
                structuralObject.SetupStructure(this);
            }

            result = true;
        }
        else
        {// Key or Locator
            if (this.data is null &&
                (this.storageMap.TryGetReplayedPosition(this, out _) || !this.PrepareForJournal()))
            {// The storage file is not available. It may have been replaced by a later one, so the data is restored by CompleteReplay() if necessary.
                this.storageMap.SetReplayedPosition(this, position);
                return true;
            }

            result = this.data is IStructuralObject structuralObject && structuralObject.ProcessJournalRecord(ref reader);
        }

        this.storageMap.SetReplayedPosition(this, position);
        if (this.unsavedPosition == 0)
        {
            this.unsavedPosition = position;
        }

        this.storageControl.UpdateLink(this); // Link the restored data, since only linked objects are stored.
        this.storageControl.AddToSaveQueue(this);
        return result;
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

            // The changes are restored from the journal when the data is loaded.
            this.unsavedPosition = this.GetReplayPosition(this.storageId0.JournalPosition);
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

    void IStructuralObject.WriteLocator(ref TinyhandWriter writer)
    {
        writer.WriteLocatorRecord();
        writer.Write(this.pointId);
    }

    #endregion

    DataControlState IDataUnlocker.GetControlState()
    {
        return this.dataControlState;
    }

    void IDataUnlocker.SetControlState(DataControlState state)
    {
        this.storageControl.SetDataControlState(this, state);
    }

    private ulong GetReplayPosition(ulong journalPosition)
        => this.storageMap.CrystalControl?.GetReplayPosition(journalPosition) ?? journalPosition;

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
            storageId = numberOfLostFiles switch
            {
                1 => this.storageId1,
                2 => this.storageId2,
                _ => default,
            };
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
                data = (TData?)TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span);
            }
            else
            {
                TinyhandSerializer.TryDeserialize<TData>(result.Data.Span, out data);
            }

            if (data is null)
            {
                this.RemoveLatestFiles(numberOfLostFiles);
                this.LogStorageState(CrystalDataHashed.StorageControl.StorageNotReconstructed, LogLevel.Error, typeof(TData));
                return;
            }

            if (isUnsaved)
            {// Since the storage was lost, attempt to reconstruct it using the existing data and the journal.
                TData? restoredData = default;
                var journalPosition = isLost ? storageId.JournalPosition : this.GetReplayPosition(this.UnsavedPosition);
                if (this.storageMap.Journal is { } journal)
                {
                    var plane = this.storageMap.CrystalObject is { } crystalObject ? crystalObject.Plane : 0;
                    var restoreResult = await journal.TryRestoreData(journalPosition, 0ul, data, this.TypeIdentifier, plane, this.PointId).ConfigureAwait(false);
                    if (restoreResult.Result.IsUnreadable())
                    {// The latest data can be restored later.
                        throw new IOException($"Failed to restore storage point {this.pointId} from the journal: {restoreResult.Result}.");
                    }

                    restoredData = restoreResult.Data as TData;
                }

                this.RemoveLatestFiles(numberOfLostFiles);
                if (restoredData is not null)
                {// Successfully restored
                    data = restoredData;
                    this.LogStorageState(CrystalDataHashed.StorageControl.StorageReconstructed, LogLevel.Warning, data.GetType());
                }
                else
                {// Could not restore
                    this.LogStorageState(CrystalDataHashed.StorageControl.StorageNotReconstructed, LogLevel.Error, data.GetType());
                }

                this.SetDataInternal(data, false, default);

                // The restored data is not stored yet. If some records have been lost, later changes can be restored only after it is stored.
                Interlocked.CompareExchange(ref this.unsavedPosition, journalPosition, 0);
                this.storageControl.AddToSaveQueue(this, restoredData is null);
                return;
            }

            this.SetDataInternal(data, false, result.Data);
        }
        finally
        {
            result.Return();
        }
    }

    private void RemoveLatestFiles(int count)
    {
        for (var i = 0; i < count; i++)
        {
            this.storageControl.RemoveLatestStorage(this);
        }
    }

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
                this.data = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span);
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
    internal void SetDataInternal<TData>(TData newData, bool recordJournal, BytePool.RentedReadOnlyMemory original)
        where TData : class
    {// Lock:this
        if (this.IsPinned)
        {// Pinned (data is guaranteed to be non-null)
#pragma warning disable CS8774 // Member must have a non-null value when exiting.
            return;
#pragma warning restore CS8774 // Member must have a non-null value when exiting.
        }

        this.data = newData!;
        this.isReleaseSuspended = false;
        if (this.data is IStructuralObject structuralObject)
        {
            structuralObject.SetupStructure(this);
        }

        if (!this.IsEnabled)
        {// The data is stored in the parent.
            return;
        }

        BytePool.RentedMemory rentMemory = default;
        if (original.IsEmpty)
        {
            if (typeof(TData) == typeof(object))
            {
                (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, newData!);
            }
            else
            {
                rentMemory = TinyhandSerializer.SerializeToRentMemory(newData);
            }

            original = rentMemory.ReadOnly;
        }

        this.storageControl.MoveToRecent(this, original.Length);
        if (recordJournal)
        {
            this.RecordData(original.Span);
        }

        if (rentMemory.IsRented)
        {
            rentMemory.Return();
        }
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
            var recordState = Volatile.Read(ref this.recordState);
            var journalPosition = this.storageMap.GetJournalPosition();
            var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, inlineData);
            this.storageControl.SetStorageSize(this, rentMemory.Length);
            if ((isLocked || !this.isStoredInParent) && this.RecordData(rentMemory.Span))
            {
                this.storageControl.CompleteMove(this);
            }
            else if (this.isStoredInParent && this.storageMap.Migration!.CreateFile(rentMemory, journalPosition) is { } file)
            {
                this.storageControl.CompleteStore(this, file.StorageId, recordState, journalPosition, file);
            }

            rentMemory.Return();
        }

        this.storageControl.UpdateLink(this);
        this.storageControl.AddToSaveQueue(this); // The data can have been changed in the meantime.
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
        var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(this.TypeIdentifier, inlineData);
        var file = storageMap.Migration!.CreateFile(rentMemory, journalPosition);
        rentMemory.Return();
        return file;
    }

    private bool RecordData(ReadOnlySpan<byte> span)
    {
        var recorded = false;
        if (this.storageMap.Journal is { } journal &&
            span.Length > 0 &&
            span.Length + RecordOverhead <= journal.MaxRecordLength && // Large data is not recorded until it is saved.
            ((IStructuralRoot)this).TryGetJournalWriter(JournalType.Record, out var writer))
        {
            writer.Write(JournalRecordType.Value);
            writer.WriteRaw(span);
            ((IStructuralRoot)this).AddJournalAndDispose(ref writer);
            recorded = true;
        }

        this.storageControl.AddToSaveQueue(this);
        return recorded;
    }

    private async Task DeleteObject(DateTime forceDeleteAfter, bool writeJournal)
    {
        await this.EnterAsync().ConfigureAwait(false);
        try
        {
            ObjectProtectionStateHelper.ForceDelete(ref this.protectionState);
            var dataToDelete = this.data;
            this.data = default;
            this.isReleaseSuspended = false;

            if (dataToDelete is null &&
                this.storageId0.IsValid)
            {// Load the data and delete child objects.
                var result = await this.storageMap.Storage.GetObjectAsync(this.storageId0.FileId, this.storageId0.Hash).ConfigureAwait(false);
                try
                {
                    if (result.IsSuccess)
                    {
                        dataToDelete = TinyhandTypeIdentifier.TryDeserialize(this.TypeIdentifier, result.Data.Span);
                    }
                }
                finally
                {
                    result.Return();
                }
            }

            if (dataToDelete is IStructuralObject structuralObject)
            {
                structuralObject.SetupStructure(this);
                await structuralObject.DeleteData(forceDeleteAfter, false).ConfigureAwait(false);
            }

            this.storageControl.EraseStorage(this, writeJournal);
        }
        finally
        {
            this.Exit();
        }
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
