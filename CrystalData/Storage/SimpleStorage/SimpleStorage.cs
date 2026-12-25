// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Arc;
using CrystalData.Filer;
using CrystalData.Internal;
using CrystalData.Journal;

#pragma warning disable SA1124 // Do not use regions
#pragma warning disable SA1202
#pragma warning disable SA1204

namespace CrystalData.Storage;

internal partial class SimpleStorage : IStorage
{
    private const string Filename = "Simple";
    private readonly SemaphoreLock prepareLock = new();

    // Files that are not referenced by the storage map in memory, but may be referenced by the persisted map or journal.
    private readonly Lock obsoleteLock = new(); // Do not use StorageControl while holding this lock.
    private readonly Queue<(uint File, ulong JournalPosition)> obsoleteFiles = new(); // Lock:obsoleteLock
    private readonly HashSet<uint> newFiles = new(); // Lock:obsoleteLock The files created after the last map was serialized (no journal).
    private int obsoleteCount; // Lock:obsoleteLock The number of obsolete files that are not referenced by the last serialized map.

    public SimpleStorage(CrystalControl crystalControl)
    {
        this.crystalControl = crystalControl;
        this.timeout = Timeout.InfiniteTimeSpan;
        this.storageMap = StorageMap.Disabled;
    }

    public override string ToString()
        => $"SimpleStorage {StorageHelper.FormatByteSize(this.StorageUsage)}";

    #region FieldAndProperty

    private CrystalControl crystalControl;
    private string directory = string.Empty;
    private string backupDirectory = string.Empty;
    private ICrystal<SimpleStorageData>? storageCrystal;
    private ICrystal<StorageMap>? mapCrystal;
    private StorageMap storageMap;
    private IFiler? mainFiler;
    private IFiler? backupFiler;
    private TimeSpan timeout;
    private bool prepared;
    private bool requiresSnapshots; // Lock:prepareLock Whether the snapshots of the metadata were deleted with the directory.

    public int NumberOfHistoryFiles { get; private set; }

    public StorageMap StorageMap => this.storageMap;

    public long StorageUsage => this.storageData is { } storageData ? storageData.StorageUsage : 0;

    Type IPersistable.DataType => typeof(SimpleStorage);

    /// <summary>
    /// Gets a value indicating whether the metadata includes the changes in the journal.
    /// </summary>
    internal bool IsReplayed
        => this.storageCrystal is not ICrystalInternal { ReplayResult: not CrystalResult.Success, } &&
        this.mapCrystal is not ICrystalInternal { ReplayResult: not CrystalResult.Success, };

    private SimpleStorageData? storageData => this.storageCrystal?.Data;

    #endregion

    #region IStorage

    void IStorage.SetTimeout(TimeSpan timeout)
    {
        this.timeout = timeout;
    }

