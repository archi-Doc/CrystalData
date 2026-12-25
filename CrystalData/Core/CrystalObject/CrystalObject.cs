// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Arc;
using CrystalData.Filer;
using CrystalData.Internal;
using CrystalData.Journal;
using CrystalData.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand.IO;

namespace CrystalData;

internal sealed class CrystalObject<TData> : CrystalObjectBase, ICrystal<TData>, ICrystalInternal
    where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
{// Data + Journal/Waypoint + Filer/FileConfiguration + Storage/StorageConfiguration
    private const int MinimumSaveIntervalInSeconds = 5; // 5 seconds
    private const int MaxReleaseAttempts = 3;
    private const int UnchangedTime = int.MaxValue; // The value of TimeForDataSaving while the data is being released. Each change sets an earlier time, so that it is detected.

    /// <summary>
    /// Whether the data is the metadata of auxiliary storage, which is saved periodically because its changes are recorded in the journal.
    /// </summary>
    private static readonly bool IsMetadata = typeof(TData) == typeof(StorageMap) || typeof(TData) == typeof(SimpleStorageData);

    #region FieldAndProperty

    private readonly SemaphoreLock storeSemaphore = new();
    private readonly SemaphoreLock loadSemaphore = new();
    private SemaphoreLock semaphore = new();
    private Task<CrystalResult>? initialSaveTask;
    private bool requiresSave;
    private volatile bool isReleaseSuspended; // Lock:storeSemaphore (write)
    private TData? data;
    private TData? loadedData; // The data that is not accessible yet, because the journal could not be applied.
    private CrystalFiler? crystalFiler;
    private IStorage? storage;
    private Waypoint waypoint;
    private ulong leadingJournalPosition;
    private ulong requiredJournalPosition; // Volatile
    private ulong gapPosition; // Volatile The journal position after the last change that was too large for the journal (0: none). Later changes can only be restored with a snapshot that follows it.
    private bool isOutdated; // Whether a snapshot newer than the loaded one has been lost.
    private bool isStoredData; // Whether the loaded snapshot is not older than the one recorded in the supplement, so that it includes the changes in the obsolete journal files.
    private volatile bool isDeleting; // Whether the storage is being deleted with this crystal. Afterwards, the state is Deleted.
    private CrystalConfiguration originalCrystalConfiguration;
    private CrystalConfiguration crystalConfiguration;
    private int saveIntervalInSeconds = MinimumSaveIntervalInSeconds;
    private int timeForFullSave; // The time (in seconds) from which the background task saves the crystal with all storage points in memory. Earlier, it only saves the storage points in its save queue.

    public CrystalControl CrystalControl { get; }

    public CrystalConfiguration OriginalCrystalConfiguration => this.originalCrystalConfiguration;

    public CrystalConfiguration CrystalConfiguration => this.crystalConfiguration;

    public Type DataType => typeof(TData);

    object ICrystal.Data => ((ICrystal<TData>)this).Data!;

    public TData Data
    {
        get
        {
            if (this.data is { } v)
            {
                return v;
            }

            using var loadScope = this.loadSemaphore.EnterScope();
            using (this.semaphore.EnterScope())
            {
                if (this.State == CrystalState.Initial)
                {// Initial
                    var result = this.PrepareAndLoadInternal(false).ConfigureAwait(false).GetAwaiter().GetResult();
                    if (result.IsFailure())
                    {
                        throw new IOException($"Failed to load {typeof(TData).FullName}: {result}.");
                    }
                }
                else if (this.State == CrystalState.Deleted)
                {// Deleted
                    TinyhandSerializer.ReconstructObject<TData>(ref this.data);
                    this.SetupData();
                    return this.data; // Keep the state as Deleted and temporarily return a valid value.
                }

                return this.data!; // The state is Prepared.
            }
        }
    }

    public CrystalState State { get; private set; }

    public DateTime LastSavedTime { get; private set; }

    public IStorage Storage
    {
        get
        {
            if (this.storage is { } v)
            {
                return v;
            }

            using (this.semaphore.EnterScope())
            {
                return this.storage ?? this.ResolveAndPrepareStorage();
            }
        }
    }

    public IJournal? Journal => this.CrystalControl.Journal;

    Waypoint ICrystalInternal.Waypoint => this.waypoint;

    public ulong LeadingJournalPosition
    {
        get => this.leadingJournalPosition;
        set => this.leadingJournalPosition = Arc.BaseHelper.CircularMax(this.leadingJournalPosition, value);
    }

    public ulong RequiredJournalPosition => this.ReplayResult.IsSuccess() ? Volatile.Read(ref this.requiredJournalPosition) : 0; // CrystalControl keeps the records of incomplete replays.

    public bool IsOutdated => this.isOutdated && !this.isStoredData;

    public bool IsReleaseSuspended => this.isReleaseSuspended;

    public override async Task<bool> WaitForFirstSnapshot()
        => this.initialSaveTask is not { } task || await task.ConfigureAwait(false) == CrystalResult.Success;

    bool ICrystalInternal.IsMetadata => IsMetadata;

    IStructuralRoot? IStructuralObject.StructuralRoot { get; set; }

    IStructuralObject? IStructuralObject.StructuralParent { get; set; } = null;

    int IStructuralObject.StructuralKey { get; set; } = -1;

    async Task<bool> IStructuralObject.StoreData(StoreMode storeMode)
    {
        return await ((IPersistable)this).StoreData(storeMode, default).ConfigureAwait(false) == CrystalResult.Success;
    }

    #endregion

    public CrystalObject(CrystalControl crystalControl)
    {
        this.CrystalControl = crystalControl;
        this.originalCrystalConfiguration = CrystalConfiguration.Default;
        this.crystalConfiguration = CrystalConfiguration.Default;
        ((IStructuralObject)this).StructuralRoot = this;
    }

    #region ICrystal

    void ICrystal.Configure(CrystalConfiguration configuration)
    {
        using var storeScope = this.storeSemaphore.EnterScope();
        using var loadScope = this.loadSemaphore.EnterScope();
        using (this.semaphore.EnterScope())
        {// A crystal registered as a singleton stays a singleton (e.g. configurations loaded from a file do not have the flag).
            this.originalCrystalConfiguration = this.originalCrystalConfiguration.IsSingleton && !configuration.IsSingleton
                ? configuration with { IsSingleton = true, }
                : configuration;
            this.State = CrystalState.Initial; // Set first, since the save of a deleted crystal is not scheduled.
            this.AddToList();
            this.PrepareCrystalConfiguration();
            this.requiresSave = this.data is not null || this.loadedData is not null;
            this.leadingJournalPosition = 0; // The position belongs to the previous file.
            this.isOutdated = false;
            this.crystalFiler = null;
            this.storage = null;
        }
    }

    void ICrystal.ConfigureFile(FileConfiguration configuration)
    {
        using var storeScope = this.storeSemaphore.EnterScope();
        using var loadScope = this.loadSemaphore.EnterScope();
        using (this.semaphore.EnterScope())
        {
            this.originalCrystalConfiguration = this.originalCrystalConfiguration with { FileConfiguration = configuration, };
            this.State = CrystalState.Initial;
            this.AddToList();
            this.PrepareCrystalConfiguration();
            this.requiresSave = this.data is not null || this.loadedData is not null;
            this.leadingJournalPosition = 0; // The position belongs to the previous file.
            this.isOutdated = false;
            this.crystalFiler = null;
        }
    }

    void ICrystal.ConfigureStorage(StorageConfiguration configuration)
    {
        using var storeScope = this.storeSemaphore.EnterScope();
        using var loadScope = this.loadSemaphore.EnterScope();
        using (this.semaphore.EnterScope())
        {
            this.originalCrystalConfiguration = this.originalCrystalConfiguration with { StorageConfiguration = configuration, };
            this.State = CrystalState.Initial;
            this.AddToList();
            this.PrepareCrystalConfiguration();
            this.storage = null;
        }
    }

    async Task<CrystalResult> ICrystal.PrepareAndLoad(bool useQuery)
    {
        using var loadScope = await this.loadSemaphore.EnterScopeAsync().ConfigureAwait(false);
        using (await this.semaphore.EnterScopeAsync().ConfigureAwait(false))
        {
            if (this.State == CrystalState.Prepared)
            {// Prepared
                return CrystalResult.Success;
            }
            else if (this.State == CrystalState.Deleted)
            {// Deleted
                return CrystalResult.Deleted;
            }

            return await this.PrepareAndLoadInternal(useQuery).ConfigureAwait(false);
        }
    }

    async Task<CrystalResult> ICrystal.Delete()
    {
        using var storeScope = await this.storeSemaphore.EnterScopeAsync().ConfigureAwait(false);
        using var loadScope = await this.loadSemaphore.EnterScopeAsync().ConfigureAwait(false);
        using (this.semaphore.EnterScope())
        {
            if (this.State == CrystalState.Initial)
            {// Initial
                var prepareResult = await this.PrepareAndLoadInternal(false).ConfigureAwait(false);
                if (prepareResult.IsFailure())
                {
                    return prepareResult;
                }
            }
            else if (this.State == CrystalState.Deleted)
            {// Deleted
                return CrystalResult.Success;
            }

            // Delete file
            var deleteResult = await this.DeleteSnapshots().ConfigureAwait(false);
            if (deleteResult.IsFailure())
            {
                return deleteResult;
            }

            // Delete storage
            if (this.CrystalConfiguration.StorageConfiguration != EmptyStorageConfiguration.Default)
            {// StorageMap uses Storage internally, and this prevents infinite recursive calls caused by it.
                this.isDeleting = true;
                deleteResult = CrystalResult.NotStarted;
                try
                {
                    deleteResult = this.storage is SimpleStorage simpleStorage && this.data is { } data && this.CrystalControl.IsStorageUsed(simpleStorage)
                        ? await simpleStorage.DeleteStorage(SnapshotScope.GetStorageObjects(data)).ConfigureAwait(false)
                        : await this.storage!.DeleteStorageAsync().ConfigureAwait(false);
                }
                finally
                {
                    this.isDeleting = deleteResult.IsSuccess();
                }

                if (deleteResult.IsFailure())
                {
                    return deleteResult;
                }
            }

            this.State = CrystalState.Deleted; // The following changes are not recorded.
            this.isDeleting = false; // The crystal can be configured again, and use the storage.

            // Journal/Waypoint
            await this.CrystalControl.DiscardRecords(this.waypoint.Plane).ConfigureAwait(false);
            this.waypoint = default;
            this.SetRequiredJournalPosition(default, 0);

            // Clear
            if (!this.originalCrystalConfiguration.IsSingleton)
            {// The deserialization does not change members that are null by default. Their values would be saved if the crystal is configured again.
                this.data = default;
            }

            this.isReleaseSuspended = false;
            TinyhandSerializer.DeserializeObject(TinyhandSerializer.SerializeObject(TinyhandSerializer.ReconstructObject<TData>()), ref this.data);
            this.SetupData();
            // this.obj = default;
            // TinyhandSerializer.ReconstructObject<TData>(ref this.obj);
        }

        if (!this.IsRegistered)
        {// Remove from Goshujin only if not registered in the Unit builder
            using (this.Goshujin!.LockObject.EnterScope())
            {
                this.Goshujin!.PlaneChain.Remove(this);
                this.Goshujin!.TimeForDataSavingChain.Remove(this);
                this.Goshujin!.ListChain.Remove(this);
                // this.Goshujin = default; // Leave as is, since changing the Goshujin instance may cause inconsistencies.
            }
        }

        return CrystalResult.Success;
    }

    #endregion

    #region ICrystalInternal

    void ICrystalInternal.SetStorage(IStorage storage)
    {
        using (this.semaphore.EnterScope())
        {
            this.storage = storage;
        }
    }

    bool ICrystalInternal.UsesStorage(IStorage storage)
        => !IsMetadata && !this.isDeleting && this.State != CrystalState.Deleted && Volatile.Read(ref this.storage) == storage;

    bool ICrystalInternal.IsData(object data)
        => this.data == data && !this.isDeleting && this.State != CrystalState.Deleted;

    async Task<CrystalResult> ICrystalInternal.DeleteSnapshots()
    {
        using var storeScope = await this.storeSemaphore.EnterScopeAsync().ConfigureAwait(false);
        var result = await this.DeleteSnapshots().ConfigureAwait(false);
        if (result.IsSuccess() && this.data is { } data && this.TrySerialize(data, out var rentMemory, out _))
        {// The deleted directory is not created again as long as the data does not change.
            using (this.semaphore.EnterScope())
            {
                this.waypoint = new(this.waypoint.JournalPosition, FarmHash.Hash64(rentMemory.Span), this.waypoint.Plane);
                this.requiresSave = false;
            }

            rentMemory.Return();
        }

        return result;
    }

    void ICrystalInternal.RequireJournal(ulong journalPosition)
    {
        var position = Volatile.Read(ref this.requiredJournalPosition);
        if (journalPosition.CircularCompareTo(position) < 0)
        {// If the position has been changed in the meantime, the data has been saved.
            Interlocked.CompareExchange(ref this.requiredJournalPosition, journalPosition, position);
        }
    }

    void ICrystalInternal.RequestSave(bool isRequired)
    {
        if (isRequired)
        {
            this.requiresSave = true;
        }

        this.SetTimeForDataSaving(0);
    }

    void ICrystalInternal.CancelRelease()
    {
        if (!this.storeSemaphore.TryEnter())
        {// The crystal is being saved by another thread, which can also release it.
            this.CrystalControl.AddToReleaseQueue(this);
            return;
        }

        try
        {
            var semaphore = this.data as IRepeatableReadSemaphore;
            this.SuspendRelease(this.isReleaseSuspended || semaphore?.State == GoshujinState.Releasing ? semaphore : default);
        }
        finally
        {
            this.storeSemaphore.Exit();
        }
    }

    async Task ICrystalInternal.SuspendLoading()
    {
        if (IsMetadata)
        {// The storage uses its metadata directly.
            return;
        }

        using var loadScope = await this.loadSemaphore.EnterScopeAsync().ConfigureAwait(false);
        using (await this.semaphore.EnterScopeAsync().ConfigureAwait(false))
        {
            if (this.State == CrystalState.Prepared && this.data is not null &&
                (this.ReplayResult.IsFailure() || this.storage is SimpleStorage { IsReplayed: false, }))
            {
                this.loadedData = this.data;
                this.data = null;
                this.State = CrystalState.Initial;
            }
        }
    }

    bool ICrystalInternal.HasUnsavedChanges()
    {
        if (this.data is not { } data || this.RequiredJournalPosition == 0)
        {// The data is not in memory, or its changes are not recorded.
            return false;
        }

        if (!this.TrySerialize(data, out var rentMemory, out _))
        {
            return true;
        }

        var hash = FarmHash.Hash64(rentMemory.Span);
        rentMemory.Return();
        return hash != this.waypoint.Hash;
    }

    #endregion

    #region IPersistable

    async Task<CrystalResult> IPersistable.StoreData(StoreMode storeMode, CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled && StoreContext.Current is null)
        {// Pass the token to the storage points in the data.
            StoreContext.Current = new() { CancellationToken = cancellationToken, };
        }

        if (!await this.TryEnterStoreLock(cancellationToken).ConfigureAwait(false))
        {
            return CrystalResult.NotStarted;
        }

        using var storeScope = new StoreLockScope(this);
        cancellationToken.ThrowIfCancellationRequested();
        if (this.State == CrystalState.Deleted)
        {// Deleted (it must not return to the save queue)
            return CrystalResult.Deleted;
        }
        else if (this.originalCrystalConfiguration.IsSingleton && !this.CrystalControl.StorageControl.IsDisposed)
        {// The DI container keeps the object, so it is only released by StoreAndRip(). Otherwise, the next load would overwrite its changes, and its collections would stay closed.
            storeMode = StoreMode.StoreOnly;
        }

        var initialSaveSucceeded = this.initialSaveTask is null ||
            await this.initialSaveTask.ConfigureAwait(false) == CrystalResult.Success;
        // this.TryGetLogger(LogLevel.Debug)?.Log("Store called");
        int previousTime;
        var nextFullSave = this.CrystalControl.SystemTimeInSeconds + this.saveIntervalInSeconds;
        if (storeMode == StoreMode.StoreOnly && StoreContext.Current?.FullSaveContext is { } fullSaveContext)
        {// Save queue
            if (this.CrystalControl.SystemTimeInSeconds < this.timeForFullSave)
            {
                nextFullSave = this.timeForFullSave;
            }
            else
            {
                StoreContext.Current = fullSaveContext;
            }
        }

        using (this.Goshujin!.LockObject.EnterScope())
        {// Set the next save time for periodic data saving.
            previousTime = this.TimeForDataSaving;
            this.TimeForDataSavingValue = nextFullSave;
        }

        if (this.CrystalConfiguration.IsVolatile)
        {// Volatile
            if (storeMode != StoreMode.StoreOnly)
            {// Release
                using (this.semaphore.EnterScope())
                {
                    this.data = null;
                    this.isReleaseSuspended = false; // True if a release was suspended before the crystal was configured as volatile.
                    this.State = CrystalState.Initial;
                }
            }

            return CrystalResult.Success;
        }

        var obj = Volatile.Read(ref this.data);
        var filer = Volatile.Read(ref this.crystalFiler);

        if (this.State == CrystalState.Initial)
        {// Initial
            return CrystalResult.NotPrepared;
        }
        else if (obj == null || filer == null)
        {
            return CrystalResult.NotPrepared;
        }
        else if (this.ReplayResult.IsFailure())
        {// The changes that are not included in the data would be lost, since the journal is applied from the position of the latest snapshot.
            return CrystalResult.NotPrepared;
        }

        var semaphore = storeMode == StoreMode.StoreOnly ? null : obj as IRepeatableReadSemaphore;
        if (semaphore is not null)
        {
            if (storeMode == StoreMode.TryRelease)
            {
                semaphore.LockAndTryRelease(out var state);
                if (state == GoshujinState.Releasing)
                {// Unload (Success)
                    if (semaphore.AcquisitionCount > 0)
                    {// Cannot unload because a WriterClass is still present.
                        RequestNextSave(previousTime);
                        if (!IsRetried(CrystalResult.DataIsLocked))
                        {
                            this.SuspendRelease(semaphore);
                        }

                        return CrystalResult.DataIsLocked;
                    }
                }
                else if (!this.isReleaseSuspended)
                {// Obsolete (not closed by the previous attempt)
                    return CrystalResult.DataIsObsolete;
                }
            }
            else if (storeMode == StoreMode.ForceRelease)
            {
                semaphore.LockAndSetReleasing();
            }
        }

        var result = CrystalResult.NotStarted;
        try
        {
            result = storeMode == StoreMode.StoreOnly
                ? await StoreAndUpdateWaypoint(obj, filer, storeMode, initialSaveSucceeded, cancellationToken).ConfigureAwait(false)
                : await StoreAndRelease(obj, filer, storeMode, initialSaveSucceeded, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (result.IsFailure())
            {// The changes are not saved yet, so do not wait until the end of the save interval.
                RequestNextSave(previousTime);
            }
            else
            {
                this.timeForFullSave = nextFullSave;
                if (storeMode != StoreMode.StoreOnly)
                {// The time is still UnchangedTime, unless other threads have loaded and changed the data again.
                    this.SetTimeForDataSaving(this.saveIntervalInSeconds);
                }
            }

            if (storeMode != StoreMode.StoreOnly && result.IsFailure() && !IsRetried(result))
            {// The data stays in memory, so that it can be modified and stored again.
                this.SuspendRelease(semaphore);
            }
        }

        void RequestNextSave(int previousTime) // The local functions have parameters instead of captured variables, which would be allocated by each call of StoreData().
        {
            this.SetTimeForDataSaving(Math.Max(this.CrystalControl.DefaultSaveDelaySeconds, 1)); // Without a delay, ProcessSaveQueue() would repeat the attempt at once.
            if (previousTime != 0)
            {// Repeated attempts to release the data must not postpone the save.
                using (this.Goshujin!.LockObject.EnterScope())
                {
                    if (previousTime < this.TimeForDataSaving)
                    {
                        this.TimeForDataSavingValue = previousTime;
                    }
                }
            }
        }

        static bool IsRetried(CrystalResult result)
            => result == CrystalResult.DataIsLocked && StoreContext.Current is { IncludesStorageObjects: true, }; // By CrystalControl.StoreAll(), which calls CancelRelease() after a cancellation. The collections stay closed in the meantime, so that the writers finish.

        async Task<CrystalResult> StoreAndRelease(TData obj, CrystalFiler filer, StoreMode storeMode, bool initialSaveSucceeded, CancellationToken cancellationToken)
        {
            // The data is saved before its collections are closed, so that they still accept writers if the save fails, or a storage point in the data is locked.
            StoreContext.SetReleaseMode(storeMode);
            var structuralObject = obj as IStructuralObject;
            if (this.isReleaseSuspended && !await structuralObject!.StoreData(storeMode).ConfigureAwait(false))
            {// A collection still has a writer, so it is not necessary to serialize the data.
                return CrystalResult.DataIsLocked;
            }

            for (var i = 1; true; i++)
            {
                if (this.isReleaseSuspended)
                {// The release must be completed as soon as possible: the storage points are only saved, and a locked point is saved later.
                    StoreContext.Current = StoreContext.Background;
                }

                var storeResult = await StoreAndUpdateWaypoint(obj, filer, storeMode, initialSaveSucceeded, cancellationToken).ConfigureAwait(false);
                if (storeResult.IsFailure())
                {
                    return storeResult;
                }

                if (structuralObject is not null &&
                    (this.isReleaseSuspended || storeMode == StoreMode.ForceRelease || this.TimeForDataSaving == UnchangedTime || IsRetried(CrystalResult.DataIsLocked)))
                {// The collections must not be changed after the data has been saved. A member collection cannot be opened again, so they are only closed if the data has not changed, or if the caller repeats the attempt until the data is released.
                    this.isReleaseSuspended = true;
                    StoreContext.SetReleaseMode(storeMode);
                    if (!await structuralObject.StoreData(storeMode).ConfigureAwait(false))
                    {// A collection has a writer, or a storage point without its own file is locked.
                        return CrystalResult.DataIsLocked;
                    }
                }

                using (this.semaphore.EnterScope())
                {
                    if (this.TryUnload(obj, storeMode == StoreMode.ForceRelease && i >= MaxReleaseAttempts))
                    {
                        this.isReleaseSuspended = false;
                        return CrystalResult.Success;
                    }
                }

                if (i >= MaxReleaseAttempts)
                {// The data is changed all the time.
                    return CrystalResult.DataIsLocked;
                }
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<CrystalResult> StoreAndUpdateWaypoint(TData obj, CrystalFiler filer, StoreMode storeMode, bool initialSaveSucceeded, CancellationToken cancellationToken)
        {
            // Serialize
            var currentWaypoint = this.waypoint;
            var storageMap = obj as StorageMap;
            var migration = IsMetadata
                ? (storageMap is { Journal: null, } ? storageMap.Migration : default)
                : this.storage?.StorageMap.Migration;
            var numberOfFailures = migration?.NumberOfFailures ?? 0;
            var newWaypoint = currentWaypoint;
            var latestWaypoint = filer.GetLatestWaypoint();
            if (latestWaypoint.JournalPosition.CircularCompareTo(currentWaypoint.JournalPosition) > 0)
            {// The new snapshot must follow the ones of failed saves, and the ones that could not be read.
                newWaypoint = new(latestWaypoint.JournalPosition, currentWaypoint.Hash, currentWaypoint.Plane);
            }

            BytePool.RentedMemory rentMemory;
            ulong startingPosition;
            bool isIdentical;
            while (true)
            {
                if (storeMode != StoreMode.StoreOnly)
                {// Detect the changes made from now on, without additional work for each change.
                    using (this.Goshujin!.LockObject.EnterScope())
                    {
                        this.TimeForDataSavingValue = UnchangedTime;
                    }

                    Interlocked.MemoryBarrier(); // A change is either included in the serialized data, or changes the time.
                }

                if (!this.TrySerialize(obj, out rentMemory, out startingPosition))
                {
                    return CrystalResult.SerializationFailed;
                }

                // Get hash
                var hash = FarmHash.Hash64(rentMemory.Span);
                isIdentical = !this.requiresSave && initialSaveSucceeded && hash == currentWaypoint.Hash &&
                    Volatile.Read(ref this.gapPosition).CircularCompareTo(currentWaypoint.JournalPosition) <= 0;
                if (isIdentical || this.CrystalControl.TryUpdateWaypoint(this, ref newWaypoint, startingPosition, hash))
                {
                    break;
                }

                rentMemory.Return(); // The journal has advanced since the data was serialized.
            }

            using var rentMemoryScope = rentMemory;

            if (obj is IStructuralObject structuralObject)
            {// Since data may be released by StoreData(), this should be invoked only after serialization.
                if (await structuralObject.StoreData(StoreMode.StoreOnly).ConfigureAwait(false) == false)
                {
                    return CrystalResult.DataIsLocked;
                }
            }

            /*if (this.storage is { } storage && storage is not EmptyStorage)
            {// Because multiple Crystals may share a single Storage, saving the Storage is handled separately.
                await storage.SaveStorage(this).ConfigureAwait(false);
            }*/

            if (isIdentical)
            {// Identical data
                goto Exit;
            }

            if (migration is not null)
            {// The previous snapshot can be the only copy of data that has been moved to the storage. Without a journal, a map with files that have not been written yet cannot be corrected after a crash.
                var migrationResult = storageMap is null
                    ? await migration.Save(numberOfFailures, cancellationToken).ConfigureAwait(false)
                    : await migration.WaitForFiles(numberOfFailures, cancellationToken).ConfigureAwait(false);
                if (migrationResult.IsFailure())
                {
                    return migrationResult;
                }
            }

            if (this.storage is { } storage)
            {
                await storage.StorageMap.SaveJournal(IsMetadata, cancellationToken).ConfigureAwait(false);
            }

            // this.CrystalControl.UnitLogger.GetLogger<TData>().GetWriter(LogLevel.Debug)?.Write("Saved");
            var saveResult = await filer.Save(rentMemory.ReadOnly, newWaypoint).ConfigureAwait(false);
            if (saveResult != CrystalResult.Success)
            {// Write error
                this.requiresSave = true; // A location may contain the new snapshot, or an incomplete file, which must be replaced even if the data returns to the last saved state.
                return saveResult;
            }

            this.CrystalControl.CrystalSupplement.ReportStored<TData>(this.CrystalConfiguration.FileConfiguration, newWaypoint.JournalPosition);
            this.initialSaveTask = null;
            this.requiresSave = false;
            using (this.semaphore.EnterScope())
            {// Update waypoint and plane position.
                this.waypoint = newWaypoint;
                this.isOutdated = false;
                this.LeadingJournalPosition =
                this.CrystalControl.CrystalSupplement.SetLeadingJournalPosition(ref newWaypoint, startingPosition);
                this.SetRequiredJournalPosition(this.data, startingPosition);
            }

            // this.SetTimeForDataSaving(this.CrystalConfiguration.SaveInterval);
            this.LastSavedTime = DateTime.UtcNow;
            storageMap?.Storage.EndStoringMap();

            await filer.DeleteAfter(newWaypoint, newWaypoint.JournalPosition).ConfigureAwait(false); // Snapshots that could not be read must not be loaded instead of the latest one.
            await filer.LimitNumberOfFiles().ConfigureAwait(false);
            return CrystalResult.Success;

Exit:
            if (!this.CrystalConfiguration.HasHistoryFiles || filer.GetLatestWaypoint().IsValid)
            {// Otherwise, the snapshots of an unused storage have been deleted, and the next start must not regard them as lost.
                this.CrystalControl.CrystalSupplement.ReportStored<TData>(this.CrystalConfiguration.FileConfiguration, currentWaypoint.JournalPosition);
            }

            using (this.semaphore.EnterScope())
            {
                this.isOutdated = false;
                this.LeadingJournalPosition = this.CrystalControl.CrystalSupplement.SetLeadingJournalPosition(ref currentWaypoint, startingPosition);
                this.SetRequiredJournalPosition(this.data, startingPosition);
            }

            // this.SetTimeForDataSaving(this.CrystalConfiguration.SaveInterval);
            this.LastSavedTime = DateTime.UtcNow;
            storageMap?.Storage.EndStoringMap();
            await filer.DeletePreviousFiles().ConfigureAwait(false);

            return CrystalResult.Success;
        }
    }

    async Task<bool> IPersistable.TestJournal()
    {
        if (this.CrystalControl.Journal is not CrystalData.Journal.SimpleJournal journal)
        {// No journaling
            return true;
        }

        var testResult = true;
        TData? previousObject = default;
        using (this.semaphore.EnterScope())
        {
            if (this.crystalFiler is null ||
                this.crystalFiler.Main is not { } main)
            {
                return testResult;
            }

            var waypoints = main.GetWaypoints();
            if (waypoints.Length <= 1)
            {// The number of waypoints is 1 or less.
                return testResult;
            }

            var logger = this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>();
            for (var i = 0; i < waypoints.Length; i++)
            {// waypoint[i] -> waypoint[i + 1]
                var base32 = waypoints[i].ToBase32();

                // Load
                var result = await main.LoadWaypoint(waypoints[i]).ConfigureAwait(false);
                if (result.IsFailure)
                {// Loading error
                    logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.TestJournal.LoadingFailure, base32);
                    testResult = false;
                    break;
                }

                TData? currentObject;
                SaveFormat currentFormat;
                try
                {
                    // Deserialize
                    (currentObject, currentFormat) = SerializeHelper.TryDeserialize<TData>(result.Data.Span, this.CrystalConfiguration.SaveFormat, true, default);
                    if (currentObject is null)
                    {// Deserialization error
                        logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.TestJournal.DeserializationFailure, base32);
                        testResult = false;
                        break;
                    }

                    if (currentObject is StorageMap storageMap)
                    {// For StorageMap, initialization is performed (to obtain storage.NumberOfHistoryFiles).
                        var storage = this.storage ?? this.ResolveAndPrepareStorage(); // Not this.Storage: it would re-enter the non-reentrant semaphore.
                        storageMap.Enable(new StorageControl(), default!, storage); // A private StorageControl: the objects replayed by the test must not be stored or released with the live objects.
                    }

                    if (currentObject is IStructuralObject structuralObject)
                    {
                        structuralObject.SetupStructure(this);
                    }

                    if (previousObject is not null)
                    {// Compare the previous data
                        bool compare;
                        using var replayScope = ReplayScope.Enter(); // The restored objects belong to this crystal, but must not change its storage.

                        if (currentObject is IEquatableObject equatableObject)
                        {// Compare using IEquatableObject
                            compare = equatableObject.ObjectEquals(previousObject);
                        }
                        else
                        {// Compare by serializing
                            if (currentFormat == SaveFormat.Binary)
                            {// Previous (previousObject), Current (currentObject/result.Data.Span): Binary
                                compare = result.Data.Span.SequenceEqual(TinyhandSerializer.Serialize(previousObject));
                            }
                            else
                            {// Previous (previousObject), Current (currentObject/result.Data.Span): Utf8
                                compare = result.Data.Span.SequenceEqual(TinyhandSerializer.SerializeToUtf8(previousObject));
                            }
                        }

                        if (compare)
                        {// Success
                            logger.GetWriter(LogLevel.Information)?.Write(CrystalDataHashed.TestJournal.Success, base32);
                        }
                        else
                        {// Failure
                            logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.TestJournal.Failure, base32);
                            testResult = false;

                            /*if (currentObject is StorageMap currentMap &&
                                previousObject is StorageMap previousMap)
                            {
                                var sb = previousMap.Dump();
                                var sb2 = currentMap.Dump();
                            }*/
                        }
                    }
                }
                finally
                {
                    result.Return();
                }

                if (currentObject is not IStructuralObject journalObject)
                {
                    break;
                }
                else if (i == waypoints.Length - 1)
                {
                    break;
                }
                else if (journal.IsDeleted(waypoints[i].JournalPosition))
                {// The records have been deleted because of the capacity, so the next snapshot cannot be compared.
                    previousObject = default;
                    continue;
                }

                // Read journal [waypoints[i].JournalPosition, waypoints[i + 1].JournalPosition)
                var length = (int)(waypoints[i + 1].JournalPosition - waypoints[i].JournalPosition);
                var memoryOwner = BytePool.Default.Rent(length).AsMemory(0, length);
                try
                {
                    var journalResult = await journal.ReadJournalAsync(waypoints[i].JournalPosition, waypoints[i + 1].JournalPosition, memoryOwner.Memory).ConfigureAwait(false);
                    if (!journalResult)
                    {// Journal error
                        testResult = false;
                        break;
                    }

                    if (!this.ReadJournal(journalObject, memoryOwner.Memory, waypoints[i].Plane, out var gapPosition))
                    {
                        testResult = false;
                        break;
                    }

                    previousObject = gapPosition == 0 ? currentObject : default; // If a change was too large for the journal, the next snapshot cannot be compared.
                }
                finally
                {
                    memoryOwner.Return();
                }
            }

            if (typeof(TData) == typeof(StorageMap) &&
                previousObject is StorageMap map)
            {// Test storage objects
                map.CrystalObject = this;
                if (!await map.TestJournal(journal, logger).ConfigureAwait(false))
                {
                    testResult = false;
                }
            }
        }

        return testResult;
    }

    #endregion

    #region Structural

    bool IStructuralRoot.TryGetJournalWriter(JournalType journalType, out TinyhandWriter writer)
    {
        if (this.CrystalControl.Journal is { } journal &&
            this.CrystalConfiguration is { HasHistoryFiles: true, IsVolatile: false, } &&
            this.State != CrystalState.Deleted &&
            !ReplayScope.IsActive &&
            this.waypoint.Plane is var plane && plane != 0)
        {// Records are replayed on the snapshot identified by its waypoint, so they are useless without history files, and after the crystal has been deleted. The changes made by a replay are already recorded.
            journal.GetWriter(journalType, out writer);

            writer.WriteLocatorRecord();
            writer.Write(plane);
            return true;
        }
        else
        {
            this.SetTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
            writer = default;
            return false;
        }
    }

    ulong IStructuralRoot.AddJournalAndDispose(ref TinyhandWriter writer)
    {
        if (this.CrystalControl.Journal is { } journal)
        {
            var position = journal.Add(ref writer);
            if (position == 0 && ((IStructuralRoot)this).TryGetJournalWriter(JournalType.Record, out writer))
            {// The change is too large. A snapshot is saved as soon as possible, since later changes cannot be restored without it.
                JournalGap.Write(ref writer);
                position = journal.Add(ref writer);
                Volatile.Write(ref this.gapPosition, position);
                this.SetTimeForDataSaving(1);
            }
            else if (!IsMetadata)
            {// Some changes are only recorded (e.g. records of a collection), and do not call AddToSaveQueue(). The lock of the journal is also a memory barrier.
                this.UpdateTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
            }

            return position;
        }
        else
        {
            return 0;
        }
    }

    void IStructuralRoot.AddToSaveQueue(int delaySeconds)
    {
        if (delaySeconds == 0)
        {
            delaySeconds = this.CrystalControl.DefaultSaveDelaySeconds;
        }

        this.SetTimeForDataSaving(delaySeconds);
    }

    private void SetTimeForDataSaving(int secondsUntilSave)
    {
        Interlocked.MemoryBarrier(); // The change must be visible to the thread that saves the data before the time is checked.
        this.UpdateTimeForDataSaving(secondsUntilSave);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateTimeForDataSaving(int secondsUntilSave)
    {
        var timeForDataSaving = this.CrystalControl.SystemTimeInSeconds + secondsUntilSave;
        if (this.TimeForDataSaving == 0 || timeForDataSaving < this.TimeForDataSaving)
        {
            using (this.Goshujin!.LockObject.EnterScope())
            {
                if (this.State != CrystalState.Deleted &&
                    (this.TimeForDataSaving == 0 || timeForDataSaving < this.TimeForDataSaving))
                {// The background task would keep a deleted crystal forever.
                    this.TimeForDataSavingValue = timeForDataSaving;
                }
            }
        }
    }

    /// <summary>
    /// Keeps the data that could not be released. If the data is a <c>RepeatableRead</c> collection, it accepts writers again.<br/>
    /// Collections that are members of the data may have been closed, and cannot be opened again. In this case, the background task completes the release, so that the data is loaded again.
    /// </summary>
    /// <param name="semaphore">The data, or <see langword="null"/> if it is not a <c>RepeatableRead</c> collection.</param>
    private void SuspendRelease(IRepeatableReadSemaphore? semaphore)
    {// Lock:storeSemaphore
        if (semaphore is not null)
        {// Releasing, or Obsolete if the data could not be saved after its collections were closed.
            using (semaphore.LockObject.EnterScope())
            {
                semaphore.State = GoshujinState.Valid;
            }
        }

        if (this.isReleaseSuspended)
        {
            this.CrystalControl.AddToReleaseQueue(this);
        }
    }

    private bool ReadJournal(IStructuralObject journalObject, ReadOnlyMemory<byte> data, uint currentPlane, out ulong gapPosition)
    {
        gapPosition = 0;
        using var replayScope = ReplayScope.Enter();
        var reader = new TinyhandReader(data.Span);
        var success = true;

        while (reader.Consumed < data.Length)
        {
            if (!reader.TryReadJournalHeader(out var length, out var journalType))
            {
                return false;
            }

            if (length > reader.Remaining)
            {
                return false;
            }

            var recordReader = reader.CreateSubReader(reader.ReadRaw(length));
            try
            {
                if (journalType == JournalType.Record)
                {
                    recordReader.ReadLocatorRecord();
                    var plane = recordReader.ReadUInt32();

                    if (plane == currentPlane)
                    {
                        if (JournalGap.Skip(ref recordReader, JournalGap.LostRecords, ref gapPosition))
                        {// The next snapshot cannot be compared.
                        }
                        else if (journalObject.ProcessJournalRecord(ref recordReader))
                        {// Success
                        }
                        else
                        {// Failure
                            success = false;

                            // reader = fork;
                            // journalObject.ProcessJournalRecord(ref reader);
                        }
                    }
                }
            }
            catch
            {
                success = false;
            }
        }

        return success;
    }

    private async Task<CrystalResult> PrepareAndLoadInternal(bool useQuery)
    {// this.semaphore.EnterScope()
        var result = await this.PrepareAndLoadCore(useQuery).ConfigureAwait(false);
        if (!IsMetadata)
        {
            this.CrystalControl.ReportLoadResult(this.CrystalConfiguration.FileConfiguration, result);
        }

        return result;
    }

    private async Task<CrystalResult> PrepareAndLoadCore(bool useQuery)
    {// this.semaphore.EnterScope()
        if (!this.CrystalControl.IsPrepared)
        {
            CrystalControl.ThrowNotPrepared();
        }

        CrystalResult result;
        var param = PrepareParam.New<TData>(this.CrystalControl, useQuery);

        // CrystalFiler
        if (this.crystalFiler == null)
        {
            this.crystalFiler = new(this.CrystalControl);
            result = await this.crystalFiler.PrepareAndCheck(param, this.CrystalConfiguration).ConfigureAwait(false);
            if (result.IsFailure())
            {
                this.crystalFiler = null;
                return result;
            }
        }

        // Storage
        if (this.storage == null)
        {
            var storageConfiguration = this.CrystalConfiguration.StorageConfiguration;
            this.storage = this.CrystalControl.ResolveStorage(ref storageConfiguration);
            result = await this.storage.PrepareAndCheck(param, storageConfiguration).ConfigureAwait(false);
            if (result.IsFailure())
            {
                this.storage = null;
                return result;
            }
        }

        if (!IsMetadata && this.storage is SimpleStorage simpleStorage)
        {// The metadata of the storage must be up-to-date before the data is used.
            result = await simpleStorage.ReplayMetadata().ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        // Data
        if (this.data is not null)
        {
            this.State = CrystalState.Prepared;
            return CrystalResult.Success;
        }
        else if (this.loadedData is not null)
        {// The previous attempt could not apply the journal.
            return await this.CompleteLoading(this.loadedData).ConfigureAwait(false);
        }

        TData? singletonData = default;
        if (this.originalCrystalConfiguration.IsSingleton)
        {// For singleton data, it is always treated as a singleton instance, regardless of whether or not ServiceProvider is used.
            singletonData = this.CrystalControl.ServiceProvider.GetRequiredService<TData>();
        }

        // var filer = Volatile.Read(ref this.crystalFiler);
        // var configuration = this.CrystalConfiguration;

        // !!! EXIT !!!
        this.semaphore.Exit();
        (CrystalResult Result, TData? Data, Waypoint Waypoint) loadResult;
        try
        {
            loadResult = await this.LoadAndDeserializeNotInternal(param, singletonData).ConfigureAwait(false);
        }
        finally
        {
            this.semaphore.Enter();
        }

        // !!! ENTERED !!!
        if (loadResult.Result.IsFailure())
        {
            return loadResult.Result;
        }

        // Check journal position
        if (loadResult.Data is not null && loadResult.Waypoint.IsValid && this.CrystalControl.Journal is { } journal)
        {
            if (this.CrystalControl.IsAheadOfJournal(loadResult.Waypoint))
            {// loadResult.Waypoint.JournalPosition > this.CrystalControl.SessionPosition
                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.CrystalDataQueryDefault.InconsistentJournal, this.CrystalConfiguration.FileConfiguration.Path);

                // Wayback: save the data at the current journal position before deleting the inconsistent snapshot.
                // Otherwise unchanged data is never saved again (identical hash), and only the in-memory copy remains.
                // Every snapshot ahead of the journal is deleted, since it would be sorted after the new one (and loaded or kept instead of it).
                if (loadResult.Data is StorageMap storageMap)
                {
                    storageMap.LimitJournalPosition(this.CrystalControl.SessionPosition, journal, loadResult.Waypoint.Plane);
                }
                else if (!IsMetadata && loadResult.Data is IStructuralObject && this.crystalFiler.Main?.GetWaypoints() is { Length: > 1, })
                {// Later changes must not be applied to an older snapshot, which lacks the lost ones.
                    JournalGap.Add(journal, loadResult.Waypoint.Plane, 0);
                }

                var journalPosition = journal.GetCurrentPosition();
                var waybackResult = await this.SaveWayback(loadResult.Data!, journalPosition, loadResult.Waypoint.Plane).ConfigureAwait(false);
                if (waybackResult.Result.IsFailure())
                {
                    return waybackResult.Result;
                }

                result = await this.crystalFiler.DeleteAfter(waybackResult.Waypoint, Math.Min(journalPosition, this.CrystalControl.SessionPosition + 1)).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    return result;
                }

                loadResult.Waypoint = waybackResult.Waypoint;
            }
        }

        if (loadResult.Data is { } data)
        {// Loaded
            this.waypoint = loadResult.Waypoint;
            this.LeadingJournalPosition = this.CrystalControl.CrystalSupplement.GetLeadingJournalPosition(ref this.waypoint);
            this.SetRequiredJournalPosition(data, this.GetLoadedJournalPosition());
            if (this.waypoint.IsValid)
            {// Valid waypoint
                using (this.Goshujin!.LockObject.EnterScope())
                {
                    this.PlaneValue = this.waypoint.Plane;
                }
            }
            else if (this.CrystalConfiguration.HasHistoryFiles)
            {// Invalid waypoint
                this.ResetWaypoint(data);
            }

            if (this.crystalFiler.IsIncomplete)
            {
                this.requiresSave = true;
                if (!IsMetadata)
                {// The metadata must not be saved until the journal has been applied to it.
                    this.SetTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
                }
            }

            // this.LogWaypoint("Load");
            this.SetupStructure(data);
            if (!IsMetadata && this.waypoint.IsValid)
            {// The metadata of auxiliary storage is added by SimpleStorage.
                this.CrystalControl.AddReplayTarget(this, data);
                if (!this.CrystalConfiguration.HasHistoryFiles && this.CrystalControl.RequiresReplay)
                {// The snapshot was saved before the histories were disabled. It is replaced soon, and requires the journal until then.
                    Volatile.Write(ref this.requiredJournalPosition, this.GetLoadedJournalPosition());
                    ((ICrystalInternal)this).RequestSave(true);
                }
            }

            return await this.CompleteLoading(data).ConfigureAwait(false);
        }
        else
        {// Not loaded
            await this.ReportDataLoss().ConfigureAwait(false);
            await this.CrystalControl.DiscardRecords(loadResult.Waypoint.Plane).ConfigureAwait(false); // The new data gets another plane.
            var newData = singletonData;
            TinyhandSerializer.ReconstructObject<TData>(ref newData);
            this.ResetWaypoint(newData);

            this.SetupStructure(newData);
            this.data = newData; // Other threads can access the data from now on.
            this.State = CrystalState.Prepared;
            return CrystalResult.Success;
        }
    }

    /// <summary>
    /// Applies the journal to the loaded data, and makes the data accessible.
    /// </summary>
    private async Task<CrystalResult> CompleteLoading(TData data)
    {// this.semaphore.EnterScope()
        var result = await this.CrystalControl.ReplayLoadedCrystal(this).ConfigureAwait(false);
        if (result.IsFailure())
        {// The next attempt continues the replay.
            this.loadedData = data;
            return result;
        }

        this.loadedData = null;
        this.data = data; // Other threads can access the data from now on.
        this.State = CrystalState.Prepared;
        return CrystalResult.Success;
    }

    #endregion

    private async Task<(CrystalResult Result, TData? Data, Waypoint Waypoint)> LoadAndDeserializeNotInternal(PrepareParam param, TData? singletonData)
    {
        var configuration = this.CrystalConfiguration;
        var isPreviouslyStored = this.CrystalControl.CrystalSupplement.TryGetStoredJournalPosition<TData>(configuration.FileConfiguration, out var storedJournalPosition);
        // param.RegisterConfiguration(configuration.FileConfiguration, out var newlyRegistered);

        // Load data (the hash is checked by CrystalFiler)
        var latestWaypoint = this.crystalFiler!.GetLatestWaypoint(); // The snapshots that cannot be used are deleted by LoadLatest().
        var data = await this.crystalFiler!.LoadLatest<TData>(param, configuration.SaveFormat, singletonData).ConfigureAwait(false);
        if (data.Result.IsFailure)
        {
            if (data.Result.Result.IsUnreadable() && !param.UseQuery)
            {// The existing data must not be replaced with new data without confirmation.
                return (data.Result.Result, default, default);
            }

            if ((data.Result.Result.IsUnreadable() || (isPreviouslyStored && configuration.RequiredForLoading)) &&
                await param.Query.FailedToLoad(configuration.FileConfiguration, data.Result.Result).ConfigureAwait(false) == AbortOrContinue.Abort)
            {
                return (data.Result.Result, default, default);
            }

            return (CrystalResult.Success, default, latestWaypoint); // New
        }

        this.isStoredData = isPreviouslyStored && data.Waypoint.JournalPosition.CircularCompareTo(storedJournalPosition) >= 0;
        if (data.Waypoint < latestWaypoint ||
            data.Waypoint.JournalPosition.CircularCompareTo(storedJournalPosition) < 0)
        {
            this.isOutdated = true;
        }

        var waypoint = data.Waypoint;
        var obsoletePosition = this.CrystalControl.CrystalSupplement.ObsoleteJournalPosition;
        if (waypoint.IsValid && !this.IsOutdated && this.CrystalControl.CrystalSupplement.GetLeadingJournalPosition(ref waypoint).CircularCompareTo(obsoletePosition) < 0)
        {// The earlier changes are included in this snapshot, or have been given up by a clean shutdown. They must not be applied to it later, even if the following snapshots are lost.
            this.CrystalControl.CrystalSupplement.SetLeadingJournalPosition(ref waypoint, obsoletePosition);
        }

        var deserializedData = data.Result.Data;
        var (skippedWaypoint, skippedResult) = this.crystalFiler.SkippedSnapshot; // A newer snapshot that exists, but cannot be read.
        var storageMap = deserializedData as StorageMap;
        if (this.isOutdated &&
            this.CrystalControl.Journal is { } journal &&
            data.Waypoint.IsValid &&
            (storageMap is null || !this.CrystalControl.RequiresReplay))
        {// Data loaded but not up-to-date, attempt to rebuild using the Journal (the changes in storage objects are restored only by CrystalControl.ReadJournal()).
            storageMap?.Storage = this.storage!; // To obtain storage.NumberOfHistoryFiles.
            var journalPosition = journal.GetCurrentPosition();
            var startPosition = this.CrystalControl.CrystalSupplement.GetLeadingJournalPosition(ref waypoint); // The records between the snapshot and the first change may have been deleted.
            (CrystalResult Result, object? Data, ulong GapPosition) restoreResult = (CrystalResult.NotFound, default, 0);
            if (!this.CrystalControl.IsAheadOfJournal(data.Waypoint) &&
                (skippedResult.IsSuccess() || !this.CrystalControl.IsAheadOfJournal(skippedWaypoint)) &&
                deserializedData is IStructuralObject)
            {// Otherwise, the journal has lost the records, or the changes of this type are not recorded.
                var typeIdentifier = TinyhandTypeIdentifier.GetTypeIdentifier<TData>();
                restoreResult = await journal.TryRestoreData(startPosition, skippedResult.IsSuccess() ? journalPosition : skippedWaypoint.JournalPosition, data.Result.Data, typeIdentifier, data.Waypoint.Plane).ConfigureAwait(false);
                if (skippedResult.IsFailure() && restoreResult.Result.IsSuccess())
                {// The snapshot that cannot be read is replaced later, so it must not contain other changes (e.g. of members that are not recorded in the journal).
                    var isComplete = HasHash(restoreResult.Data, skippedWaypoint.Hash);
                    restoreResult = await journal.TryRestoreData(skippedWaypoint.JournalPosition, journalPosition, restoreResult.Data, typeIdentifier, data.Waypoint.Plane).ConfigureAwait(false);
                    if (!isComplete && restoreResult.Result.IsSuccess())
                    {
                        restoreResult.Result = CrystalResult.NotFound;
                    }
                }
            }

            if (restoreResult.Result.IsUnreadable())
            {// The older data must not be used, since the latest data can be restored later.
                this.isOutdated = skippedResult.IsSuccess(); // The next attempt may load the latest snapshot.
                return (restoreResult.Result, default, default);
            }
            else if (restoreResult.Result.IsSuccess() && restoreResult.Data is TData restoredData)
            {
                this.LeadingJournalPosition = journalPosition; // To prevent double loading when ReadJournal is called later, update LeadingJournalPosition.
                deserializedData = restoredData;
                this.requiresSave |= skippedResult.IsFailure(); // The next snapshot replaces the one that cannot be read.
                if (!IsMetadata)
                {// The older snapshot and the journal are the only copy of the data, and the journal is not kept for crystals that are not loaded before a clean shutdown.
                    ((ICrystalInternal)this).RequestSave();
                }

                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Warning)?.Write(CrystalDataHashed.CrystalObject.RestoreSuccess);
            }
            else if (await IsAborted().ConfigureAwait(false))
            {
                return (skippedResult, default, default);
            }
            else
            {
                if (!IsMetadata && restoreResult.Data is TData incompleteData)
                {// The data already contains the changes before the missing one. They must not be applied again.
                    this.LeadingJournalPosition = journalPosition;
                    deserializedData = incompleteData;
                    if (restoreResult.GapPosition != 0)
                    {
                        this.CrystalControl.DiscardChanges(typeof(TData), data.Waypoint.Plane, restoreResult.GapPosition);
                    }
                }

                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.CrystalObject.RestoreFailure);
                if (IsLost() || !this.CrystalControl.IsAheadOfJournal(data.Waypoint))
                {
                    await this.ReportDataLoss().ConfigureAwait(false);
                }

                if (!IsMetadata || !this.CrystalControl.RequiresReplay)
                {// Later changes can be restored only if there is a snapshot that follows the lost records. After an unclean shutdown, the metadata is saved when CrystalControl.ReadJournal() has applied the journal.
                    ((ICrystalInternal)this).RequestSave(true);
                }
            }
        }
        else if (await IsAborted().ConfigureAwait(false))
        {// Without a journal, or if the storage map is going to be restored by CrystalControl.ReadJournal().
            return (skippedResult, default, default);
        }
        else if (this.isOutdated && this.CrystalControl.Journal is null && IsLost())
        {
            await this.ReportDataLoss().ConfigureAwait(false);
        }

        // Without history files, CrystalFiler still sets the hash of the loaded file to prevent saving the same data.
        return (CrystalResult.Success, deserializedData, data.Waypoint);

        bool IsLost() // Otherwise, the process ended while the latest snapshot was being written, and the older one is the latest data that has been saved.
            => this.crystalFiler.HasLostSnapshot || data.Waypoint.JournalPosition.CircularCompareTo(storedJournalPosition) < 0;

        static bool HasHash(object? restoredData, ulong hash)
        {// The format of the snapshot is not known.
            using var replayScope = ReplayScope.Enter(); // The data does not belong to the crystal yet.
            return restoredData is TData data &&
                (IsEqual(TinyhandSerializer.SerializeObjectToUtf8RentMemory(data), hash) || IsEqual(TinyhandSerializer.SerializeObjectToRentMemory(data), hash));
        }

        static bool IsEqual(BytePool.RentedMemory rentMemory, ulong hash)
        {
            var result = FarmHash.Hash64(rentMemory.Span) == hash;
            rentMemory.Return();
            return result;
        }

        async ValueTask<bool> IsAborted()
        {// The older data must not be used without confirmation, since the next save would replace the latest snapshot.
            if (skippedResult.IsSuccess() ||
                (param.UseQuery && await param.Query.FailedToLoad(configuration.FileConfiguration, skippedResult).ConfigureAwait(false) == AbortOrContinue.Continue))
            {
                return false;
            }

            this.isOutdated = false; // The next attempt may load the latest snapshot.
            return true;
        }
    }

    private IStorage ResolveAndPrepareStorage()
    {
        var storageConfiguration = this.CrystalConfiguration.StorageConfiguration;
        var storage = this.CrystalControl.ResolveStorage(ref storageConfiguration);
        if (storage.PrepareAndCheck(PrepareParam.NoQuery<TData>(this.CrystalControl), storageConfiguration).ConfigureAwait(false).GetAwaiter().GetResult().IsSuccess())
        {// Otherwise, the storage is prepared again at the next access or by PrepareAndLoad().
            this.storage = storage;
        }

        return storage;
    }

    /// <summary>
    /// Acquires <see cref="storeSemaphore"/> and <see cref="loadSemaphore"/>. The background task does not wait for them.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns><see langword="false"/> if the locks are not available for the background task, which tries it again in the next second.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    private async ValueTask<bool> TryEnterStoreLock(CancellationToken cancellationToken)
    {
        if (!await TryEnter(this.storeSemaphore, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var succeeded = false;
        try
        {
            succeeded = await TryEnter(this.loadSemaphore, cancellationToken).ConfigureAwait(false);
            return succeeded;
        }
        finally
        {
            if (!succeeded)
            {
                this.storeSemaphore.Exit();
            }
        }

        async ValueTask<bool> TryEnter(SemaphoreLock semaphoreLock, CancellationToken cancellationToken)
        {
            if (semaphoreLock.TryEnter())
            {
                return true;
            }
            else if (StoreContext.Current is { IsBackground: true, })
            {// The crystal is being loaded, or saved by a user, who may wait for a locked storage point.
                this.SetTimeForDataSaving(1);
                return false;
            }
            else if (!await semaphoreLock.EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return true;
        }
    }

    /// <summary>
    /// Removes the data from memory, unless it has been changed since it was serialized.
    /// </summary>
    /// <param name="data">The data in memory. <see cref="CrystalObjectBase.TimeForDataSaving"/> must have been set to <see cref="UnchangedTime"/> before it was serialized.</param>
    /// <param name="ignoresChanges">Whether to remove the data even if it has been changed.</param>
    /// <returns><see langword="false"/> if the data stays in memory, because the change must be saved first.</returns>
    private bool TryUnload(TData data, bool ignoresChanges)
    {// this.semaphore.EnterScope()
        using (this.CrystalControl.StorageControl.LowestLockObject.EnterScope())
        {// A storage point in the data gets its identifier either before the check, or not at all, see StorageControl.GetOrCreate().
            this.data = null; // A thread that gets the data from now on waits for StoreData().
            Interlocked.MemoryBarrier();
            if (!ignoresChanges && this.TimeForDataSaving != UnchangedTime)
            {
                this.data = data;
                return false;
            }
        }

        this.State = CrystalState.Initial;
        this.SetRequiredJournalPosition(default, 0);
        return true;
    }

    /// <summary>
    /// Deletes the snapshots, and the record that the data was saved. The caller must hold <see cref="storeSemaphore"/>.
    /// </summary>
    private async Task<CrystalResult> DeleteSnapshots()
    {
        if (this.initialSaveTask is not null)
        {
            await this.initialSaveTask.ConfigureAwait(false);
        }

        this.requiresSave = true; // If the data is still used (e.g. the deletion fails), it must be written again even if it has not been changed.
        var result = this.crystalFiler is { } filer ? await filer.DeleteAll().ConfigureAwait(false) : CrystalResult.Success;
        if (result.IsSuccess())
        {
            this.CrystalControl.CrystalSupplement.RemoveStored<TData>(this.CrystalConfiguration.FileConfiguration);
        }

        return result;
    }

    /// <summary>
    /// Creates a waypoint for data that has been created, or has been saved without histories, and saves the data immediately. It must not be accessible to other threads yet.
    /// </summary>
    private void ResetWaypoint(TData data)
    {
        if (this.CrystalConfiguration.IsVolatile)
        {
            return;
        }

        BytePool.RentedMemory rentMemory;
        var latestWaypoint = this.crystalFiler!.GetLatestWaypoint();
        this.waypoint = new(latestWaypoint.JournalPosition, 0, 0); // Existing snapshots that could not be loaded must not be sorted after the new one.
        while (true)
        {
            if (!this.TrySerialize(data, out rentMemory, out var startingPosition))
            {
                this.waypoint = default;
                this.initialSaveTask = Task.FromResult(CrystalResult.SerializationFailed);
                return;
            }

            if (this.CrystalControl.TryUpdateWaypoint(this, ref this.waypoint, startingPosition, FarmHash.Hash64(rentMemory.Span)))
            {
                break;
            }

            rentMemory.Return(); // The journal has advanced since the data was serialized.
        }

        this.isOutdated = false;
        this.LeadingJournalPosition = this.waypoint.JournalPosition;
        this.SetRequiredJournalPosition(data, this.waypoint.JournalPosition);

        // Save immediately to fix the waypoint.
        this.initialSaveTask = SaveAndReturn(this.crystalFiler, rentMemory.ReadOnly, this.waypoint);

        static async Task<CrystalResult> SaveAndReturn(CrystalFiler crystalFiler, BytePool.RentedReadOnlyMemory memory, Waypoint waypoint)
        {
            try
            {
                return await crystalFiler.Save(memory, waypoint).ConfigureAwait(false);
            }
            finally
            {
                memory.Return();
            }
        }
    }

    /// <summary>
    /// Gets the journal position from which the records are necessary to restore the loaded data after a crash.
    /// </summary>
    private ulong GetLoadedJournalPosition()
    {
        if (this.isOutdated)
        {// The data may have been restored from the journal, but is not saved yet.
            return this.waypoint.JournalPosition;
        }
        else if (this.CrystalControl.RequiresReplay)
        {
            return this.LeadingJournalPosition;
        }
        else
        {// The previous shutdown was clean.
            return Arc.BaseHelper.CircularMax(this.LeadingJournalPosition, this.CrystalControl.CrystalSupplement.ObsoleteJournalPosition);
        }
    }

    private void SetRequiredJournalPosition(TData? data, ulong journalPosition)
    {
        if (data is not IStructuralObject ||
            this.CrystalControl.Journal is null ||
            this.CrystalConfiguration is not { HasHistoryFiles: true, IsVolatile: false, })
        {// The data is not in memory, or its changes are not recorded.
            journalPosition = 0;
        }
        else if (data is StorageMap { UnsavedPosition: not 0, } storageMap)
        {// Some storage objects were not saved when the map was saved.
            journalPosition = Arc.BaseHelper.CircularMin(journalPosition, storageMap.UnsavedPosition);
        }

        Volatile.Write(ref this.requiredJournalPosition, journalPosition);
    }

    private async Task<(CrystalResult Result, Waypoint Waypoint)> SaveWayback(TData data, ulong journalPosition, uint plane)
    {// this.semaphore.EnterScope()
        if (!this.TrySerialize(data, out var rentMemory, out _))
        {
            return (CrystalResult.SerializationFailed, default);
        }

        using var rentMemoryScope = rentMemory;
        var waypoint = new Waypoint(journalPosition, FarmHash.Hash64(rentMemory.Span), plane);
        var result = await this.crystalFiler!.Save(rentMemory.ReadOnly, waypoint).ConfigureAwait(false);
        return (result, waypoint);
    }

    private bool TrySerialize(TData data, out BytePool.RentedMemory rentMemory, out ulong startingPosition)
    {
        var storageMap = data as StorageMap;
        var lockObject = storageMap?.StorageObjectsLock; // The objects of a storage map are added and removed under the StorageControl lock.
        lockObject?.Enter();
        using var snapshotScope = SnapshotScope.Enter(); // The moved data is written before the snapshot is saved, see StoreAndUpdateWaypoint().
        try
        {
            // Starting position: later changes may or may not be included in the serialized data, and are recorded after this position.
            startingPosition = this.CrystalControl.GetJournalPosition();
            storageMap?.BeginStoring();

            if (this.CrystalConfiguration.SaveFormat == SaveFormat.Utf8)
            {// utf8
                rentMemory = TinyhandSerializer.SerializeObjectToUtf8RentMemory(data);
            }
            else
            {// binary
                rentMemory = TinyhandSerializer.SerializeObjectToRentMemory(data);
            }

            return true;
        }
        catch
        {
            rentMemory = default;
            startingPosition = 0;
            return false;
        }
        finally
        {
            lockObject?.Exit();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetupData()
        => this.SetupStructure(this.data);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetupStructure(TData? data)
    {
        if (data is IStructuralObject structuralObject)
        {
            structuralObject.SetupStructure(this);
        }
    }

    private void PrepareCrystalConfiguration()
    {
        var configuration = this.originalCrystalConfiguration;

        var saveFormat = configuration.SaveFormat;
        saveFormat = saveFormat == SaveFormat.Default ? this.CrystalControl.Options.DefaultSaveFormat : saveFormat;

        var fileConfiguration = configuration.FileConfiguration;
        var fileName = fileConfiguration.FileName;
        if (string.IsNullOrEmpty(fileName))
        {// The path is empty or ends with a separator. DirectoryName is not used since it converts '/' to '\' on Windows (S3 keys).
            var path = StorageHelper.CombineWithSlash(fileConfiguration.Path, $"{typeof(TData).Name}{saveFormat.ToExtension()}");
            fileConfiguration = fileConfiguration with { Path = path, };
        }
        else if (!fileName.Contains('.', StringComparison.Ordinal))
        {
            fileConfiguration = fileConfiguration with { Path = $"{fileConfiguration.Path}{saveFormat.ToExtension()}", };
        }

        var backupFileConfiguration = configuration.BackupFileConfiguration;
        if (backupFileConfiguration is not null)
        {
            var backupFileName = backupFileConfiguration.FileName;
            if (string.IsNullOrEmpty(backupFileName))
            {
                var path = StorageHelper.CombineWithSlash(backupFileConfiguration.Path, $"{typeof(TData).Name}{saveFormat.ToExtension()}");
                backupFileConfiguration = backupFileConfiguration with { Path = path, };
            }
            else if (!backupFileName.Contains('.', StringComparison.Ordinal))
            {
                backupFileConfiguration = backupFileConfiguration with { Path = $"{backupFileConfiguration.Path}{saveFormat.ToExtension()}", };
            }
        }

        if (this.CrystalControl.Options.DefaultBackupDirectory is { } globalBackup)
        {
            if (backupFileConfiguration is null && fileConfiguration is not EmptyFileConfiguration)
            {// Without a file, the data is only kept in memory.
                backupFileConfiguration = globalBackup.CombineFile(fileConfiguration.Path);
            }

            if (configuration.StorageConfiguration is not null &&
                configuration.StorageConfiguration.BackupDirectoryConfiguration is null)
            {
                var storageConfiguration = configuration.StorageConfiguration with { BackupDirectoryConfiguration = globalBackup.CombineDirectory(configuration.StorageConfiguration.DirectoryConfiguration), };
                configuration = configuration with { StorageConfiguration = storageConfiguration, };
            }
        }

        if (backupFileConfiguration == fileConfiguration)
        {// Invalidate the backup file because it is identical to the main file.
            backupFileConfiguration = null;
        }

        if (saveFormat != configuration.SaveFormat ||
            fileConfiguration != configuration.FileConfiguration ||
            backupFileConfiguration != configuration.BackupFileConfiguration)
        {
            configuration = configuration with
            {
                SaveFormat = saveFormat,
                FileConfiguration = fileConfiguration,
                BackupFileConfiguration = backupFileConfiguration,
            };
        }

        this.crystalConfiguration = configuration;
        this.saveIntervalInSeconds = (int)Math.Clamp(configuration.SaveInterval.TotalSeconds, MinimumSaveIntervalInSeconds, CrystalControl.MaximumDelaySeconds);
        this.timeForFullSave = this.CrystalControl.SystemTimeInSeconds + this.saveIntervalInSeconds;
        this.SetTimeForDataSaving(this.saveIntervalInSeconds);
    }

    /// <summary>
    /// Releases the locks acquired by <see cref="TryEnterStoreLock(CancellationToken)"/>.
    /// </summary>
    private readonly struct StoreLockScope(CrystalObject<TData> crystal) : IDisposable
    {
        public void Dispose()
        {
            crystal.loadSemaphore.Exit();
            crystal.storeSemaphore.Exit();
        }
    }
}
