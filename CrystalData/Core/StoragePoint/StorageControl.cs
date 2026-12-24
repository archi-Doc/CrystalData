// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1202

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Arc;
using CrystalData.Internal;
using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// Manages the data of all storage points in memory. Use <see cref="CrystalControl.StorageControl"/>, for example to monitor the memory usage.
/// </summary>
public partial class StorageControl : IPersistable
{
    private const int MinimumDataSize = 256;
    private const int IntervalInMilliseconds = 100;
    private const int LockTimeoutInMilliseconds = 100; // The time that the background task waits for locked objects, once per second.

    /// <summary>
    /// Represents the disabled storage control.
    /// </summary>
    internal static readonly StorageControl Disabled = new();

    #region FiendAndProperty

    /// <summary>
    /// A lock object used for exclusive control for StorageControl, StorageMap, StoragePoint, and StorageObject.<br/>
    /// To prevent deadlocks, do not call external functions while holding this lock.
    /// </summary>
    private readonly Lock lowestLockObject;

    internal Lock LowestLockObject => this.lowestLockObject;

    private StorageMap[] storageMaps;
    private volatile UnitState unitState;
    private long memoryUsage;
    private StorageObject? onMemoryHead; // head is the most recently used object. head.previous is the least recently used object.
    private StorageObject? saveQueueHead;
    private StorageObject? pinnedHead;
    private List<StorageObject>? movedObjects; // The objects that have been moved to a map since BeginStoring(), or null if the data is not being stored.
    private int releaseFailureTime = -1; // The time (in seconds) of the last failure of ReleaseStorage().

    /// <summary>
    /// Gets the control that this object belongs to.
    /// </summary>
    public CrystalControl? CrystalControl { get; private set; }

