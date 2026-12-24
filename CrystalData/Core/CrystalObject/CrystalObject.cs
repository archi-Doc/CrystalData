// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Arc;
using CrystalData.Filer;
using CrystalData.Internal;
using CrystalData.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand.IO;

namespace CrystalData;

internal sealed class CrystalObject<TData> : CrystalObjectBase, ICrystal<TData>, ICrystalInternal
    where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
{// Data + Journal/Waypoint + Filer/FileConfiguration + Storage/StorageConfiguration
    private const int MinimumSaveIntervalInSeconds = 5; // 5 seconds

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
    private TData? data;
    private TData? loadedData; // The data that is not accessible yet, because the journal could not be applied.
    private CrystalFiler? crystalFiler;
    private IStorage? storage;
    private Waypoint waypoint;
    private ulong leadingJournalPosition;
    private ulong requiredJournalPosition; // Volatile
    private bool isOutdated; // Whether a snapshot newer than the loaded one has been lost.
    private CrystalConfiguration originalCrystalConfiguration;
    private CrystalConfiguration crystalConfiguration;
    private int saveIntervalInSeconds = MinimumSaveIntervalInSeconds;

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

                if (this.data is not null)
                {
                    return this.data;
                }

                // Finally, reconstruct
                this.ResetWaypoint(true);
                this.SetupData();
                return this.data;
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

    public bool IsOutdated => this.isOutdated;

    public override async Task<bool> WaitForFirstSnapshot()
        => this.initialSaveTask is not { } task || await task.ConfigureAwait(false) == CrystalResult.Success;

    bool ICrystalInternal.IsMetadata => IsMetadata;

    IStructuralRoot? IStructuralObject.StructuralRoot { get; set; }

    IStructuralObject? IStructuralObject.StructuralParent { get; set; } = null;

    int IStructuralObject.StructuralKey { get; set; } = -1;

    async Task<bool> IStructuralObject.StoreData(StoreMode storeMode)
    {
        return await ((IPersistable)this).StoreData(storeMode, default) == CrystalResult.Success;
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
            this.PrepareCrystalConfiguration();
            this.requiresSave = this.data is not null || this.loadedData is not null;
            this.leadingJournalPosition = 0; // The position belongs to the previous file.
            this.isOutdated = false;
            this.crystalFiler = null;
            this.storage = null;
            this.State = CrystalState.Initial;
        }
    }

    void ICrystal.ConfigureFile(FileConfiguration configuration)
    {
        using var storeScope = this.storeSemaphore.EnterScope();
        using var loadScope = this.loadSemaphore.EnterScope();
        using (this.semaphore.EnterScope())
        {
            this.originalCrystalConfiguration = this.originalCrystalConfiguration with { FileConfiguration = configuration, };
            this.PrepareCrystalConfiguration();
            this.requiresSave = this.data is not null || this.loadedData is not null;
            this.leadingJournalPosition = 0; // The position belongs to the previous file.
            this.isOutdated = false;
            this.crystalFiler = null;
            this.State = CrystalState.Initial;
        }
    }

    void ICrystal.ConfigureStorage(StorageConfiguration configuration)
    {
        using var storeScope = this.storeSemaphore.EnterScope();
        using var loadScope = this.loadSemaphore.EnterScope();
        using (this.semaphore.EnterScope())
        {
            this.originalCrystalConfiguration = this.originalCrystalConfiguration with { StorageConfiguration = configuration, };
            this.PrepareCrystalConfiguration();
            this.storage = null;
            this.State = CrystalState.Initial;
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
            if (this.initialSaveTask is not null)
            {
                await this.initialSaveTask.ConfigureAwait(false);
            }

            var deleteResult = await this.crystalFiler!.DeleteAll().ConfigureAwait(false);
            if (deleteResult.IsFailure())
            {
                return deleteResult;
            }

            // Delete storage
            if (this.CrystalConfiguration.StorageConfiguration != EmptyStorageConfiguration.Default)
            {// StorageMap uses Storage internally, and this prevents infinite recursive calls caused by it.
                deleteResult = await this.storage!.DeleteStorageAsync().ConfigureAwait(false);
                if (deleteResult.IsFailure())
                {
                    return deleteResult;
                }
            }

            // Journal/Waypoint
            this.waypoint = default;
            this.SetRequiredJournalPosition(default, 0);

            // Clear
            TinyhandSerializer.DeserializeObject(TinyhandSerializer.SerializeObject(TinyhandSerializer.ReconstructObject<TData>()), ref this.data);
            this.SetupData();
            // this.obj = default;
            // TinyhandSerializer.ReconstructObject<TData>(ref this.obj);

            this.State = CrystalState.Deleted;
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

    void ICrystalInternal.RequestSave(bool isRequired)
    {
        if (isRequired)
        {
            this.requiresSave = true;
        }

        this.SetTimeForDataSaving(0);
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
        var initialSaveSucceeded = this.initialSaveTask is null ||
            await this.initialSaveTask.ConfigureAwait(false) == CrystalResult.Success;
        // this.TryGetLogger(LogLevel.Debug)?.Log("Store called");
        using (this.Goshujin!.LockObject.EnterScope())
        {// Set the next save time for periodic data saving.
            this.TimeForDataSavingValue = this.CrystalControl.SystemTimeInSeconds + this.saveIntervalInSeconds;
        }

        if (this.CrystalConfiguration.IsVolatile)
        {// Volatile
            if (storeMode != StoreMode.StoreOnly)
            {// Release
                using (this.semaphore.EnterScope())
                {
                    this.data = null;
                    this.State = CrystalState.Initial;
                }
            }

            return CrystalResult.Success;
        }

        var obj = Volatile.Read(ref this.data);
        var filer = Volatile.Read(ref this.crystalFiler);
        var currentWaypoint = this.waypoint;

        if (this.State == CrystalState.Initial)
        {// Initial
            return CrystalResult.NotPrepared;
        }
        else if (this.State == CrystalState.Deleted)
        {// Deleted
            return CrystalResult.Deleted;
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
                if (state == GoshujinState.Valid)
                {// Cannot unload because a WriterClass is still present.
                    this.SetTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
                    return CrystalResult.DataIsLocked;
                }
                else if (state == GoshujinState.Releasing)
                {// Unload (Success)
                    if (semaphore.AcquisitionCount > 0)
                    {
                        this.SetTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
                        return CrystalResult.DataIsLocked;
                    }
                }
                else
                {// Obsolete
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
            result = await StoreAndUpdateWaypoint().ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (result.IsFailure())
            {// The changes are not saved yet, so do not wait until the end of the save interval.
                this.SetTimeForDataSaving(this.CrystalControl.DefaultSaveDelaySeconds);
            }

            if (semaphore is not null && result.IsFailure() && result != CrystalResult.DataIsLocked)
            {// The data stays in memory, so that it can be modified and stored again (the state is Releasing, or Obsolete if the write failed after the children were stored).
                using (semaphore.LockObject.EnterScope())
                {
                    semaphore.State = GoshujinState.Valid;
                }
            }
        }

        async Task<CrystalResult> StoreAndUpdateWaypoint()
        {
            // Serialize
            var storageMap = obj as StorageMap;
            var migration = IsMetadata ? default : this.storage?.StorageMap.Migration;
            var numberOfFailures = migration?.NumberOfFailures ?? 0;
            var newWaypoint = currentWaypoint;
            BytePool.RentedMemory rentMemory;
            ulong startingPosition;
            bool isIdentical;
            while (true)
            {
                if (!this.TrySerialize(obj, out rentMemory, out startingPosition))
                {
                    return CrystalResult.SerializationFailed;
                }

                // Get hash
                var hash = FarmHash.Hash64(rentMemory.Span);
                isIdentical = !this.requiresSave && initialSaveSucceeded && hash == currentWaypoint.Hash;
                if (isIdentical || this.CrystalControl.TryUpdateWaypoint(this, ref newWaypoint, startingPosition, hash))
                {
                    break;
                }

                rentMemory.Return(); // The journal has advanced since the data was serialized.
            }

            using var rentMemoryScope = rentMemory;

            if (obj is IStructuralObject structuralObject)
            {// Since data may be released by StoreData(), this should be invoked only after serialization.
                if (await structuralObject.StoreData(storeMode).ConfigureAwait(false) == false)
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
            {// The previous snapshot can be the only copy of data that has been moved to the storage.
                var migrationResult = await migration.Save(numberOfFailures, cancellationToken).ConfigureAwait(false);
                if (migrationResult.IsFailure())
                {
                    return migrationResult;
                }
            }

            // this.CrystalControl.UnitLogger.GetLogger<TData>().GetWriter(LogLevel.Debug)?.Write("Saved");
            var saveResult = await filer.Save(rentMemory.ReadOnly, newWaypoint).ConfigureAwait(false);
            if (saveResult != CrystalResult.Success)
            {// Write error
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
                if (storeMode != StoreMode.StoreOnly)
                {// Unload
                    this.data = null;
                    this.State = CrystalState.Initial;
                }

                this.SetRequiredJournalPosition(this.data, startingPosition);
            }

            // this.SetTimeForDataSaving(this.CrystalConfiguration.SaveInterval);
            this.LastSavedTime = DateTime.UtcNow;
            storageMap?.Storage.EndStoringMap();

            await filer.DeleteAfter(newWaypoint).ConfigureAwait(false); // Snapshots that could not be read must not be loaded instead of the latest one.
            await filer.LimitNumberOfFiles().ConfigureAwait(false);
            return CrystalResult.Success;

Exit:
            this.CrystalControl.CrystalSupplement.ReportStored<TData>(this.CrystalConfiguration.FileConfiguration, currentWaypoint.JournalPosition);
            using (this.semaphore.EnterScope())
            {
                this.isOutdated = false;
                this.LeadingJournalPosition = this.CrystalControl.CrystalSupplement.SetLeadingJournalPosition(ref currentWaypoint, startingPosition);
                if (storeMode != StoreMode.StoreOnly)
                {// Unload
                    this.data = null;
                    this.State = CrystalState.Initial;
                }

                this.SetRequiredJournalPosition(this.data, startingPosition);
            }

            // this.SetTimeForDataSaving(this.CrystalConfiguration.SaveInterval);
            this.LastSavedTime = DateTime.UtcNow;
            storageMap?.Storage.EndStoringMap();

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

                    if (!this.ReadJournal(journalObject, memoryOwner.Memory, waypoints[i].Plane))
                    {
                        testResult = false;
                        break;
                    }
                }
                finally
                {
                    memoryOwner.Return();
                }

                previousObject = currentObject;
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
            !ReplayScope.IsActive)
        {// Records are replayed on the snapshot identified by its waypoint, so they are useless without history files. The changes made by a replay are already recorded.
            journal.GetWriter(journalType, out writer);

            writer.WriteLocatorRecord();
            writer.Write(this.waypoint.Plane);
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
            if (!IsMetadata)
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
                if (this.TimeForDataSaving == 0 || timeForDataSaving < this.TimeForDataSaving)
                {
                    this.TimeForDataSavingValue = timeForDataSaving;
                }
            }
        }
    }

    private bool ReadJournal(IStructuralObject journalObject, ReadOnlyMemory<byte> data, uint currentPlane)
    {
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

            var fork = reader.Fork();
            var recordReader = reader.CreateSubReader(reader.ReadRaw(length));
            try
            {
                if (journalType == JournalType.Record)
                {
                    recordReader.ReadLocatorRecord();
                    var plane = recordReader.ReadUInt32();

                    if (plane == currentPlane)
                    {
                        if (journalObject.ProcessJournalRecord(ref recordReader))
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
                else
                {
                }
            }
            catch
            {
                success = false;
            }
            finally
            {
                reader = fork;
                if (!reader.TryAdvance(length))
                {
                    success = false;
                    reader.TryAdvance(reader.Remaining);
                }
            }
        }

        return success;
    }

    private async Task<CrystalResult> PrepareAndLoadInternal(bool useQuery)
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

        var singletonData = this.data;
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
        if (this.data is not null)
        {
            return CrystalResult.Success;
        }
        else if (loadResult.Result.IsFailure())
        {
            return loadResult.Result;
        }

        // Check journal position
        if (loadResult.Waypoint.IsValid && this.CrystalControl.Journal is { } journal)
        {
            if (loadResult.Waypoint.JournalPosition.CircularCompareTo(journal.GetCurrentPosition()) > 0)
            {// loadResult.Waypoint.JournalPosition > journal.GetCurrentPosition()
                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.CrystalDataQueryDefault.InconsistentJournal, this.CrystalConfiguration.FileConfiguration.Path);

                // Wayback: save the data at the current journal position before deleting the inconsistent snapshot.
                // Otherwise unchanged data is never saved again (identical hash), and only the in-memory copy remains.
                // Every snapshot ahead of the journal is deleted, since it would be sorted after the new one (and loaded or kept instead of it).
                var journalPosition = journal.GetCurrentPosition();
                (loadResult.Data as StorageMap)?.LimitJournalPosition(journalPosition);
                var waybackResult = await this.SaveWayback(loadResult.Data!, journalPosition, loadResult.Waypoint.Plane).ConfigureAwait(false);
                if (waybackResult.Result.IsFailure())
                {
                    return waybackResult.Result;
                }

                result = await this.crystalFiler.DeleteAfter(waybackResult.Waypoint).ConfigureAwait(false);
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
            if (this.CrystalConfiguration.HasHistoryFiles)
            {
                if (this.waypoint.IsValid)
                {// Valid waypoint
                    using (this.Goshujin!.LockObject.EnterScope())
                    {
                        this.PlaneValue = this.waypoint.Plane;
                    }
                }
                else
                {// Invalid waypoint
                    this.data = data;
                    this.ResetWaypoint(false);
                }
            }

            // this.LogWaypoint("Load");
            this.SetupStructure(data);
            if (!IsMetadata && this.CrystalConfiguration.HasHistoryFiles)
            {// The metadata of auxiliary storage is added by SimpleStorage.
                this.CrystalControl.AddReplayTarget(this, data);
            }

            return await this.CompleteLoading(data).ConfigureAwait(false);
        }
        else
        {// Not loaded
            await this.ReportDataLoss().ConfigureAwait(false);
            this.data = singletonData;
            this.ResetWaypoint(true);

            this.SetupData();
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

            return (CrystalResult.Success, default, default); // New
        }

        if (data.Waypoint < latestWaypoint ||
            data.Waypoint.JournalPosition.CircularCompareTo(storedJournalPosition) < 0)
        {
            this.isOutdated = true;
        }

        var deserializedData = data.Result.Data;
        var storageMap = deserializedData as StorageMap;
        if (this.isOutdated &&
            this.CrystalControl.Journal is { } journal &&
            data.Waypoint.IsValid &&
            (storageMap is null || !this.CrystalControl.RequiresReplay))
        {// Data loaded but not up-to-date, attempt to rebuild using the Journal (the changes in storage objects are restored only by CrystalControl.ReadJournal()).
            storageMap?.Storage = this.storage!; // To obtain storage.NumberOfHistoryFiles.
            var journalPosition = journal.GetCurrentPosition();
            (CrystalResult Result, object? Data) restoreResult = (CrystalResult.NotFound, default);
            if (data.Waypoint.JournalPosition.CircularCompareTo(journalPosition) <= 0)
            {// Otherwise, the journal has lost the records.
                restoreResult = await journal.TryRestoreData(data.Waypoint.JournalPosition, journalPosition, data.Result.Data, TinyhandTypeIdentifier.GetTypeIdentifier<TData>(), data.Waypoint.Plane).ConfigureAwait(false);
            }

            if (restoreResult.Result.IsUnreadable())
            {// The older data must not be used, since the latest data can be restored later.
                return (restoreResult.Result, default, default);
            }
            else if (restoreResult.Data is TData restoredData)
            {
                this.LeadingJournalPosition = journalPosition; // To prevent double loading when ReadJournal is called later, update LeadingJournalPosition.
                deserializedData = restoredData;

                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Warning)?.Write(CrystalDataHashed.CrystalObject.RestoreSuccess);
            }
            else
            {
                this.CrystalControl.LogUnit.RootLogService.GetLogger<TData>().GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.CrystalObject.RestoreFailure);
                await this.ReportDataLoss().ConfigureAwait(false);
                if (!IsMetadata)
                {// Later changes can be restored only if there is a snapshot that follows the lost records.
                    ((ICrystalInternal)this).RequestSave(true);
                }
            }
        }
        else if (this.isOutdated && this.CrystalControl.Journal is null)
        {
            await this.ReportDataLoss().ConfigureAwait(false);
        }

        // Without history files, CrystalFiler still sets the hash of the loaded file to prevent saving the same data.
        return (CrystalResult.Success, deserializedData, data.Waypoint);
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
        if (!await TryEnter(this.storeSemaphore).ConfigureAwait(false))
        {
            return false;
        }

        var succeeded = false;
        try
        {
            succeeded = await TryEnter(this.loadSemaphore).ConfigureAwait(false);
            return succeeded;
        }
        finally
        {
            if (!succeeded)
            {
                this.storeSemaphore.Exit();
            }
        }

        async ValueTask<bool> TryEnter(SemaphoreLock semaphoreLock)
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

    [MemberNotNull(nameof(data))]
    private void ResetWaypoint(bool reconstructObject)
    {
        if (reconstructObject || this.data is null)
        {
            TinyhandSerializer.ReconstructObject<TData>(ref this.data);
        }

        if (this.CrystalConfiguration.IsVolatile)
        {
            return;
        }

        BytePool.RentedMemory rentMemory;
        var latestWaypoint = this.crystalFiler?.GetLatestWaypoint() ?? default;
        this.waypoint = new(latestWaypoint.JournalPosition, 0, 0); // Existing snapshots that could not be loaded must not be sorted after the new one.
        while (true)
        {
            if (!this.TrySerialize(this.data, out rentMemory, out var startingPosition))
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
        this.SetRequiredJournalPosition(this.data, this.waypoint.JournalPosition);

        // Save immediately to fix the waypoint.
        this.initialSaveTask = SaveAndReturn(this.crystalFiler, rentMemory.ReadOnly, this.waypoint);

        static async Task<CrystalResult> SaveAndReturn(CrystalFiler? crystalFiler, BytePool.RentedReadOnlyMemory memory, Waypoint waypoint)
        {
            try
            {
                if (crystalFiler is not null)
                {
                    return await crystalFiler.Save(memory, waypoint).ConfigureAwait(false);
                }

                return CrystalResult.NotPrepared;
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
            if (backupFileConfiguration is null)
            {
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
