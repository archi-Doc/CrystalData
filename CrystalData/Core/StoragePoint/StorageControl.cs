// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1202

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Arc;
using CrystalData.Filer;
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
    private const int NumberOfTasks = FilerBase.DefaultConcurrentTasks; // The number of objects that are saved at the same time.

    /// <summary>
    /// The time after which a method called by the background task returns, so that it does not delay the others.
    /// </summary>
    internal static readonly TimeSpan ProcessingTime = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Represents the disabled storage control.
    /// </summary>
    internal static readonly StorageControl Disabled = new();

    #region FiendAndProperty

    /// <summary>
    /// A lock object used for exclusive control for StorageControl, StorageMap, StoragePoint, and StorageObject.<br/>
    /// To prevent deadlocks, do not call external functions while holding this lock. The locks of <see cref="Disabled"/>, the storage, the journal, and the crystals can be acquired afterwards, but not before.
    /// </summary>
    private readonly Lock lowestLockObject;

    internal Lock LowestLockObject => this.lowestLockObject;

    private readonly Queue<StorageObject> releaseQueue = new(); // Lock:StorageControl The objects whose release has been suspended.
    private StorageMap[] storageMaps;
    private volatile UnitState unitState;
    private long memoryUsage;
    private StorageObject? onMemoryHead; // head is the most recently used object. head.previous is the least recently used object. Objects used since then have a flag, see UpdateLink().
    private StorageObject? saveQueueHead;
    private StorageObject? pinnedHead;
    private int onMemoryCount; // The number of objects in the list of onMemoryHead.
    private int pinnedCount; // The number of objects in the list of pinnedHead.
    private List<StorageObject>? movedObjects; // The objects that have been moved to a map since BeginStoring(), or null if the data is not being stored.
    private int releaseFailureTime = -1; // The time (in seconds) when ReleaseStorage() failed, or could not release any object.
    private int numberOfHeldObjects; // Volatile, Lock:StorageControl (write) The number of objects that the journal waits for, see HoldJournal().

    /// <summary>
    /// Gets a value indicating whether the journal contains records that must not be saved yet, see <see cref="HoldJournal(StorageObject)"/>.
    /// </summary>
    internal bool IsJournalHeld => Volatile.Read(ref this.numberOfHeldObjects) > 0;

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
    /// <remarks>It is the serialized size when the data was loaded, set, or saved, and at least 256 bytes for each storage point. New default data counts 256 bytes. Later changes count after the next save.</remarks>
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
    /// Gets a value indicating whether the limit is exceeded. Data that has not been used recently is then released in the background.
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
        if (node.size == newSize && node.IsLinked)
        {// Not changed
            return;
        }

        using (this.lowestLockObject.EnterScope())
        {
            if (!node.IsInMemory)
            {// Released or deleted in the meantime
                return;
            }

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
            await this.ReleaseObjects(storeMode, cancellationToken).ConfigureAwait(false);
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
        List<StorageObject> lockedObjects = new();
        ExceptionDispatchInfo? exception = default;
        await ForEach(list.Count, TryStore, cancellationToken).ConfigureAwait(false);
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

        exception?.Throw();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask TryStore(int index)
        {
            try
            {
                if (await list[index].TryStoreData().ConfigureAwait(false) == CrystalResult.NotStarted)
                {
                    lock (lockedObjects)
                    {
                        lockedObjects.Add(list[index]);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.CompareExchange(ref exception, ExceptionDispatchInfo.Capture(ex), null);
            }
        }
    }

    /// <summary>
    /// Saves and releases the objects in memory, and saves the pinned objects. An object that cannot be saved does not prevent the others from being saved.<br/>
    /// The method waits for locked objects without a limit, and for the writers of collections up to <see cref="CrystalOptions.TimeoutUntilForcedRelease"/>. Data that is loaded in the meantime stays in memory, so that the method ends although other threads continue to read.
    /// </summary>
    /// <param name="storeMode"><see cref="StoreMode.ForceRelease"/> not to wait for the writers of collections.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the operation.</returns>
    /// <exception cref="IOException">Some objects could not be saved. They stay in memory.</exception>
    internal async Task ReleaseObjects(StoreMode storeMode, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? exception = default;
        var isForced = storeMode == StoreMode.ForceRelease;
        var startTime = Stopwatch.GetTimestamp();
        var objects = this.CreateList(); // The objects that have not been released or saved yet.
        objects.RemoveAll(static x => !x.IsReplayed); // The data is kept until the journal can be read.
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ForEach(objects.Count, TryRelease, cancellationToken).ConfigureAwait(false);
                objects.RemoveAll(static x => x is null);
                if (objects.Count == 0)
                {
                    break;
                }

                // Since a locked object cannot be released, wait briefly and then attempt to store and release it again.
                await Task.Delay(IntervalInMilliseconds, cancellationToken).ConfigureAwait(false);
                isForced |= this.CrystalControl is { } crystalControl && Stopwatch.GetElapsedTime(startTime) > crystalControl.Options.TimeoutUntilForcedRelease;
            }
        }
        finally
        {// Canceled: the collections that have been closed must accept writers again.
            foreach (var x in objects)
            {
                CancelRelease(x);
            }
        }

        exception?.Throw();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask TryRelease(int index)
        {// Removes the object from the list unless it must be tried again.
            var node = objects[index];
            try
            {
                if (node.IsPinned)
                {// The data stays in memory.
                    if (await node.TryStoreData().ConfigureAwait(false) == CrystalResult.NotStarted)
                    {// Locked
                        return;
                    }
                }
                else if (!await node.StoreData(StoreMode.TryRelease, false).ConfigureAwait(false))
                {
                    if (!isForced || !await node.TryForceRelease().ConfigureAwait(false))
                    {
                        return;
                    }

                    this.Logger?.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Unload.ForceUnloaded, node.ToString());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// The data stays in memory until it can be saved.
                Interlocked.CompareExchange(ref exception, ExceptionDispatchInfo.Capture(ex), null);
                CancelRelease(node);
            }

            objects[index] = null!;
        }

        void CancelRelease(StorageObject node)
        {
            if (node is { IsReleaseSuspended: true, })
            {
                this.AddToReleaseQueue(node);
            }
        }
    }

    /// <summary>
    /// Requests the background task to complete the release of an object.
    /// </summary>
    /// <param name="node">The object whose release has been suspended.</param>
    internal void AddToReleaseQueue(StorageObject node)
    {
        using (this.lowestLockObject.EnterScope())
        {
            if (!this.releaseQueue.Contains(node))
            {
                this.releaseQueue.Enqueue(node);
            }
        }
    }

    /// <summary>
    /// Completes the releases that have been suspended, because a collection had a writer, or the data continued to be changed. This method is called every second.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task CompleteReleases(CancellationToken cancellationToken)
    {
        var startTime = Stopwatch.GetTimestamp();
        for (var i = this.releaseQueue.Count; i > 0 && Stopwatch.GetElapsedTime(startTime) < ProcessingTime; i--)
        {
            StorageObject? node;
            using (this.lowestLockObject.EnterScope())
            {
                if (!this.releaseQueue.TryDequeue(out node))
                {
                    return;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await node.TryCompleteRelease().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// Keep the background task running (it would stop saving and releasing everything).
                this.Logger?.GetWriter(LogLevel.Error)?.Write($"Suspended release failed: {ex.Message}");
            }

            if (node.IsReleaseSuspended)
            {
                this.AddToReleaseQueue(node);
            }
        }
    }

    /// <summary>
    /// Releases the objects that have not been used recently while the memory usage exceeds the limit, for a limited time.<br/>
    /// After a failure (e.g. the disk is full), or if no object can be released, the next attempt is made in the next second.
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
        var remaining = Volatile.Read(ref this.onMemoryCount); // The flag of recently used objects is ignored after each object has been examined once, so that memory is released even if all objects are used all the time.
        var startTime = Stopwatch.GetTimestamp();
        while (this.StorageReleaseRequired &&
            !cancellationToken.IsCancellationRequested &&
            Stopwatch.GetElapsedTime(startTime) < ProcessingTime)
        {
            StorageObject? node;
            using (this.lowestLockObject.EnterScope())
            {
                if (firstUnreleased?.onMemoryNext is null)
                {// Released by another thread.
                    firstUnreleased = null;
                }

                node = this.onMemoryHead?.onMemoryPrevious; // Get the least recently used node, unless it has the flag.
                if (node is null || node == firstUnreleased)
                {// No storage objects to release, or every object has been tried without release.
                    if (!released)
                    {// Each attempt can serialize the data.
                        this.releaseFailureTime = currentTime;
                    }

                    break;
                }

                this.UpdateLinkInternal(node);
                if (remaining-- > 0 && node.isRecentlyUsed)
                {// Second chance: the object has been used since it was moved to this position.
                    node.isRecentlyUsed = false;
                    firstUnreleased = null;
                    continue;
                }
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
    /// <param name="node">The <see cref="StorageObject"/> to move. It belongs to an enabled map. If it is pinned, it stays in the list of the pinned objects.</param>
    /// <param name="newSize">The new size of the object.</param>
    internal void MoveToRecent(StorageObject node, int newSize)
    {
        Debug.Assert(node.storageMap.IsEnabled);

        newSize = Math.Max(newSize, MinimumDataSize);
        using (this.lowestLockObject.EnterScope())
        {
            if (!node.IsInMemory)
            {// Deleted in the meantime, see StorageObject.DeleteData()
                return;
            }

            if (node.IsPinned)
            {// The data was loaded again after its suspended release had been completed. Its size is not included in memoryUsage.
                node.size = newSize;
                if (node.onMemoryNext is null)
                {
                    this.AddToPinnedList(node);
                }

                return;
            }

            this.memoryUsage += newSize - node.size;
            node.size = newSize;
            node.isRecentlyUsed = true;
            this.UpdateLinkInternal(node);
        }
    }

    /// <summary>
    /// Reports that the data of an object is being used, and adds the object to the list of the objects in memory if it is not in a list.
    /// </summary>
    /// <param name="node">The object, whose data is in memory.</param>
    internal void UpdateLink(StorageObject node)
    {
        if (node.IsLinked)
        {// This method is called for each access, so it neither takes the lock nor changes the list. ReleaseStorage() moves the object.
            if (!node.isRecentlyUsed)
            {
                node.isRecentlyUsed = true;
            }
        }
        else if (node.storageMap.IsEnabled)
        {
            using (this.lowestLockObject.EnterScope())
            {
                if (node.IsInMemory && node.storageControl == this)
                {// Otherwise, the data has been released or deleted in the meantime, or is being moved to a map by another thread, which adds the object.
                    node.isRecentlyUsed = true;
                    this.UpdateLinkInternal(node);
                }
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
    /// <param name="storagePoint">The storage point that receives the identifier. It is necessary if the map is enabled.</param>
    /// <param name="file">The first storage file of an existing object, or <see langword="null"/> if the data has not been written.</param>
    /// <returns><see langword="true"/> if the object was added to the map; <see langword="false"/> if it already exists, or if the data that contains the storage point has been released. In the second case, no object is created or moved.</returns>
    internal bool GetOrCreate<TData>(ref ulong pointId, ref StorageObject? storageObject, StorageMap storageMap, IStructuralObject? storagePoint = default, StorageMigration.MovedFile? file = default)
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

            using var previousScope = storageObject is null ? default : storageObject.storageControl.lowestLockObject.EnterScope(); // An existing object can still be used with the previous control at the same time, see SetDataControlState(). The disabled control must not wait for another one, since this is the reverse order.
            uint typeIdentifier;
            StorageObject initializedObject;
            if (storageObject is null)
            {// Create a new object.
                if (pointId != 0 &&
                    storageMap.StorageObjects.PointIdChain.TryGetValue(pointId, out storageObject!))
                {// Found existing StorageObject.
                    return false;
                }
                else if (IsReleased(storagePoint))
                {// The new identifier would not be saved.
                    return false;
                }

                typeIdentifier = TinyhandTypeIdentifier.GetTypeIdentifier<TData>();
                pointId = RandomVault.Default.NextUInt64();
                initializedObject = new();
            }
            else
            {// Use an existing object.
                if (storageObject.Goshujin == storageMap.StorageObjects || storageObject.IsDeleted)
                {// Already exists in the specified StorageMap, or has been deleted by another thread since it was created.
                    return false;
                }
                else if (IsReleased(storagePoint))
                {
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
                storageMap.ReportPoint();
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
            if (!SnapshotScope.IsActive)
            {// The parent must be saved with the identifier before it is released, see IsReleased(). A snapshot that is being created already includes it.
                storagePoint?.StructuralRoot?.AddToSaveQueue();
            }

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

    internal void Release(StorageObject node)
    {
        using (this.lowestLockObject.EnterScope())
        {
            this.ReleaseInternal(node, false);
        }
    }

    /// <summary>
    /// Applies a record of the latest storage file of an object, and deletes the file that exceeds the number of histories.
    /// </summary>
    /// <param name="storageObject">The object.</param>
    /// <param name="storageId">The storage file.</param>
    /// <returns><see langword="true"/> if the object already referred to the file as an older version, because the later versions had been lost.</returns>
    internal bool AddStorage(StorageObject storageObject, StorageId storageId)
    {
        ulong fileIdToDelete;
        bool isOlderVersion;
        using (this.lowestLockObject.EnterScope())
        {
            isOlderVersion = storageId.IsValid && storageObject.storageId0.FileId != storageId.FileId &&
                (storageObject.storageId1.FileId == storageId.FileId || storageObject.storageId2.FileId == storageId.FileId);
            fileIdToDelete = AddStorageInternal(storageObject, storageId);
        }

        this.DeleteObsoleteFile(storageObject, fileIdToDelete);
        return isOlderVersion;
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
    /// <returns><see langword="false"/> if all files of the storage have been deleted since the new file was created, so that the data must be written again.</returns>
    internal bool CompleteStore(StorageObject storageObject, StorageId storageId, uint recordState, ulong journalPosition, StorageMigration.MovedFile? file = default)
    {
        if (!storageId.IsValid && storageObject.UnsavedPosition == 0 && !storageObject.IsMoving)
        {// Not changed
            return true;
        }

        ulong fileIdToDelete = default;
        IStructuralObject? storagePoint;
        using (this.lowestLockObject.EnterScope())
        {
            if (storageId.IsValid && !storageObject.storageMap.Storage.HasFile(storageId.FileId))
            {// See RemoveStorageFiles(). The file may have been written after the deletion.
                this.DeleteObsoleteFile(storageObject, storageId.FileId);
                return false;
            }

            var isObsolete = file is not null && storageObject.IsRestorable;
            if (isObsolete)
            {// Another thread has stored or deleted the data in the meantime, so the file can be older than the latest one.
                fileIdToDelete = storageId.FileId;
                storageId = default;
            }
            else if (!storageId.IsValid && storageObject.UnsavedPosition != 0)
            {// The changes cancel each other out. Advance the position, since the file already reflects them.
                storageId = new(journalPosition, storageObject.storageId0.FileId, storageObject.storageId0.Hash);
            }

            if (storageId.IsValid)
            {
                fileIdToDelete = AddStorageInternal(storageObject, storageId);
                storageObject.SetFirstFilePending(file is not null);
                storageObject.AddStorageJournal();
                storageObject.storageMap.Storage.CommitFile(storageId.FileId);
                storageObject.storageMap.ReportFile();
                if (file is not null)
                {
                    storageObject.storageMap.Migration!.AddFile(file, storageObject);
                }

                storageObject.SetRestorable(true);
            }

            if (!isObsolete)
            {
                storageObject.UpdateUnsavedPosition(recordState, journalPosition);
            }

            storagePoint = this.CompleteMoveInternal(storageObject);
        }

        if (storagePoint is not null)
        {
            storageObject.RecordPointId(storagePoint);
        }

        if (storageId.IsValid)
        {
            storageObject.storageMap.AddToSaveQueue();
        }

        this.DeleteObsoleteFile(storageObject, fileIdToDelete);
        return true;
    }

    /// <summary>
    /// Prevents the journal from being saved until the data of an object can be restored without its parent.<br/>
    /// Call it before a record that contains the identifier of the object is added (e.g. the parent is added to a collection), since the data in the previous version of the parent may not be available after that record.
    /// </summary>
    /// <param name="storageObject">The object whose data is being moved.</param>
    internal void HoldJournal(StorageObject storageObject)
    {
        if (this.CrystalControl?.Journal is null)
        {
            return;
        }

        using (this.lowestLockObject.EnterScope())
        {
            if (storageObject.TryHoldJournal())
            {
                Volatile.Write(ref this.numberOfHeldObjects, this.numberOfHeldObjects + 1);
            }
        }
    }

    /// <summary>
    /// Waits until the journal can be saved, see <see cref="HoldJournal(StorageObject)"/>.
    /// </summary>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <returns><see langword="false"/> if the journal must not be saved now, because a file could not be written, or after the timeout.</returns>
    internal async Task<bool> WaitForMovedData(TimeSpan timeout)
    {
        var timestamp = Stopwatch.GetTimestamp();
        while (this.IsJournalHeld)
        {
            Task? task = default;
            foreach (var x in Volatile.Read(ref this.storageMaps))
            {
                task ??= x.Migration?.GetTask();
            }

            var remaining = timeout - Stopwatch.GetElapsedTime(timestamp);
            if (task is null || remaining <= TimeSpan.Zero)
            {// The data that could not be written is saved again by the background task.
                return !this.IsJournalHeld;
            }

            await task.WaitAsync(remaining).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return true;
    }

    /// <summary>
    /// Reports that the moved data has been recorded in the journal.
    /// </summary>
    /// <param name="storageObject">The object whose data has been moved.</param>
    internal void CompleteMove(StorageObject storageObject)
    {
        IStructuralObject? storagePoint;
        using (this.lowestLockObject.EnterScope())
        {
            storageObject.SetRestorable(true);
            storagePoint = this.CompleteMoveInternal(storageObject);
        }

        if (storagePoint is not null)
        {
            storageObject.RecordPointId(storagePoint);
        }
    }

    /// <summary>
    /// Updates the state of an object whose data can be restored without the parent, or has been deleted. The caller must hold the lock, and has updated the object.
    /// </summary>
    /// <param name="storageObject">The object.</param>
    /// <returns>The storage point whose identifier must be recorded after the lock has been released, see <see cref="StorageObject.RecordPointId(IStructuralObject)"/>, or <see langword="null"/>.</returns>
    internal IStructuralObject? CompleteMoveInternal(StorageObject storageObject)
    {
        if (storageObject.CompleteMove(out var storagePoint))
        {
            Volatile.Write(ref this.numberOfHeldObjects, this.numberOfHeldObjects - 1);
        }

        return storagePoint;
    }

    /// <summary>
    /// Postpones the journal record that replaces the data in the parent with the identifier of the object. It is added as soon as the data can be restored without the parent.
    /// </summary>
    /// <param name="storageObject">The object whose data has been moved.</param>
    /// <param name="storagePoint">The storage point that holds the object.</param>
    /// <returns><see langword="false"/> if the record can be added now.</returns>
    internal bool TryPostponeRecord(StorageObject storageObject, IStructuralObject storagePoint)
    {
        if (!storageObject.IsMoving)
        {
            return false;
        }

        using (this.lowestLockObject.EnterScope())
        {
            if (!storageObject.IsMoving)
            {
                return false;
            }

            storageObject.SetPointToRecord(storagePoint);
            return true;
        }
    }

    /// <summary>
    /// Gets the storage point whose identifier has not been recorded, because the data is being moved.
    /// </summary>
    /// <param name="storageObject">The object, which is about to be deleted.</param>
    /// <returns>The storage point, or <see langword="null"/>.</returns>
    internal IStructuralObject? TakePointToRecord(StorageObject storageObject)
    {
        using (this.lowestLockObject.EnterScope())
        {
            return storageObject.TakePointToRecord();
        }
    }

    /// <summary>
    /// Uses the previous storage file, because the latest one has been lost.
    /// </summary>
    /// <param name="storageObject">The object.</param>
    /// <param name="journalPosition">The new position of the previous file if the changes that follow it cannot be restored, or 0 to keep its position.</param>
    internal void RemoveLatestStorage(StorageObject storageObject, ulong journalPosition = 0)
    {
        ulong fileIdToDelete;
        using (this.lowestLockObject.EnterScope())
        {
            fileIdToDelete = storageObject.RemoveLatestStorage();
            if (journalPosition != 0 && storageObject.storageId0.IsValid)
            {
                storageObject.storageId0 = new(journalPosition, storageObject.storageId0.FileId, storageObject.storageId0.Hash);
            }

            if (fileIdToDelete != 0 && !ReplayScope.IsActive)
            {// Otherwise, a replay on an older map would move the lost file to the history, and delete a valid one. If there is no other file, it would not apply the changes of new data.
                storageObject.AddStorageJournal();
            }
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

    /// <summary>
    /// Removes an object, whose data has been deleted, and its files.
    /// </summary>
    /// <param name="storageObject">The object.</param>
    /// <param name="writeJournal">Whether to record the deletion.</param>
    /// <returns><see langword="false"/> if another thread has moved the object to a map in the meantime. Call the method of <see cref="StorageObject.storageControl"/> again.</returns>
    internal bool EraseStorage(StorageObject storageObject, bool writeJournal)
    {
        ulong id0;
        ulong id1;
        ulong id2;
        // ulong id3;

        using (this.lowestLockObject.EnterScope())
        {
            if (storageObject.storageControl != this)
            {
                return false;
            }

            if (writeJournal)
            {
                storageObject.AddDeleteJournal();
                storageObject.storageMap.ReportPoint();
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

            storageObject.SetFirstFilePending(false);
            storageObject.SetRestorable(true); // There is nothing to restore.
            this.CompleteMoveInternal(storageObject);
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

        return true;
    }

    /// <summary>
    /// Updates the objects of a map whose storage files have been deleted.
    /// </summary>
    /// <param name="storageMap">The map.</param>
    /// <param name="deletedObjects">The objects of the deleted crystal, or <see langword="null"/> if no other crystal uses the storage.</param>
    internal void RemoveStorageFiles(StorageMap storageMap, List<StorageObject>? deletedObjects)
    {
        using (this.lowestLockObject.EnterScope())
        {
            deletedObjects ??= new(storageMap.StorageObjects);
            foreach (var x in deletedObjects)
            {
                if (x.storageMap == storageMap)
                {
                    this.ReleaseInternal(x, true);
                    x.RemoveStorageFiles(true);
                    this.CompleteMoveInternal(x);
                }
            }

            foreach (var x in storageMap.StorageObjects)
            {
                x.RemoveStorageFiles(false);
                this.CompleteMoveInternal(x);
            }
        }
    }

    /// <summary>
    /// Saves the data in memory that belongs to a map. Data that is locked or cannot be saved is saved by the background task as soon as possible.
    /// </summary>
    /// <param name="storageMap">The map.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task StoreObjects(StorageMap storageMap)
    {
        foreach (var x in this.CreateList())
        {
            if (x.storageMap != storageMap)
            {
                continue;
            }

            try
            {
                if ((await x.TryStoreData().ConfigureAwait(false)).IsSuccess())
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.Logger?.GetWriter(LogLevel.Error)?.Write(ex.Message);
            }

            this.AddToSaveQueue(x, true);
        }
    }

    /// <summary>
    /// Saves the objects whose save delay has elapsed, for a limited time. Locked objects are tried again in the next second, so they do not delay the others.
    /// </summary>
    /// <param name="tempArray">The array that receives the objects of a batch.</param>
    /// <param name="crystalControl">The control.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the time was not sufficient, and there may be more objects to be saved now.</returns>
    internal async Task<bool> ProcessSaveQueue(StorageObject?[] tempArray, CrystalControl crystalControl, CancellationToken cancellationToken)
    {
        var threshold = crystalControl.SystemTimeInSeconds - crystalControl.DefaultSaveDelaySeconds;
        var result = false;
        var startTime = Stopwatch.GetTimestamp();
        List<Task>? lockedObjects = default;
        while (true)
        {
            var count = 0;
            using (this.lowestLockObject.EnterScope())
            {
                var node = this.saveQueueHead;
                var last = node?.saveQueuePrevious;
                while (node is not null && count < tempArray.Length)
                {
                    var next = node == last ? null : node.saveQueueNext;
                    if (node.saveQueueTime <= threshold)
                    {
                        this.RemoveFromSaveQueue(node);
                        tempArray[count++] = node;
                    }
                    else if (node.saveQueueTime != threshold + 1)
                    {// Not yet time to save. The objects behind it were added later.
                        break;
                    }

                    // Otherwise, the object is saved in the next second. It can be before older objects (see AddToSaveQueue()), and must not delay them.
                    node = next;
                }
            }

            if (count == 0)
            {
                break;
            }

            await ForEach(count, TryStoreAt, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < count; i++)
            {
                if (tempArray[i] is { } lockedObject)
                {// The object may be locked by many users one after another, so a short wait is necessary to save it at some time.
                    tempArray[i] = null;
                    (lockedObjects ??= new()).Add(WaitAndStore(lockedObject));
                }
            }

            if (count < tempArray.Length)
            {
                break;
            }
            else if (Stopwatch.GetElapsedTime(startTime) >= ProcessingTime)
            {
                result = true;
                break;
            }
        }

        if (lockedObjects is not null)
        {
            await Task.WhenAll(lockedObjects).ConfigureAwait(false);
        }

        return result;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask TryStoreAt(int index)
        {// Removes the object from the array unless it is locked.
            if (await TryStore(tempArray[index]!, TimeSpan.Zero).ConfigureAwait(false))
            {
                tempArray[index] = null;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<bool> TryStore(StorageObject node, TimeSpan timeout)
        {// Returns false if the object is locked.
            try
            {
                var storeResult = await node.TryStoreData(timeout, cancellationToken).ConfigureAwait(false);
                if (storeResult == CrystalResult.DataIsLocked)
                {
                    this.AddToSaveQueue(node, crystalControl.DefaultSaveDelaySeconds == 0);
                }

                return storeResult != CrystalResult.NotStarted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// Keep the background task running (it would stop saving and releasing everything).
                this.AddToSaveQueue(node, crystalControl.DefaultSaveDelaySeconds == 0); // Not in the same second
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
    /// <param name="isUrgent">Whether to process the object in the next second instead of after the save delay. The request does not postpone an object that has already been added.</param>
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
            var time = crystalControl.SystemTimeInSeconds;
            if (isUrgent)
            {
                time -= crystalControl.DefaultSaveDelaySeconds - 1;
            }

            if (node.saveQueueTime != 0)
            {
                if (!isUrgent || node.saveQueueTime <= time)
                {// Repeated requests must not postpone the save.
                    return;
                }

                this.RemoveFromSaveQueue(node);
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

    /// <summary>
    /// Determines whether the data that contains a storage point has been released, or replaced. The application still refers to the old object, whose changes are not saved.
    /// </summary>
    private static bool IsReleased(IStructuralObject? structuralObject)
    {// Lock:StorageControl. The data of crystals and storage points is also released while holding this lock.
        while (structuralObject?.StructuralParent is { } parent)
        {
            if (parent is StorageObject storageObject)
            {
                return !storageObject.IsData(structuralObject);
            }
            else if (parent is ICrystalInternal crystal)
            {
                return !crystal.IsData(structuralObject);
            }

            structuralObject = parent;
        }

        return false;
    }

    private static ulong AddStorageInternal(StorageObject storageObject, StorageId storageId)
    {// Lock:StorageControl. Returns the file to delete, or 0.
        if (storageObject.storageId0.IsValid && storageObject.storageId0.FileId == storageId.FileId)
        {// The same file
            storageObject.storageId0 = storageId;
            return 0;
        }
        else if (storageObject.storageId1.IsValid && storageObject.storageId1.FileId == storageId.FileId)
        {// An older file is used again, because the later one was lost. It must not be deleted.
            storageObject.storageId0 = storageId;
            storageObject.storageId1 = storageObject.storageId2;
            storageObject.storageId2 = default;
            return 0;
        }
        else if (storageObject.storageId2.IsValid && storageObject.storageId2.FileId == storageId.FileId)
        {
            storageObject.storageId0 = storageId;
            storageObject.storageId1 = default;
            storageObject.storageId2 = default;
            return 0;
        }

        if (storageObject.storageId0.IsValid && storageObject.UnsavedPosition.CircularCompareTo(storageObject.storageId0.JournalPosition) > 0)
        {// The previous file contains all changes before the first unsaved one. Earlier records may have been deleted, or their changes have been given up.
            storageObject.storageId0 = new(storageObject.UnsavedPosition, storageObject.storageId0.FileId, storageObject.storageId0.Hash);
        }

        ulong fileIdToDelete;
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

    /// <summary>
    /// Calls a function for each index with several tasks, because the filers execute several operations at the same time.
    /// </summary>
    /// <param name="count">The number of calls.</param>
    /// <param name="function">The function, which receives the index.</param>
    /// <param name="cancellationToken">A token to cancel the operation. The functions that have been called are completed.</param>
    /// <returns>A task that represents the operation.</returns>
    private static async Task ForEach(int count, Func<int, ValueTask> function, CancellationToken cancellationToken)
    {
        var index = -1;
        var tasks = new Task[Math.Min(count, NumberOfTasks)];
        for (var i = tasks.Length - 1; i >= 0; i--)
        {
            tasks[i] = i > 0 ? Task.Run(Process, CancellationToken.None) : Process();
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task Process()
        {
            for (var i = Interlocked.Increment(ref index); i < count; i = Interlocked.Increment(ref index))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await function(i).ConfigureAwait(false);
            }
        }
    }

    private static void AddToList(List<StorageObject> list, StorageObject? head)
    {
        for (var node = head; node is not null; node = node.onMemoryNext == head ? null : node.onMemoryNext)
        {
            list.Add(node);
        }
    }

    private static void AddFirst(ref StorageObject? head, StorageObject node)
    {
        if (head is null)
        {// First node
            node.onMemoryNext = node;
            node.onMemoryPrevious = node;
        }
        else
        {
            node.onMemoryNext = head;
            node.onMemoryPrevious = head.onMemoryPrevious;
            head.onMemoryPrevious!.onMemoryNext = node;
            head.onMemoryPrevious = node;
        }

        head = node;
    }

    private static bool TryRemove(ref StorageObject? head, StorageObject node)
    {
        if (node.onMemoryPrevious is null || node.onMemoryNext is null)
        {
            return false;
        }

        if (node.onMemoryNext == node)
        {
            head = null;
        }
        else
        {
            node.onMemoryNext.onMemoryPrevious = node.onMemoryPrevious;
            node.onMemoryPrevious.onMemoryNext = node.onMemoryNext;
            if (head == node)
            {
                head = node.onMemoryNext;
            }
        }

        node.onMemoryPrevious = default;
        node.onMemoryNext = default;
        return true;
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
        this.onMemoryCount++;
        AddFirst(ref this.onMemoryHead, node);
    }

    private void AddToPinnedList(StorageObject node)
    {
        this.pinnedCount++;
        AddFirst(ref this.pinnedHead, node);
    }

    private void RemoveFromMemoryList(StorageObject node)
    {
        if (!TryRemove(ref this.onMemoryHead, node))
        {
            return;
        }

        this.onMemoryCount--;
        if (node.storageMap.IsEnabled)
        {
            this.memoryUsage -= node.Size;
        }

        node.size = 0;
    }

    private void RemoveFromPinnedList(StorageObject node)
    {
        if (TryRemove(ref this.pinnedHead, node))
        {// The size of pinned data is not included in memoryUsage (see SetStorageSize()), so it is not subtracted.
            this.pinnedCount--;
            node.size = 0;
        }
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
        if (node.IsPinned || node == this.onMemoryHead)
        {// Pinned data does not update links.
            return;
        }

        if (node.onMemoryNext is not null &&
            node.onMemoryPrevious is not null)
        {// Remove the node from the list, which also contains the head. The links are not cleared, since IsLinked is read without the lock.
            node.onMemoryNext.onMemoryPrevious = node.onMemoryPrevious;
            node.onMemoryPrevious.onMemoryNext = node.onMemoryNext;
            this.onMemoryCount--;
        }

        this.AddToMemoryList(node);
    }

    /// <summary>
    /// Gets all objects in memory. The lists are read at once, since an object can be pinned or unpinned at any time.
    /// </summary>
    private List<StorageObject> CreateList()
    {
        using (this.lowestLockObject.EnterScope())
        {
            List<StorageObject> list = new(this.onMemoryCount + this.pinnedCount);
            AddToList(list, this.onMemoryHead);
            AddToList(list, this.pinnedHead);
            return list;
        }
    }

    /// <summary>
    /// Keeps the data of an object in memory.
    /// </summary>
    /// <param name="node">The object.</param>
    /// <returns><see langword="false"/> if another thread has moved the object to a map in the meantime. Call the method of <see cref="StorageObject.storageControl"/> again.</returns>
    internal bool PinObject(StorageObject node)
    {
        using (this.lowestLockObject.EnterScope())
        {
            return this.TryChangeDataControlState(node, node.dataControlState | DataControlState.Pinned);

            /*if (!node.IsPinned)
            {
                node.dataControlState |= DataControlState.Pinned;

                this.ReleaseInternal(node, false);
                node.onMemoryNext = this.pinnedHead;
                this.pinnedHead = node;
            }*/
        }
    }

    /// <summary>
    /// Changes the control state of an object.
    /// </summary>
    /// <param name="node">The object.</param>
    /// <param name="newState">The new state.</param>
    /// <returns><see langword="false"/> if another thread has moved the object to a map in the meantime. Call the method of <see cref="StorageObject.storageControl"/> again.</returns>
    internal bool SetDataControlState(StorageObject node, DataControlState newState)
    {
        using (this.lowestLockObject.EnterScope())
        {
            return this.TryChangeDataControlState(node, newState);
        }
    }

    private bool TryChangeDataControlState(StorageObject node, DataControlState newState)
    {// Lock:StorageControl
        if (node.storageControl != this)
        {
            return false;
        }
        else if (node.IsDeleted)
        {// The object has been removed from the lists, or is about to be removed.
            return true;
        }

        var oldState = node.dataControlState;
        if (!node.storageMap.IsEnabled)
        {
            node.dataControlState = newState;
            return true;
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
        return true;
    }
}
