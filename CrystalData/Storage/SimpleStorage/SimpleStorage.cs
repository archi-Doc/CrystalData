// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Arc;
using CrystalData.Filer;
using CrystalData.Journal;

#pragma warning disable SA1124 // Do not use regions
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
            return CrystalResult.Success;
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
        await ((CrystalObjectBase)this.storageCrystal).WaitForFirstSnapshot().ConfigureAwait(false);
        await ((CrystalObjectBase)this.mapCrystal).WaitForFirstSnapshot().ConfigureAwait(false);

        this.storageMap = this.mapCrystal.Data;
        this.storageMap.Enable(this.crystalControl.StorageControl, (CrystalObjectBase)this.mapCrystal, this);
        this.crystalControl.AddReplayTarget((ICrystalInternal)this.storageCrystal, this.storageCrystal.Data);
        this.crystalControl.AddReplayTarget((ICrystalInternal)this.mapCrystal, this.storageMap);
        if (!this.crystalControl.CrystalSupplement.IsRip)
        {
            if (this.crystalControl.Journal is SimpleJournal { HasNoBooks: true, })
            {// The changes after the metadata was saved have been lost. If only some files of the journal have been lost, this is found when it is applied.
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

        var path = this.FileToPath(file);
        var result = this.mainFiler.WriteAndForget(this.MainFile(path), 0, dataToBeShared);
        if (this.backupFiler is not null)
        {
            this.backupFiler.WriteAndForget(this.BackupFile(path), 0, dataToBeShared);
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

        var path = this.FileToPath(file);
        fileId = 0;
        var task = this.mainFiler.DeleteAsync(this.MainFile(path), this.timeout);
        if (this.backupFiler is not null)
        {
            return CompleteOperations(task, this.backupFiler.DeleteAsync(this.BackupFile(path), this.timeout));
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

        return this.ReadFile(this.mainFiler, file, size, default);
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

        return this.ReadFile(this.mainFiler, file, size, hash);
    }

    Task<CrystalResult> IStorage.PutAsync(ref ulong fileId, BytePool.RentedReadOnlyMemory dataToBeShared)
    {
        if (this.mainFiler == null || this.storageData == null)
        {
            return Task.FromResult(CrystalResult.NotPrepared);
        }

        var file = this.PutFile(this.storageData, FileIdToFile(fileId), dataToBeShared.Memory.Length);
        fileId = FileToFileId(file);

        var path = this.FileToPath(file);
        var task = this.mainFiler.WriteAsync(this.MainFile(path), 0, dataToBeShared, this.timeout);
        if (this.backupFiler is not null)
        {
            return CompleteOperations(task, this.backupFiler.WriteAsync(this.BackupFile(path), 0, dataToBeShared, this.timeout));
        }

        return task;
    }

    async Task<CrystalResult> IStorage.DeleteStorageAsync()
    {
        if (this.mainFiler == null)
        {
            return CrystalResult.NotPrepared;
        }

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
        var task = this.mainFiler.DeleteDirectoryAsync(this.directory, true);
        return this.backupFiler is null
            ? await task.ConfigureAwait(false)
            : await CompleteOperations(task, this.backupFiler.DeleteDirectoryAsync(this.backupDirectory, true)).ConfigureAwait(false);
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
        if (file != previousFile && this.crystalControl.Journal is null)
        {
            using (this.obsoleteLock.EnterScope())
            {
                this.newFiles.Add(file);
            }
        }

        return file;
    }

    private async Task<CrystalMemoryOwnerResult> ReadFile(IFiler filer, uint file, int size, ulong? hash)
    {
        var path = this.FileToPath(file);
        var result = CheckHash(await filer.ReadAsync(this.MainFile(path), 0, size, this.timeout).ConfigureAwait(false), hash);
        if (result.IsSuccess || this.backupFiler is null)
        {
            return result;
        }

        var backupResult = CheckHash(await this.backupFiler.ReadAsync(this.BackupFile(path), 0, size, this.timeout).ConfigureAwait(false), hash);
        if (result.Result.IsUnreadable())
        {// The main file may still exist.
            return backupResult.IsSuccess ? backupResult : result;
        }
        else if (backupResult.IsSuccess)
        {// Restore the main file.
            filer.WriteAndForget(this.MainFile(path), 0, backupResult.Data);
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
        var path = this.FileToPath(file);
        var result = filer.DeleteAndForget(this.MainFile(path));
        this.backupFiler?.DeleteAndForget(this.BackupFile(path));
        return result;
    }

    private string FileToPath(uint file)
    {
        Span<char> c = stackalloc char[9];
        var n = 0;

        c[n++] = UInt32ToChar(file >> 28);
        c[n++] = UInt32ToChar(file >> 24);

        c[n++] = '/';

        c[n++] = UInt32ToChar(file >> 20);
        c[n++] = UInt32ToChar(file >> 16);
        c[n++] = UInt32ToChar(file >> 12);
        c[n++] = UInt32ToChar(file >> 8);
        c[n++] = UInt32ToChar(file >> 4);
        c[n++] = UInt32ToChar(file);

        return c.ToString();
    }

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