    async Task<CrystalResult> IStorage.PrepareAndCheck(PrepareParam param, StorageConfiguration storageConfiguration)
    {
        using var prepareScope = await this.prepareLock.EnterScopeAsync().ConfigureAwait(false);
        if (this.prepared)
        {
            return this.requiresSnapshots ? await this.StoreSnapshots().ConfigureAwait(false) : CrystalResult.Success;
        }

        CrystalResult result;
        var directoryConfiguration = storageConfiguration.DirectoryConfiguration;
        this.NumberOfHistoryFiles = storageConfiguration.NumberOfHistoryFiles;

        if (string.IsNullOrEmpty(this.directory))
        {
            this.directory = directoryConfiguration.Path;
            if (!string.IsNullOrEmpty(this.directory) && !this.directory.EndsWith('/'))
            {
                this.directory += "/";
            }
        }

        (this.mainFiler, directoryConfiguration) = this.crystalControl.ResolveFiler(directoryConfiguration);
        result = await this.mainFiler.PrepareAndCheck(param, directoryConfiguration).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        // Backup
        var backupDirectoryConfiguration = storageConfiguration.BackupDirectoryConfiguration;
        if (backupDirectoryConfiguration is not null)
        {
            this.backupDirectory = backupDirectoryConfiguration.Path;
            if (!string.IsNullOrEmpty(this.backupDirectory) && !this.backupDirectory.EndsWith('/'))
            {
                this.backupDirectory += "/";
            }

            (this.backupFiler, backupDirectoryConfiguration) = this.crystalControl.ResolveFiler(backupDirectoryConfiguration);
            result = await this.backupFiler.PrepareAndCheck(param, backupDirectoryConfiguration).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        if (this.storageCrystal == null)
        {// SimpleStorageData (file to size)
            this.storageCrystal = this.crystalControl.CreateCrystal<SimpleStorageData>(null, true);
            var mainConfiguration = directoryConfiguration.CombineFile(Filename);
            var backupConfiguration = backupDirectoryConfiguration?.CombineFile(Filename);
            this.storageCrystal.Configure(new CrystalConfiguration(mainConfiguration)
            {
                BackupFileConfiguration = backupConfiguration,
                NumberOfHistoryFiles = storageConfiguration.NumberOfHistoryFiles + 1, // DefaultNumberOfHistoryFiles,
                RequiredForLoading = true,
            });

            ((ICrystalInternal)this.storageCrystal).SetStorage(this);
            ((CrystalObjectBase)this.storageCrystal).DataLossHandler = this.KeepUnlistedFiles;
        }

        result = await this.storageCrystal.PrepareAndLoad(param.UseQuery).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        if (this.mapCrystal == null)
        {// StorageMap (StorageObject)
            this.mapCrystal = this.crystalControl.CreateCrystal<StorageMap>(null, true);
            var mainConfiguration = directoryConfiguration.CombineFile(StorageMap.FileName);
            var backupConfiguration = backupDirectoryConfiguration?.CombineFile(StorageMap.FileName);
            this.mapCrystal.Configure(new CrystalConfiguration(mainConfiguration)
            {
                BackupFileConfiguration = backupConfiguration,
                NumberOfHistoryFiles = storageConfiguration.NumberOfHistoryFiles + 1, // DefaultNumberOfHistoryFiles,
                StorageConfiguration = storageConfiguration,
                RequiredForLoading = true,
            });

            ((ICrystalInternal)this.mapCrystal).SetStorage(this);
            ((CrystalObjectBase)this.mapCrystal).DataLossHandler = this.KeepUnlistedFiles;
        }

        result = await this.mapCrystal.PrepareAndLoad(param.UseQuery).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        // The locations of new files may only be recorded in the journal, which requires snapshots.
        foreach (var x in (ICrystal[])[this.storageCrystal, this.mapCrystal,])
        {
            if (!await ((CrystalObjectBase)x).WaitForFirstSnapshot().ConfigureAwait(false))
            {// Try again. The storage must not be used without the snapshot, since the files could not be found after a crash.
                result = await x.StoreData(StoreMode.StoreOnly, default).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    return result;
                }
            }
        }

        this.storageMap = this.mapCrystal.Data;
        this.storageMap.Enable(this.crystalControl.StorageControl, (CrystalObjectBase)this.mapCrystal, this);
        this.crystalControl.AddReplayTarget((ICrystalInternal)this.storageCrystal, this.storageCrystal.Data);
        this.crystalControl.AddReplayTarget((ICrystalInternal)this.mapCrystal, this.storageMap);
        if (!this.crystalControl.CrystalSupplement.IsRip)
        {
            if (this.crystalControl.Journal is SimpleJournal { HasNoBooks: true, } &&
                (this.storageCrystal.Data.Count > 0 || this.storageMap.StorageObjects.Count > 0))
            {// The changes after the metadata was saved have been lost, unless the metadata is empty: then, the first process ended before the journal was saved. If only some files have been lost, this is found when the journal is applied, except for the latest ones: this looks like a crash before the journal was saved.
                await this.KeepUnlistedFiles().ConfigureAwait(false);
            }

            this.crystalControl.AddStorageToClean(this);
        }

        this.prepared = true;
        return CrystalResult.Success;
    }