    internal ILogger? Logger { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="CrystalControl.StoreAndRip"/> has started. Storage points in a storage can no longer be locked.
    /// </summary>
    public bool IsDisposed => this.unitState == UnitState.Disposed;

    /// <summary>
    /// Gets the memory usage in bytes above which data is released. Set it with <see cref="CrystalOptions.MemoryUsageLimit"/>.
    /// </summary>
    public long MemoryUsageLimit { get; private set; } = CrystalOptions.DefaultMemoryUsageLimit;

    /// <summary>
    /// Gets the estimated size of the data of all storage points in memory, in bytes. Pinned data is not included.
    /// </summary>
    /// <remarks>It is the serialized size when the data was loaded, created, or saved, and at least 256 bytes for each storage point. Later changes count after the next save.</remarks>
    public long MemoryUsage => Interlocked.Read(ref this.memoryUsage);

    /// <summary>
    /// Gets the number of bytes until data is released, or 0 if the limit has been reached.
    /// </summary>
    public long AvailableMemory
    {
        get
        {
            var available = this.MemoryUsageLimit - this.MemoryUsage;
            return available > 0 ? available : 0;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the limit is exceeded. The least recently used data is then released in the background.
    /// </summary>
    public bool StorageReleaseRequired => this.MemoryUsage > this.MemoryUsageLimit;

    /// <summary>
    /// Gets the size of the files of all storages in bytes, including older versions.
    /// </summary>
    public long StorageUsage
    {
        get
        {
            var maps = Volatile.Read(ref this.storageMaps);
            long usage = 0;
            foreach (var x in maps)
            {
                usage += x.StorageUsage;
            }

            return usage;
        }
    }

    Type IPersistable.DataType => typeof(StorageControl);

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageControl"/> class. It is called by <see cref="CrystalControl"/>.
    /// </summary>
    public StorageControl()
    {
        this.lowestLockObject = new();
        this.storageMaps = [];
    }

    /// <summary>
    /// Rejects new locks of storage points. It is called by <see cref="CrystalControl.StoreAndRip"/>; do not call it directly.
    /// </summary>
    public void Rip() => this.unitState = UnitState.Disposed;

    /// <summary>
    /// Registers the metadata of a storage. It is called when a storage is prepared; do not call it directly.
    /// </summary>
    /// <param name="storageMap">The metadata.</param>
    public void AddStorageMap(StorageMap storageMap)
    {
        using (this.lowestLockObject.EnterScope())
        {
            if (Array.IndexOf(this.storageMaps, storageMap) >= 0)
            {
                return;
            }

            var length = this.storageMaps.Length;
            var maps = new StorageMap[length + 1];
            this.storageMaps.CopyTo(maps, 0);
            maps[length] = storageMap;
            Volatile.Write(ref this.storageMaps, maps);
        }
    }

    internal void Initialize(CrystalControl crystalControl)
    {
        this.CrystalControl = crystalControl;
        this.Logger = crystalControl.LogUnit.RootLogService.GetLogger<StorageControl>();
        this.MemoryUsageLimit = crystalControl.Options.MemoryUsageLimit;

        this.unitState = UnitState.Active;
    }

    internal void SetStorageSize(StorageObject node, int newSize)
    {
        newSize = Math.Max(newSize, MinimumDataSize);

        using (this.lowestLockObject.EnterScope())
        {
            if (node.storageMap.IsEnabled &&
                !node.IsPinned)
            {
                this.memoryUsage += newSize - node.size;
                if (node.onMemoryNext is null)
                {// Not linked yet (e.g. inline data moved to an enabled map), so link it to subtract the size when it is released.
                    this.UpdateLinkInternal(node);
                }
            }

            node.size = newSize;
        }
    }

    Task<bool> IPersistable.TestJournal()
        => Task.FromResult(true);

    async Task<CrystalResult> IPersistable.StoreData(StoreMode storeMode, CancellationToken cancellationToken)
    {
        if (storeMode == StoreMode.StoreOnly)
        {
            await this.StoreObjects(this.CreateList(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await this.ReleaseObjects(cancellationToken).ConfigureAwait(false);
        }

        return CrystalResult.Success;
    }

    /// <summary>
    /// Starts to collect the objects that are moved to a map while the crystals are being saved.
    /// </summary>
    internal void BeginStoring()
    {
        using (this.lowestLockObject.EnterScope())
        {
            this.movedObjects = new();
        }
    }

    /// <summary>
    /// Gets the objects that have been moved to a map since <see cref="BeginStoring"/>. They may not have been in the lists when the other objects were saved.
    /// </summary>
    /// <returns>The objects.</returns>
    internal List<StorageObject> EndStoring()
    {
        using (this.lowestLockObject.EnterScope())
        {
            var list = this.movedObjects ?? new();
            this.movedObjects = default;
            return list;
        }
    }

    /// <summary>
    /// Saves objects. Locked objects are saved last, and an object that cannot be saved does not prevent the others from being saved.
    /// </summary>
    /// <param name="list">The objects.</param>
    /// <param name="cancellationToken">A token to cancel the operation, including the wait for locked objects.</param>
    /// <returns>A task that represents the operation.</returns>
    /// <exception cref="IOException">Some objects could not be saved.</exception>
    internal async Task StoreObjects(List<StorageObject> list, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? exception = default;
        List<StorageObject>? lockedObjects = default;
        foreach (var x in list)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await x.TryStoreData(false).ConfigureAwait(false) == CrystalResult.NotStarted)
                {
                    (lockedObjects ??= new()).Add(x);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                exception ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        if (lockedObjects is not null)
        {
            foreach (var x in lockedObjects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await x.StoreData(StoreMode.StoreOnly).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    exception ??= ExceptionDispatchInfo.Capture(ex);
                }
            }
        }

        exception?.Throw();
    }

    internal async Task ReleaseObjects(CancellationToken cancellationToken)
    {
        var list = this.CreatePinnedList();
        foreach (var x in list)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await x.StoreData(StoreMode.StoreOnly).ConfigureAwait(false);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasObjects = false;
            list = this.CreateOnMemoryList();
            foreach (var x in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (x.IsReplayed)
                {// Otherwise, the data is kept until the journal can be read.
                    hasObjects = true;
                    await x.StoreData(StoreMode.TryRelease).ConfigureAwait(false);
                }
            }

            if (!hasObjects || this.onMemoryHead is null)
            {// No storage objects to release.
                return;
            }

            // Since a locked object cannot be released, wait briefly and then attempt to store and release it again.
            await Task.Delay(IntervalInMilliseconds, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases the least recently used objects while the memory usage exceeds the limit.<br/>
    /// After a failure (e.g. the disk is full), the next attempt is made in the next second.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if memory was released; <see langword="false"/> if no object could be released (e.g. all are locked), so the caller should wait.</returns>
    internal async Task<bool> ReleaseStorage(CancellationToken cancellationToken)
    {
        var currentTime = this.CrystalControl?.SystemTimeInSeconds ?? 0;
        if (this.releaseFailureTime == currentTime)
        {
            return false;
        }

        var released = false;
        StorageObject? firstUnreleased = null;
        while (this.StorageReleaseRequired &&
            !cancellationToken.IsCancellationRequested)
        {
            StorageObject? node;
            using (this.lowestLockObject.EnterScope())
            {
                if (firstUnreleased?.onMemoryNext is null)
                {// Released by another thread.
                    firstUnreleased = null;
                }

                node = this.onMemoryHead?.onMemoryPrevious; // Get the least recently used node.
                if (node is null || node == firstUnreleased)
                {// No storage objects to release, or every object has been tried without release.
                    break;
                }

                this.UpdateLinkInternal(node);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await node.StoreData(StoreMode.TryRelease, true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.releaseFailureTime = currentTime;
                this.Logger?.GetWriter(LogLevel.Error)?.Write($"Background storage release failed: {ex.Message}");
                return released;
            }

            bool unlinked;
            using (this.lowestLockObject.EnterScope())
            {
                unlinked = node.onMemoryNext is null;
            }

            if (unlinked)
            {// Released
                released = true;
                firstUnreleased = null;
            }
            else
            {// Locked
                firstUnreleased ??= node;
            }
        }

        return released;
    }

    /// <summary>
    /// Moves the specified <see cref="StorageObject"/> to the most recently used position in the list.
    /// Updates the object's size and the total memory usage.
    /// </summary>
    /// <param name="node">The <see cref="StorageObject"/> to move. It belongs to an enabled map, and is not pinned.</param>
    /// <param name="newSize">The new size of the object.</param>
    internal void MoveToRecent(StorageObject node, int newSize)
    {
        Debug.Assert(node.storageMap.IsEnabled && !node.IsPinned);

        newSize = Math.Max(newSize, MinimumDataSize);
        using (this.lowestLockObject.EnterScope())
        {
            this.memoryUsage += newSize - node.size;
            node.size = newSize;
            this.UpdateLinkInternal(node);
        }
    }

    internal void UpdateLink(StorageObject node)
    {
        if (node.storageMap.IsEnabled)
        {// If the storage map is enabled, move to recent.
            using (this.lowestLockObject.EnterScope())
            {
                this.UpdateLinkInternal(node);
            }
        }
    }

    /// <summary>
    /// This is a relatively complex function and forms the core of <see cref="StorageObject"/> creation.<br/>
    /// For a new <see cref="StorageObject"/>, it is created and added to the <see cref="StorageMap"/>.<br/>
    /// If the <see cref="StorageObject"/> is already associated with a <see cref="StorageMap"/>, it is first removed and then added to the new <see cref="StorageMap"/>.
    /// </summary>
    /// <typeparam name="TData">The type of data to be stored in the <see cref="StorageObject"/>.</typeparam>
    /// <param name="pointId">The identifier of the storage point.</param>
    /// <param name="storageObject">A reference to the <see cref="StorageObject"/> instance. If null, a new instance will be created.</param>
    /// <param name="storageMap">The <see cref="StorageMap"/> to which the <see cref="StorageObject"/> will be associated.</param>
    /// <param name="file">The first storage file of an existing object, or <see langword="null"/> if the data has not been written.</param>
    /// <returns><see langword="true"/> if the object was added to the map; <see langword="false"/> if it already exists.</returns>
    internal bool GetOrCreate<TData>(ref ulong pointId, [NotNull] ref StorageObject? storageObject, StorageMap storageMap, StorageMigration.MovedFile? file = default)
    {
        using (this.lowestLockObject.EnterScope())
        {
            if (!storageMap.IsEnabled)
            {// StorageMap is disabled.
                if (storageObject is null)
                {
                    var created = new StorageObject();
                    created.Initialize(pointId, TinyhandTypeIdentifier.GetTypeIdentifier<TData>(), storageMap);
                    Volatile.Write(ref storageObject, created);
                    // storageObject.Goshujin = storageMap.StorageObjects;
                }

                return false;
            }

            uint typeIdentifier;
            StorageObject initializedObject;
            if (storageObject is null)
            {// Create a new object.
                if (pointId != 0 &&
                    storageMap.StorageObjects.PointIdChain.TryGetValue(pointId, out storageObject!))
                {// Found existing StorageObject.
                    return false;
                }

                typeIdentifier = TinyhandTypeIdentifier.GetTypeIdentifier<TData>();
                pointId = RandomVault.Default.NextUInt64();
                initializedObject = new();
            }
            else
            {// Use an existing object.
                if (storageObject.Goshujin == storageMap.StorageObjects)
                {// Already exists in the specified StorageMap.
                    return false;
                }

                typeIdentifier = storageObject.TypeIdentifier;
                pointId = RandomVault.Default.NextUInt64(); // storageObject.PointId;
                storageObject.Goshujin = default;
                initializedObject = storageObject;
            }

            while (true)
            {
                if (pointId != 0 && !storageMap.StorageObjects.PointIdChain.ContainsKey(pointId))
                {
                    break;
                }

                pointId = RandomVault.Default.NextUInt64();
            }

            // The changes of the object are recorded as soon as it is initialized, and must follow these records.
            if (((IStructuralObject)storageMap).TryGetJournalWriter(out var root, out var writer, true) == true)
            {
                writer.Write(JournalRecordType.AddItem);
                writer.Write(pointId);
                writer.Write(typeIdentifier);
                root.AddJournalAndDispose(ref writer);
            }

            if (file is not null)
            {
                initializedObject.SetFirstFile(pointId, storageMap, file);
            }

            initializedObject.Initialize(pointId, typeIdentifier, storageMap);
            initializedObject.Goshujin = storageMap.StorageObjects;
            if (initializedObject.IsPinned && initializedObject.onMemoryNext is null)
            {
                this.AddToPinnedList(initializedObject);
            }

            if (initializedObject.HasData)
            {
                this.movedObjects?.Add(initializedObject);
            }

            Volatile.Write(ref storageObject, initializedObject);
            return true;
        }
    }

    internal StorageObject? TryGet(ulong pointId, StorageMap storageMap)
    {
        using (this.lowestLockObject.EnterScope())
        {
            return storageMap.StorageObjects.PointIdChain.TryGetValue(pointId, out var storageObject) ? storageObject : default;
        }
    }

    internal void Release(StorageObject node, bool removeFromStorageMap)
    {
        using (this.lowestLockObject.EnterScope())
        {
            this.ReleaseInternal(node, removeFromStorageMap);
        }
    }

    internal void AddStorage(StorageObject storageObject, StorageId storageId)
    {// Set the latest storage file of the object, and delete the file that exceeds the number of histories.
        ulong fileIdToDelete;
        using (this.lowestLockObject.EnterScope())
        {
            fileIdToDelete = AddStorageInternal(storageObject, storageId);
        }

        this.DeleteObsoleteFile(storageObject, fileIdToDelete);
    }

    /// <summary>
    /// Updates the state of the object after its data has been stored.<br/>
    /// The storage file, its journal record, and the unsaved position are updated at once, so that a saved map is consistent with the journal.
    /// </summary>
    /// <param name="storageObject">The object whose data has been stored.</param>
    /// <param name="storageId">The new storage file, or an invalid identifier if the data is identical to the latest file.</param>
    /// <param name="recordState">The record state obtained before the data was serialized.</param>
    /// <param name="journalPosition">The journal position obtained before the data was serialized.</param>
    /// <param name="file">The file of moved data, or <see langword="null"/> if the file has already been written.</param>
    internal void CompleteStore(StorageObject storageObject, StorageId storageId, uint recordState, ulong journalPosition, StorageMigration.MovedFile? file = default)
    {
        ulong fileIdToDelete = default;
        using (this.lowestLockObject.EnterScope())
        {
            if (!storageId.IsValid && storageObject.UnsavedPosition != 0)
            {// The changes cancel each other out. Advance the position, since the file already reflects them.
                storageId = new(journalPosition, storageObject.storageId0.FileId, storageObject.storageId0.Hash);
            }

            if (storageId.IsValid)
            {
                fileIdToDelete = AddStorageInternal(storageObject, storageId);
                storageObject.AddStorageJournal();
                if (file is not null)
                {
                    storageObject.storageMap.Migration!.AddFile(file, storageObject);
                }

                storageObject.SetRestorable(true);
            }

            storageObject.UpdateUnsavedPosition(recordState, journalPosition);
        }

        if (storageId.IsValid)
        {
            storageObject.storageMap.AddToSaveQueue();
        }

        this.DeleteObsoleteFile(storageObject, fileIdToDelete);
    }

    /// <summary>
    /// Waits until the first files of the data that is being moved from its parents have been written, regardless of the results.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for each storage.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task WaitForMovedData(TimeSpan timeout)
    {
        foreach (var x in Volatile.Read(ref this.storageMaps))
        {
            if (x.Migration is { } migration)
            {
                await migration.WaitForFiles(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>
    /// Reports that the moved data has been recorded in the journal.
    /// </summary>
    /// <param name="storageObject">The object whose data has been moved.</param>
    internal void CompleteMove(StorageObject storageObject)
    {
        using (this.lowestLockObject.EnterScope())
        {
            storageObject.SetRestorable(true);
        }
    }

    internal void RemoveLatestStorage(StorageObject storageObject)
    {// The latest storage file has been lost, so the previous one is used.
        ulong fileIdToDelete;
        using (this.lowestLockObject.EnterScope())
        {
            fileIdToDelete = storageObject.RemoveLatestStorage();
        }

        this.DeleteObsoleteFile(storageObject, fileIdToDelete);
    }

    internal void DeleteLatestStorageForTest(StorageObject storageObject)
    {
        ulong fileId = 0;
        using (this.lowestLockObject.EnterScope())
        {
            if (storageObject.storageId1.IsValid)
            {
                fileId = storageObject.storageId0.FileId;
            }
        }

        if (fileId != 0)
        {
            storageObject.storageMap.Storage.DeleteAsync(ref fileId).ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }

    internal void EraseStorage(StorageObject storageObject, bool writeJournal)
    {
        ulong id0;
        ulong id1;
        ulong id2;
        // ulong id3;

        using (this.lowestLockObject.EnterScope())
        {
            if (writeJournal)
            {
                storageObject.AddDeleteJournal();
            }

            this.ReleaseInternal(storageObject, true);
            storageObject.dataControlState &= ~DataControlState.Pinned; // The data is deleted, so it is no longer pinned (a pinned object must have data).

            id0 = storageObject.storageId0.FileId;
            id1 = storageObject.storageId1.FileId;
            id2 = storageObject.storageId2.FileId;
            // id3 = this.storageId3.FileId;

            storageObject.storageId0 = default;
            storageObject.storageId1 = default;
            storageObject.storageId2 = default;
            // this.storageId3 = default;
        }

        storageObject.storageMap.AddToSaveQueue();

        // Delete storage
        this.DeleteObsoleteFile(storageObject, id0);
        this.DeleteObsoleteFile(storageObject, id1);
        this.DeleteObsoleteFile(storageObject, id2);

        /*if (id3 != 0)
        {
            storage.DeleteAndForget(ref id3);
        }*/
    }

    /// <summary>
    /// Saves the objects whose save delay has elapsed. Locked objects are tried again in the next second, so they do not delay the others.
    /// </summary>
    /// <param name="tempArray">The array that receives the objects of a batch.</param>
    /// <param name="crystalControl">The control.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if there were objects to be saved.</returns>
    internal async Task<bool> ProcessSaveQueue(StorageObject[] tempArray, CrystalControl crystalControl, CancellationToken cancellationToken)
    {
        var threshold = crystalControl.SystemTimeInSeconds - crystalControl.DefaultSaveDelaySeconds;
        var result = false;
        List<Task>? lockedObjects = default;
        while (true)
        {
            var count = 0;
            using (this.lowestLockObject.EnterScope())
            {
                while (this.saveQueueHead is not null && count < tempArray.Length)
                {
                    var node = this.saveQueueHead;
                    if (node.saveQueueTime > threshold)
                    {// Not yet time to save.
                        break;
                    }

                    this.RemoveFromSaveQueue(node);
                    tempArray[count++] = node;
                }
            }

            if (count == 0)
            {
                break;
            }
            else
            {
                result = true;
            }

            for (var i = 0; i < count; i++)
            {
                if (!await TryStore(tempArray[i], TimeSpan.Zero).ConfigureAwait(false))
                {// The object may be locked by many users one after another, so a short wait is necessary to save it at some time.
                    (lockedObjects ??= new()).Add(WaitAndStore(tempArray[i]));
                }
            }

            Array.Clear(tempArray, 0, count);
            if (count < tempArray.Length)
            {
                break;
            }
        }

        if (lockedObjects is not null)
        {
            await Task.WhenAll(lockedObjects).ConfigureAwait(false);
        }

        return result;

        async Task<bool> TryStore(StorageObject node, TimeSpan timeout)
        {// Returns false if the object is locked.
            try
            {
                var storeResult = await node.TryStoreData(true, timeout, cancellationToken).ConfigureAwait(false);
                if (storeResult == CrystalResult.DataIsLocked)
                {
                    this.AddToSaveQueue(node, node.IsReleaseSuspended);
                }

                return storeResult != CrystalResult.NotStarted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// Keep the background task running (it would stop saving and releasing everything).
                this.AddToSaveQueue(node);
                this.Logger?.GetWriter(LogLevel.Error)?.Write($"Queued storage save failed: {ex.Message}");
                return true;
            }
        }

        async Task WaitAndStore(StorageObject node)
        {
            if (!await TryStore(node, TimeSpan.FromMilliseconds(LockTimeoutInMilliseconds)).ConfigureAwait(false))
            {
                this.AddToSaveQueue(node, true);
            }
        }
    }

    /// <summary>
    /// Adds the object to the save queue.
    /// </summary>
    /// <param name="node">The object to be saved. If its data was changed, a memory barrier is necessary before the call.</param>
    /// <param name="isUrgent">Whether to process the object the next time instead of after the save delay.</param>
    internal void AddToSaveQueue(StorageObject node, bool isUrgent = false)
    {
        if (this.CrystalControl is not { } crystalControl)
        {
            return;
        }
        else if (!isUrgent && Volatile.Read(ref node.saveQueueTime) != 0)
        {// Already added. The object is removed from the queue before its data is saved.
            return;
        }

        using (this.lowestLockObject.EnterScope())
        {
            if (node.saveQueueTime != 0)
            {
                if (!isUrgent)
                {
                    return;
                }

                this.RemoveFromSaveQueue(node);
            }

            var time = crystalControl.SystemTimeInSeconds;
            if (isUrgent)
            {
                time -= crystalControl.DefaultSaveDelaySeconds - 1;
            }

            node.saveQueueTime = time == 0 ? 1 : time; // 0: Not added

            if (this.saveQueueHead is null)
            {// First node
                this.saveQueueHead = node;
                node.saveQueueNext = node;
                node.saveQueuePrevious = node;
                return;
            }

            node.saveQueueNext = this.saveQueueHead;
            node.saveQueuePrevious = this.saveQueueHead.saveQueuePrevious;
            this.saveQueueHead.saveQueuePrevious!.saveQueueNext = node;
            this.saveQueueHead.saveQueuePrevious = node;
            if (isUrgent)
            {
                this.saveQueueHead = node;
            }
        }
    }

    /// <summary>
    /// Requests the background task to save the objects that have unsaved changes before a journal position.
    /// </summary>
    /// <param name="storageMap">The map of the objects.</param>
    /// <param name="journalPosition">The journal position.</param>
    /// <param name="unloadedObjects">Receives the objects whose data could not be loaded when the journal was replayed. They must be loaded first.</param>
    internal void RequestSave(StorageMap storageMap, ulong journalPosition, ref List<StorageObject>? unloadedObjects)
    {
        using (this.lowestLockObject.EnterScope())
        {
            foreach (var x in storageMap.StorageObjects)
            {
                var unsavedPosition = x.UnsavedPosition;
                if (unsavedPosition == 0 || unsavedPosition.CircularCompareTo(journalPosition) >= 0)
                {
                    continue;
                }

                if (x.HasData)
                {
                    this.AddToSaveQueue(x, true);
                }
                else
                {
                    (unloadedObjects ??= new()).Add(x);
                }
            }
        }
    }

    /*internal bool CompareMap(StorageMap map1, StorageMap map2)
    {
        using (this.lowestLockObject.EnterScope())
        {
            var objects1 = map1.StorageObjects;
            var objects2 = map2.StorageObjects;

            if (objects1.Count != objects2.Count)
            {
                return false;
            }

            foreach (var x in objects1.PointIdChain)
            {
                if (!objects2.PointIdChain.TryGetValue(x.PointId, out var y))
                {
                    return false;
                }

                if (!x.Compare(y))
                {
                    return false;
                }
            }
        }

        return true;
    }*/

    private static ulong AddStorageInternal(StorageObject storageObject, StorageId storageId)
    {// Lock:StorageControl. Returns the file to delete, or 0.
        ulong fileIdToDelete;
        if (storageObject.storageId0.IsValid && storageObject.storageId0.FileId == storageId.FileId)
        {// The same file
            fileIdToDelete = 0;
            storageObject.storageId0 = storageId;
            return fileIdToDelete;
        }

        var numberOfHistories = storageObject.storageMap.Storage.NumberOfHistoryFiles;
        if (numberOfHistories <= 1)
        {
            fileIdToDelete = storageObject.storageId0.FileId;
            storageObject.storageId0 = storageId;
        }
        else if (numberOfHistories == 2)
        {
            fileIdToDelete = storageObject.storageId1.FileId;
            storageObject.storageId1 = storageObject.storageId0;
            storageObject.storageId0 = storageId;
        }
        else
        {
            fileIdToDelete = storageObject.storageId2.FileId;
            storageObject.storageId2 = storageObject.storageId1;
            storageObject.storageId1 = storageObject.storageId0;
            storageObject.storageId0 = storageId;
        }

        return fileIdToDelete;
    }

    private static void AddToList(List<StorageObject> list, StorageObject? head)
    {
        for (var node = head; node is not null; node = node.onMemoryNext == head ? null : node.onMemoryNext)
        {
            list.Add(node);
        }
    }

    private void DeleteObsoleteFile(StorageObject storageObject, ulong fileId)
    {
        if (fileId != 0 && this.CrystalControl is not null)
        {// The files are not deleted while testing the journal, since they are referenced by the actual map.
            storageObject.storageMap.Storage.DeleteObsoleteFile(fileId);
        }
    }

    private void AddToMemoryList(StorageObject node)
    {
        if (this.onMemoryHead is null)
        {// First node
            this.onMemoryHead = node;
            node.onMemoryNext = node;
            node.onMemoryPrevious = node;
            return;
        }

        node.onMemoryNext = this.onMemoryHead;
        node.onMemoryPrevious = this.onMemoryHead!.onMemoryPrevious;
        this.onMemoryHead.onMemoryPrevious!.onMemoryNext = node;
        this.onMemoryHead.onMemoryPrevious = node;
        this.onMemoryHead = node;
    }

    private void AddToPinnedList(StorageObject node)
    {
        if (this.pinnedHead is null)
        {// First node
            this.pinnedHead = node;
            node.onMemoryNext = node;
            node.onMemoryPrevious = node;
            return;
        }

        node.onMemoryNext = this.pinnedHead;
        node.onMemoryPrevious = this.pinnedHead!.onMemoryPrevious;
        this.pinnedHead.onMemoryPrevious!.onMemoryNext = node;
        this.pinnedHead.onMemoryPrevious = node;
        this.pinnedHead = node;
    }

    private void RemoveFromMemoryList(StorageObject node)
    {
        if (node.onMemoryPrevious is null || node.onMemoryNext is null)
        {
            return;
        }

        if (node.storageMap.IsEnabled)
        {
            this.memoryUsage -= node.Size;
        }

        node.size = 0;

        if (node.onMemoryNext == node)
        {
            this.onMemoryHead = null;
        }
        else
        {
            node.onMemoryNext.onMemoryPrevious = node.onMemoryPrevious;
            node.onMemoryPrevious.onMemoryNext = node.onMemoryNext;
            if (this.onMemoryHead == node)
            {
                this.onMemoryHead = node.onMemoryNext;
            }
        }

        node.onMemoryPrevious = default;
        node.onMemoryNext = default;
    }

    private void RemoveFromPinnedList(StorageObject node)
    {
        if (node.onMemoryPrevious is null || node.onMemoryNext is null)
        {
            return;
        }

        // The size of pinned data is not included in memoryUsage (see SetStorageSize()), so it is not subtracted.
        node.size = 0;

        if (node.onMemoryNext == node)
        {
            this.pinnedHead = null;
        }
        else
        {
            node.onMemoryNext.onMemoryPrevious = node.onMemoryPrevious;
            node.onMemoryPrevious.onMemoryNext = node.onMemoryNext;
            if (this.pinnedHead == node)
            {
                this.pinnedHead = node.onMemoryNext;
            }
        }

        node.onMemoryPrevious = default;
        node.onMemoryNext = default;
    }

    private void ReleaseInternal(StorageObject node, bool removeFromStorageMap)
    {
        if (node.IsPinned)
        {
            this.RemoveFromPinnedList(node);
        }
        else
        {
            this.RemoveFromMemoryList(node);
        }

        // ToSave list.
        this.RemoveFromSaveQueue(node);

        if (removeFromStorageMap)
        {
            node.Goshujin = default;
        }
    }

    private void RemoveFromSaveQueue(StorageObject node)
    {
        if (node.saveQueuePrevious is null || node.saveQueueNext is null)
        {
            return;
        }

        if (node.saveQueueNext == node)
        {// Only one node in the list.
            this.saveQueueHead = null;
        }
        else
        {
            node.saveQueueNext.saveQueuePrevious = node.saveQueuePrevious;
            node.saveQueuePrevious.saveQueueNext = node.saveQueueNext;
            if (this.saveQueueHead == node)
            {
                this.saveQueueHead = node.saveQueueNext;
            }
        }

        node.saveQueuePrevious = default;
        node.saveQueueNext = default;
        node.saveQueueTime = 0;
    }

    private void UpdateLinkInternal(StorageObject node)
    {
        if (node.IsPinned)
        {// Pinned data does not update links.
            return;
        }

        if (node.onMemoryNext is null ||
            node.onMemoryPrevious is null)
        {// Not added to the list.
            if (this.onMemoryHead is null)
            {// First node
                this.onMemoryHead = node;
                node.onMemoryNext = node;
                node.onMemoryPrevious = node;
                return;
            }
        }
        else
        {// Remove the node from the list.
            if (node.onMemoryNext == node)
            {// Only one node in the list.
                return;
            }

            node.onMemoryNext.onMemoryPrevious = node.onMemoryPrevious;
            node.onMemoryPrevious.onMemoryNext = node.onMemoryNext;
            if (this.onMemoryHead == node)
            {
                this.onMemoryHead = node.onMemoryNext;
            }
        }

        node.onMemoryNext = this.onMemoryHead;
        node.onMemoryPrevious = this.onMemoryHead!.onMemoryPrevious;
        this.onMemoryHead.onMemoryPrevious!.onMemoryNext = node;
        this.onMemoryHead.onMemoryPrevious = node;
        this.onMemoryHead = node;
    }

    /// <summary>
    /// Gets all objects in memory. The lists are read at once, since an object can be pinned or unpinned at any time.
    /// </summary>
    private List<StorageObject> CreateList()
    {
        List<StorageObject> list = new();
        using (this.lowestLockObject.EnterScope())
        {
            AddToList(list, this.onMemoryHead);
            AddToList(list, this.pinnedHead);
        }

        return list;
    }

    private List<StorageObject> CreateOnMemoryList()
    {
        List<StorageObject> list = new();
        using (this.lowestLockObject.EnterScope())
        {
            AddToList(list, this.onMemoryHead);
        }

        return list;
    }

    private List<StorageObject> CreatePinnedList()
    {
        List<StorageObject> list = new();
        using (this.lowestLockObject.EnterScope())
        {
            AddToList(list, this.pinnedHead);
        }

        return list;
    }

    internal void PinObject(StorageObject node)
    {
        using (this.lowestLockObject.EnterScope())
        {
            this.ChangeDataControlStateInternal(node, node.dataControlState | DataControlState.Pinned);

            /*if (!node.IsPinned)
            {
                node.dataControlState |= DataControlState.Pinned;

                this.ReleaseInternal(node, false);
                node.onMemoryNext = this.pinnedHead;
                this.pinnedHead = node;
            }*/
        }
    }

    internal void SetDataControlState(StorageObject node, DataControlState newState)
    {
        using (this.lowestLockObject.EnterScope())
        {
            this.ChangeDataControlStateInternal(node, newState);
        }
    }

    internal void ChangeDataControlStateInternal(StorageObject node, DataControlState newState)
    {
        var oldState = node.dataControlState;
        if (!node.storageMap.IsEnabled)
        {
            node.dataControlState = newState;
            return;
        }

        var size = node.size;

        if (!oldState.HasFlag(DataControlState.Pinned))
        {
            if (newState.HasFlag(DataControlState.Pinned))
            {// Unpinned -> Pinned
                this.RemoveFromMemoryList(node);
                node.size = size;
                this.AddToPinnedList(node);
            }
        }
        else
        {
            if (!newState.HasFlag(DataControlState.Pinned))
            {// Pinned -> Unpinned
                this.RemoveFromPinnedList(node);
                node.size = Math.Max(size, MinimumDataSize);
                this.memoryUsage += node.size;
                this.AddToMemoryList(node);
            }
        }

        node.dataControlState = newState;
    }
}