    async Task<CrystalResult> IPersistable.StoreData(StoreMode storeMode, CancellationToken cancellationToken)
    {
        if (!this.prepared)
        {
            return CrystalResult.NotPrepared;
        }

        if ((await this.ReplayMetadata().ConfigureAwait(false)).IsFailure())
        {// The metadata must be up-to-date before it is saved. The changes are still in the journal.
            return CrystalResult.NotPrepared;
        }

        if (this.storageCrystal is not null)
        {
            var result = await this.storageCrystal.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        if (this.mapCrystal is not null)
        {
            var result = await this.mapCrystal.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        return CrystalResult.Success;
    }

    CrystalResult IStorage.PutAndForget(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return CrystalResult.NotPrepared;
        }

        var file = this.PutFile(this.storageData, FileIdToFile(fileId), dataToBeShared.Memory.Length);
        fileId = FileToFileId(file);

        var result = this.mainFiler.WriteAndForget(FileToPath(this.directory, file), 0, dataToBeShared);
        if (this.backupFiler is not null)
        {
            this.backupFiler.WriteAndForget(FileToPath(this.backupDirectory, file), 0, dataToBeShared);
        }

        return result;
    }

    CrystalResult IStorage.DeleteAndForget(ref ulong fileId)
    {
        if (this.mainFiler == null)
        {
            return CrystalResult.NotPrepared;
        }

        var file = FileIdToFile(fileId);
        if (file == 0)
        {
            return CrystalResult.NotFound;
        }

        if (this.storageData != null)
        {
            if (!this.storageData.Remove(file))
            {// Not found
                fileId = 0;
                return CrystalResult.NotFound;
            }

            // this.dictionary.Add(file, -1);
        }

        fileId = 0;

        return this.DeleteFile(this.mainFiler, file);
    }

    Task<CrystalResult> IStorage.DeleteAsync(ref ulong fileId)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return Task.FromResult(CrystalResult.NotPrepared);
        }

        var file = FileIdToFile(fileId);
        if (file == 0)
        {
            return Task.FromResult(CrystalResult.NotFound);
        }

        if (!this.storageData.Remove(file))
        {
            fileId = 0;
            return Task.FromResult(CrystalResult.NotFound);
        }

        fileId = 0;
        var task = this.mainFiler.DeleteAsync(FileToPath(this.directory, file), this.timeout);
        if (this.backupFiler is not null)
        {
            return CompleteOperations(task, this.backupFiler.DeleteAsync(FileToPath(this.backupDirectory, file), this.timeout));
        }

        return task;
    }

    Task<CrystalMemoryOwnerResult> IStorage.GetAsync(ref ulong fileId)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return Task.FromResult(new CrystalMemoryOwnerResult(CrystalResult.NotPrepared));
        }

        var file = FileIdToFile(fileId);
        int size;
        if (!this.storageData.TryGetValue(file, out size))
        {// Not found
            fileId = 0;
            return Task.FromResult(new CrystalMemoryOwnerResult(CrystalResult.NotFound));
        }

        return this.ReadFile(this.mainFiler, file, size, default).AsTask();
    }

    Task<CrystalMemoryOwnerResult> IStorage.GetObjectAsync(ulong fileId, ulong hash)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return Task.FromResult(new CrystalMemoryOwnerResult(CrystalResult.NotPrepared));
        }

        var file = FileIdToFile(fileId);
        if (file == 0)
        {
            return Task.FromResult(new CrystalMemoryOwnerResult(CrystalResult.NotFound));
        }

        if (!this.storageData.TryGetValue(file, out var size))
        {// The index and the map are saved separately, so an obsolete file may be referenced by the loaded map.
            size = -1;
        }

        return this.ReadFile(this.mainFiler, file, size, hash).AsTask();
    }

    Task<CrystalResult> IStorage.PutAsync(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return Task.FromResult(CrystalResult.NotPrepared);
        }

        var file = this.PutFile(this.storageData, FileIdToFile(fileId), dataToBeShared.Memory.Length);
        fileId = FileToFileId(file);
        var task = this.WriteFile(this.mainFiler, file, dataToBeShared);
        this.DeleteUnlistedFile(this.mainFiler, file); // Another thread may have deleted the file before the write operation was added to the queue.
        return task;
    }

    Task<CrystalResult> IStorage.PutObjectAsync(out ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            fileId = 0;
            return Task.FromResult(CrystalResult.NotPrepared);
        }

        var file = this.storageData.AddPendingFile(dataToBeShared.Memory.Length); // It is not listed before it is used by the storage object. Otherwise, a crash would leave a listed file that nothing uses, and it would never be deleted.
        this.AddNewFile(file);
        fileId = FileToFileId(file);
        return this.WriteFile(this.mainFiler, file, dataToBeShared);
    }

    bool IStorage.HasFile(ulong fileId)
        => this.storageData?.TryGetValue(FileIdToFile(fileId), out _) == true;

    void IStorage.CommitFile(ulong fileId)
        => this.storageData?.Commit(FileIdToFile(fileId));

    Task<CrystalResult> IStorage.DeleteStorageAsync()
        => this.DeleteStorage([]);

    /// <summary>
    /// Deletes the whole storage directory and its backup. Other crystals can continue to use the storage: their data in memory is saved again.
    /// </summary>
    /// <param name="deletedObjects">The storage objects of the deleted crystal. Their data is not saved again.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    internal async Task<CrystalResult> DeleteStorage(List<StorageObject> deletedObjects)
    {
        if (this.mainFiler == null)
        {
            return CrystalResult.NotPrepared;
        }

        using var prepareScope = await this.prepareLock.EnterScopeAsync().ConfigureAwait(false);
        this.keepsUnlistedFiles = true; // The directory is no longer examined.
        using (this.obsoleteLock.EnterScope())
        {
            this.obsoleteFiles.Clear();
            this.newFiles.Clear();
            this.obsoleteCount = 0;
        }

        // Method 1: Delete the files in Storage one by one. If the Storage folder is not empty, leave it intact.
        /*if (this.storageCrystal is { } crystal)
        {
            var array = crystal.Data.GetFileArray();
            foreach (var x in array)
            {
                var path = this.FileToPath(x);
                this.mainFiler.DeleteAndForget(this.MainFile(path));
                if (this.backupFiler is not null)
                {
                    this.backupFiler.DeleteAndForget(this.BackupFile(path));
                }
            }

            await crystal.Delete().ConfigureAwait(false);
        }

        if (this.mapCrystal is { } crystal2)
        {
            await crystal2.Delete().ConfigureAwait(false);
        }

        _ = this.backupFiler?.DeleteDirectoryAsync(this.backupDirectory, false).ConfigureAwait(false);
        return await this.mainFiler.DeleteDirectoryAsync(this.directory, false).ConfigureAwait(false);*/

        // Method 2: Delete the Storage folder entirely.
        var isShared = this.crystalControl.ContainsOtherFiles(this.directory); // The default backup of a shared directory is shared, too.
        var task = this.DeleteDirectory(this.mainFiler, this.directory, isShared);
        var result = this.backupFiler is null
            ? await task.ConfigureAwait(false)
            : await CompleteOperations(task, this.DeleteDirectory(this.backupFiler, this.backupDirectory, isShared || this.crystalControl.ContainsOtherFiles(this.backupDirectory))).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        // The snapshots of the metadata have been deleted.
        await this.crystalControl.DiscardRecords((this.storageCrystal as ICrystalInternal)?.Waypoint.Plane ?? 0).ConfigureAwait(false);
        await this.crystalControl.DiscardRecords((this.mapCrystal as ICrystalInternal)?.Waypoint.Plane ?? 0).ConfigureAwait(false);
        return this.prepared ? await this.ResetMetadata(deletedObjects).ConfigureAwait(false) : result;
    }

    ulong IStorage.ReserveFile(int size)
        => this.storageData is { } storageData ? FileToFileId(this.PutFile(storageData, 0, size)) : 0;

    void IStorage.DeleteObsoleteFile(ulong fileId)
    {
        var file = FileIdToFile(fileId);
        if (file == 0 || this.mainFiler is null || this.storageData is null)
        {
            return;
        }

        using (this.obsoleteLock.EnterScope())
        {// The file is always in the index or in the queue, so that it is not regarded as unlisted.
            this.storageData.Remove(file);
            if (this.crystalControl.Journal is { } journal)
            {// The file is necessary until the record of the file that replaces it has been saved.
                this.obsoleteFiles.Enqueue((file, journal.GetCurrentPosition()));
                return;
            }
            else if (!this.newFiles.Remove(file))
            {// The file is necessary until the map that does not refer to it has been saved.
                this.obsoleteFiles.Enqueue((file, 0));
                return;
            }
        }

        this.DeleteFile(this.mainFiler, file);
    }

    Task IStorage.KeepUnlistedFiles()
        => this.KeepUnlistedFiles();

    void IStorage.DeleteObsoleteFiles(ulong journalPosition)
    {
        if (this.mainFiler is null)
        {
            return;
        }

        while (true)
        {
            uint file;
            using (this.obsoleteLock.EnterScope())
            {
                if (!this.obsoleteFiles.TryPeek(out var item) ||
                    item.JournalPosition.CircularCompareTo(journalPosition) > 0)
                {
                    return;
                }

                this.obsoleteFiles.Dequeue();
                file = item.File;
            }

            this.DeleteUnlistedFile(this.mainFiler, file);
        }
    }

    void IStorage.BeginStoringMap()
    {
        using (this.obsoleteLock.EnterScope())
        {
            this.obsoleteCount = this.obsoleteFiles.Count;
            this.newFiles.Clear();
        }
    }

    void IStorage.EndStoringMap()
    {
        if (this.mainFiler is null || this.crystalControl.Journal is not null)
        {// With a journal, the files are deleted after the journal has been saved.
            return;
        }

        while (true)
        {
            uint file;
            using (this.obsoleteLock.EnterScope())
            {
                if (this.obsoleteCount <= 0 || !this.obsoleteFiles.TryDequeue(out var item))
                {
                    return;
                }

                this.obsoleteCount--;
                file = item.File;
            }

            this.DeleteUnlistedFile(this.mainFiler, file);
        }
    }

    async Task<bool> IPersistable.TestJournal()
    {
        if (this.storageCrystal is ICrystalInternal crystalInternal &&
            await crystalInternal.TestJournal().ConfigureAwait(false) == false)
        {
            return false;
        }

        if (this.mapCrystal is ICrystalInternal crystalInternal2 &&
            await crystalInternal2.TestJournal().ConfigureAwait(false) == false)
        {
            return false;
        }

        return true;
    }

    void IStorage.Dump()
    {
        if (this.storageData is { } storageData)
        {
            Console.WriteLine($"SimpleStorage Count:{storageData.Count} Usage:{storageData.StorageUsage}");
        }
    }

    #endregion

    /// <summary>
    /// Applies the journal to the metadata if this has not been done.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason why the journal cannot be read.</returns>
    internal async Task<CrystalResult> ReplayMetadata()
    {
        if (this.storageCrystal is not ICrystalInternal storageCrystal ||
            this.mapCrystal is not ICrystalInternal mapCrystal)
        {
            return CrystalResult.Success;
        }

        var result = await this.crystalControl.ReplayLoadedCrystal(storageCrystal).ConfigureAwait(false);
        return result.IsSuccess() ? await this.crystalControl.ReplayLoadedCrystal(mapCrystal).ConfigureAwait(false) : result;
    }

    /// <summary>
    /// Makes the metadata match the directory that has been deleted. Otherwise, new changes would be recorded for snapshots that do not exist, and the deleted files would be regarded as lost.
    /// </summary>
    private async Task<CrystalResult> ResetMetadata(List<StorageObject> deletedObjects)
    {// Lock:prepareLock
        var isUsed = this.crystalControl.IsStorageUsed(this);
        this.storageData?.Clear();
        this.storageMap.StorageControl.RemoveStorageFiles(this.storageMap, isUsed ? deletedObjects : null);
        this.keepsUnlistedFiles = false; // The directory does not contain unlisted files any more.
        this.requiresSnapshots = true;
        foreach (var x in (ICrystal?[])[this.storageCrystal, this.mapCrystal,])
        {// Snapshots that were being written may have created the directory again.
            var result = await ((ICrystalInternal)x!).DeleteSnapshots().ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        if (!isUsed)
        {// The directory is created again when another crystal uses the storage.
            return CrystalResult.Success;
        }

        await this.storageMap.StorageControl.StoreObjects(this.storageMap).ConfigureAwait(false); // The snapshots are saved with the new files, since changes cannot be applied without them.
        return await this.StoreSnapshots().ConfigureAwait(false);
    }

    /// <summary>
    /// Saves new snapshots of the metadata, which are the base of the changes in the journal.
    /// </summary>
    private async Task<CrystalResult> StoreSnapshots()
    {// Lock:prepareLock
        foreach (var x in (ICrystal?[])[this.storageCrystal, this.mapCrystal,])
        {
            ((ICrystalInternal)x!).RequestSave(true);
            var result = await x.StoreData(StoreMode.StoreOnly, default).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        this.requiresSnapshots = false;
        return CrystalResult.Success;
    }

    #region Helper

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint FileIdToFile(ulong fileId) => (uint)(fileId >> 32);

    private static async Task<CrystalResult> CompleteOperations(Task<CrystalResult> main, Task<CrystalResult> backup)
    {
        CrystalResult mainResult;
        CrystalResult backupResult;
        try
        {
            mainResult = await main.ConfigureAwait(false);
        }
        finally
        {
            backupResult = await backup.ConfigureAwait(false);
        }

        return mainResult.IsFailure() ? mainResult : backupResult;
    }

    private static CrystalMemoryOwnerResult CheckHash(CrystalMemoryOwnerResult result, ulong? hash)
    {
        if (hash.HasValue && result.IsSuccess &&
            FarmHash.Hash64(result.Data.Span) != hash.Value)
        {
            result.Return();
            return new(CrystalResult.CorruptedData);
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FileToFileId(uint file) => (ulong)file << 32;

    private uint PutFile(SimpleStorageData storageData, uint file, int size)
    {
        var previousFile = file;
        storageData.Put(ref file, size);
        if (file != previousFile)
        {
            this.AddNewFile(file);
        }

        return file;
    }

    private void AddNewFile(uint file)
    {
        if (this.crystalControl.Journal is null)
        {
            using (this.obsoleteLock.EnterScope())
            {
                this.newFiles.Add(file);
            }
        }
    }

    private Task<CrystalResult> WriteFile(IFiler filer, uint file, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        var task = filer.WriteAsync(FileToPath(this.directory, file), 0, dataToBeShared, this.timeout);
        if (this.backupFiler is not null)
        {
            return CompleteOperations(task, this.backupFiler.WriteAsync(FileToPath(this.backupDirectory, file), 0, dataToBeShared, this.timeout));
        }

        return task;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<CrystalMemoryOwnerResult> ReadFile(IFiler filer, uint file, int size, ulong? hash)
    {
        var result = CheckHash(await filer.ReadAsync(FileToPath(this.directory, file), 0, size, this.timeout).ConfigureAwait(false), hash);
        if (result.IsSuccess || this.backupFiler is null)
        {
            return result;
        }

        var backupResult = CheckHash(await this.backupFiler.ReadAsync(FileToPath(this.backupDirectory, file), 0, size, this.timeout).ConfigureAwait(false), hash);
        if (result.Result.IsUnreadable())
        {// The main file may still exist.
            return backupResult.IsSuccess ? backupResult : result;
        }
        else if (backupResult.IsSuccess)
        {// Restore the main file.
            filer.WriteAndForget(FileToPath(this.directory, file), 0, backupResult.Data);
        }

        return backupResult;
    }

    private void DeleteUnlistedFile(IFiler filer, uint file)
    {
        if (this.storageData?.TryGetValue(file, out _) != true)
        {// The identifier has not been assigned to another file.
            this.DeleteFile(filer, file);
        }
    }

    private CrystalResult DeleteFile(IFiler filer, uint file)
    {
        var result = filer.DeleteAndForget(FileToPath(this.directory, file));
        this.backupFiler?.DeleteAndForget(FileToPath(this.backupDirectory, file));
        return result;
    }

    /// <summary>
    /// Deletes the directory of the storage or its backup.
    /// </summary>
    /// <param name="filer">The filer of the directory.</param>
    /// <param name="directory">The path, which is empty or ends with a separator.</param>
    /// <param name="isShared"><see langword="true"/> to delete only the files of the storage, since the directory also contains other files (e.g. an empty path).</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the first failure.</returns>
    private async Task<CrystalResult> DeleteDirectory(IFiler filer, string directory, bool isShared)
    {
        if (!isShared)
        {
            return await filer.DeleteDirectoryAsync(directory, true).ConfigureAwait(false);
        }

        await filer.FlushAsync(false).ConfigureAwait(false); // List the files that are being written, too.
        var (result, list) = await filer.TryListAsync(directory).ConfigureAwait(false);
        var tasks = new List<Task<CrystalResult>>();
        var directories = new List<string>();
        foreach (var x in list)
        {
            if (x.IsFile)
            {
                var name = StorageHelper.PathToDirectoryAndFile(x.Path).File;
                if (this.IsMetadata(name))
                {
                    tasks.Add(filer.DeleteAsync(directory + name));
                }
            }
            else if (TryParseName(x.Path, DirectoryNameLength, out var number))
            {
                if (await this.ListFiles(filer, directory, (int)number).ConfigureAwait(false) is not { } files)
                {
                    result = CrystalResult.FileOperationError;
                    continue;
                }

                directories.Add($"{directory}{number:x2}/");
                foreach (var file in files.Keys)
                {
                    tasks.Add(filer.DeleteAsync(FileToPath(directory, file)));
                }
            }
        }

        foreach (var x in await Task.WhenAll(tasks).ConfigureAwait(false))
        {
            result = result.IsSuccess() ? x : result;
        }

        foreach (var x in directories)
        {// Fails if there are other files.
            await filer.DeleteDirectoryAsync(x, false).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Determines whether a file name is that of a snapshot of the metadata (e.g. Map.waypoint.th), or <see cref="KeepFilename"/>.
    /// </summary>
    private bool IsMetadata(string name)
    {
        var parts = name.Split('.');
        return name == KeepFilename ||
            (parts.Length == 3 && parts[0] is Filename or StorageMap.FileName && Waypoint.TryParse(parts[1], out _) &&
            name.EndsWith(this.crystalControl.Options.DefaultSaveFormat.ToExtension(), StringComparison.Ordinal));
    }

    private static string FileToPath(string directory, uint file)
        => string.Create(directory.Length + 9, (directory, file), static (c, x) =>
        {
            var n = x.directory.Length;
            x.directory.CopyTo(c);

            c[n++] = UInt32ToChar(x.file >> 28);
            c[n++] = UInt32ToChar(x.file >> 24);

            c[n++] = '/';

            c[n++] = UInt32ToChar(x.file >> 20);
            c[n++] = UInt32ToChar(x.file >> 16);
            c[n++] = UInt32ToChar(x.file >> 12);
            c[n++] = UInt32ToChar(x.file >> 8);
            c[n++] = UInt32ToChar(x.file >> 4);
            c[n++] = UInt32ToChar(x.file);
        });

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char UInt32ToChar(uint x)
    {
        var a = x & 0xF;
        if (a < 10)
        {
            return (char)('0' + a);
        }
        else
        {
            return (char)('W' + a);
        }
    }

    private string MainFile(string path) => this.directory + path;

    private string BackupFile(string path) => this.backupDirectory + path;

    #endregion
}
