// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc;

namespace CrystalData.Filer;

/// <summary>
/// Saves and loads the snapshots of one crystal, including the history files and the backup. It is used by crystals; applications use <see cref="ICrystal{TData}"/>.
/// </summary>
public class CrystalFiler
{
    internal class Output
    {
        public Output(CrystalFiler crystalFiler, FileConfiguration fileConfiguration)
        {
            this.crystalFiler = crystalFiler;
            this.fileConfiguration = fileConfiguration;
        }

        #region PropertyAndField

        private CrystalFiler crystalFiler;
        private FileConfiguration fileConfiguration;

        private IFiler? rawFiler;
        private Lock lockObject = new();
        private string prefix = string.Empty; // "Directory/File."
        private string prefixFileName = string.Empty; // "File."
        private string extension = string.Empty; // string.Empty or ".extension"
        private string filePath = string.Empty; // "Directory/File.extension"
        private SortedSet<Waypoint>? waypoints;

        /// <summary>
        /// Gets a value indicating whether the file without history was found by <see cref="ListData"/>.
        /// </summary>
        public bool HasPlainFile { get; private set; }

        #endregion

        public async Task<CrystalResult> CopyTo(Output target, Waypoint waypoint)
        {
            if (this.rawFiler is null || target.rawFiler is null)
            {
                return CrystalResult.NotPrepared;
            }
            else if (this.crystalFiler.HasHistoryFiles && !waypoint.IsValid)
            {// The data was saved without history, and a snapshot will be created.
                return CrystalResult.Success;
            }

            var path = this.crystalFiler.HasHistoryFiles ? this.GetFilePath(waypoint) : this.GetFilePath();
            var r = await this.rawFiler.ReadAsync(path, 0, -1).ConfigureAwait(false);
            if (r.IsFailure)
            {
                return r.Result;
            }

            try
            {
                return await target.Save(r.Data, waypoint).ConfigureAwait(false);
            }
            finally
            {
                r.Return();
            }
        }

        public Waypoint GetLatestWaypoint()
        {
            using (this.lockObject.EnterScope())
            {
                return this.waypoints == null ? Waypoint.Invalid : this.waypoints.Max; // Invalid if empty
            }
        }

        public async Task<CrystalResult> PrepareAndCheck(PrepareParam param, CrystalConfiguration configuration)
        {
            if (this.rawFiler == null)
            {
                (this.rawFiler, this.fileConfiguration) = this.crystalFiler.CrystalControl.ResolveFiler(this.fileConfiguration);
                var result = await this.rawFiler.PrepareAndCheck(param, this.fileConfiguration).ConfigureAwait(false);
                if (result.IsFailure())
                {// Check again on the next call.
                    this.rawFiler = null;
                    return result;
                }
            }

            using (this.lockObject.EnterScope())
            {
                // identifier/extension
                this.extension = Path.GetExtension(this.fileConfiguration.Path) ?? string.Empty;
                this.prefix = this.fileConfiguration.Path.Substring(0, this.fileConfiguration.Path.Length - this.extension.Length) + ".";
                this.prefixFileName = StorageHelper.PathToDirectoryAndFile(this.prefix).File;
                this.filePath = string.Concat(this.prefix.AsSpan(0, this.prefix.Length - 1), this.extension);
            }

            return CrystalResult.Success;
        }

        public async Task<CrystalResult> ListData()
        {// Prefix/Data.Waypoint.Extension or Prefix/Data.Extension
            if (this.rawFiler == null)
            {
                return CrystalResult.NotPrepared;
            }
            else if (this.waypoints != null)
            {// Already loaded
                return CrystalResult.Success;
            }

            var (result, list) = await this.rawFiler.TryListAsync(this.prefix).ConfigureAwait(false); // "Folder/Data."
            if (result.IsFailure())
            {// Existing snapshots must not be treated as missing.
                return result;
            }

            using (this.lockObject.EnterScope())
            {
                this.waypoints ??= new();

                foreach (var x in list)
                {
                    if (!x.IsFile)
                    {
                        continue;
                    }

                    var path = x.Path; // {this.prefix}.waypoint{this.extension}
                    if (this.IsPlainFile(path))
                    {// Prefix/Data.Extension
                        this.HasPlainFile = true;
                        continue;
                    }

                    if (!string.IsNullOrEmpty(this.extension))
                    {
                        if (path.EndsWith(this.extension, StringComparison.Ordinal))
                        {// Prefix/Data.Waypoint.Extension or Prefix/Data.Extension
                            path = path.Substring(0, path.Length - this.extension.Length);
                        }
                        else
                        {// No .Extension
                            continue;
                        }
                    }

                    if (path.Length < (Waypoint.LengthInBase32 + this.prefixFileName.Length))
                    {
                        continue;
                    }

                    var waypointString = path.Substring(path.Length - Waypoint.LengthInBase32, Waypoint.LengthInBase32);
                    path = path.Substring(0, path.Length - Waypoint.LengthInBase32);

                    // The listed paths are in the prefix directory but may be normalized (e.g. full paths without "./"), so only the file name is compared.
                    var directoryLength = path.Length - this.prefixFileName.Length;
                    if (!path.EndsWith(this.prefixFileName, StringComparison.Ordinal) ||
                        (directoryLength > 0 && !StorageHelper.IsSeparator(path[directoryLength - 1])))
                    {
                        continue;
                    }

                    if (Waypoint.TryParse(waypointString, out var waypoint))
                    {// Data.Waypoint.Extension
                        this.waypoints.Add(waypoint);
                    }
                }
            }

            return CrystalResult.Success;
        }

        public async Task<CrystalResult> Save(BytePool.RentedReadOnlyMemory rentedMemory, Waypoint waypoint)
        {
            if (this.rawFiler == null)
            {
                return CrystalResult.NotPrepared;
            }

            if (!this.crystalFiler.HasHistoryFiles)
            {// Prefix.Extension
                return await this.rawFiler.WriteAsync(this.GetFilePath(), 0, rentedMemory).ConfigureAwait(false);
            }

            var path = this.GetFilePath(waypoint);
            var result = await this.rawFiler.WriteAsync(path, 0, rentedMemory).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }

            using (this.lockObject.EnterScope())
            {
                this.waypoints ??= new();
                this.waypoints.Add(waypoint);
            }

            return CrystalResult.Success;
        }

        public async Task<CrystalResult> LimitNumberOfFiles()
        {
            if (this.rawFiler == null)
            {
                return CrystalResult.NotPrepared;
            }
            else if (this.waypoints == null)
            {
                return CrystalResult.Success;
            }

            var numberOfFiles = Math.Max(this.crystalFiler.configuration.NumberOfHistoryFiles, 1);
            Waypoint[] array;
            using (this.lockObject.EnterScope())
            {
                var count = this.waypoints.Count - numberOfFiles;
                if (count <= 0)
                {
                    return CrystalResult.Success;
                }

                array = this.waypoints.Take(count).ToArray();
                foreach (var waypoint in array)
                {
                    this.waypoints.Remove(waypoint);
                }
            }

            var tasks = array.Select(x => this.rawFiler.DeleteAsync(this.GetFilePath(x))).ToArray();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var overallResult = CrystalResult.Success;
            for (var i = 0; i < results.Length; i++)
            {
                if (results[i].IsSuccess())
                {
                    continue;
                }

                if (overallResult.IsSuccess())
                {
                    overallResult = results[i];
                }

                using (this.lockObject.EnterScope())
                {
                    this.waypoints?.Add(array[i]);
                }
            }

            return overallResult;
        }

        public async Task<(CrystalObjectResult<TData> Result, Waypoint Waypoint, string Path)> LoadLatest<TData>(PrepareParam param, SaveFormat formatHint, TData? singletonData, Waypoint lowerBound = default)
            where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
        {// Only the snapshots after the lower bound are loaded.
            if (this.rawFiler == null)
            {
                return (new(CrystalResult.NotPrepared), Waypoint.Invalid, string.Empty);
            }

            string path;
            if (!this.crystalFiler.HasHistoryFiles)
            {// No file history
                var plainResult = await LoadPlainFile().ConfigureAwait(false);
                if (plainResult.Result.Result != CrystalResult.NotFound)
                {
                    return plainResult;
                }

                // List data
                var listResult = await this.ListData().ConfigureAwait(false);
                if (listResult.IsFailure())
                {
                    return (new(listResult), Waypoint.Invalid, string.Empty);
                }
            }

            var failure = CrystalResult.NotFound;
            var array = this.GetReverseWaypointArray();
            foreach (var x in array)
            {
                if (lowerBound.IsValid && x.CompareTo(lowerBound) <= 0)
                {
                    break;
                }

                path = this.GetFilePath(x);
                var result = await this.rawFiler.ReadAsync(path, 0, -1).ConfigureAwait(false);
                if (result.IsSuccess)
                {// Read successful
                    var invalidData = CrystalResult.CorruptedData;
                    try
                    {
                        if (FarmHash.Hash64(result.Data.Memory.Span) == x.Hash)
                        {
                            var r = SerializeHelper.TryDeserialize<TData>(result.Data.Span, formatHint, true, singletonData);
                            if (r.Data is not null)
                            {
                                return (new(CrystalResult.Success, r.Data), x, path);
                            }

                            invalidData = CrystalResult.DeserializationFailed;
                        }
                    }
                    finally
                    {
                        result.Return();
                    }

                    // Checksum mismatch or deserialization error.
                    _ = this.rawFiler.DeleteAsync(path);
                    this.TryDeleteWaypoint(x);
                    if (failure == CrystalResult.NotFound)
                    {
                        failure = invalidData;
                    }
                }
                else if (result.Result == CrystalResult.NotFound)
                {// Deleted after it was listed.
                    this.TryDeleteWaypoint(x);
                }
                else
                {// The file exists but cannot be read. Try an older snapshot.
                    failure = result.Result;
                    this.crystalFiler.logger.GetWriter(LogLevel.Warning)?.Write($"Failed to read '{path}': {failure}");
                }
            }

            if (this.crystalFiler.HasHistoryFiles && this.HasPlainFile && failure == CrystalResult.NotFound && !lowerBound.IsValid)
            {// The data was saved before the histories were enabled.
                return await LoadPlainFile().ConfigureAwait(false);
            }

            return (new(failure), Waypoint.Invalid, string.Empty);

            async Task<(CrystalObjectResult<TData> Result, Waypoint Waypoint, string Path)> LoadPlainFile()
            {
                var plainPath = this.GetFilePath();
                var result = await this.rawFiler.ReadAsync(plainPath, 0, -1).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    var hash = FarmHash.Hash64(result.Data.Span);
                    var r = SerializeHelper.TryDeserialize<TData>(result.Data.Span, formatHint, true, singletonData);
                    result.Return();
                    if (r.Data is not null)
                    {// Success
                        return (new(CrystalResult.Success, r.Data), new(Waypoint.InvalidJournalPosition, hash, 0), plainPath);
                    }

                    if (!this.crystalFiler.HasHistoryFiles)
                    {
                        _ = this.rawFiler.DeleteAsync(plainPath);
                    }

                    return (new(CrystalResult.DeserializationFailed), Waypoint.Invalid, string.Empty);
                }
                else if (result.Result != CrystalResult.NotFound &&
                    !await this.IsDirectory(plainPath).ConfigureAwait(false))
                {// The file exists but cannot be read.
                    return (new(result.Result), Waypoint.Invalid, plainPath);
                }

                return (new(CrystalResult.NotFound), Waypoint.Invalid, string.Empty);
            }
        }

        public async Task<CrystalResult> Delete(Waypoint waypoint)
        {
            if (this.rawFiler == null)
            {
                return CrystalResult.NotPrepared;
            }
            else if (this.waypoints == null)
            {
                return CrystalResult.NotFound;
            }

            var result = await this.rawFiler.DeleteAsync(this.GetFilePath(waypoint)).ConfigureAwait(false);
            if (result.IsSuccess())
            {
                this.TryDeleteWaypoint(waypoint);
            }

            return result;
        }

        public Task<CrystalResult> DeleteAfter(Waypoint waypoint)
        {// The snapshots at the same position are also deleted, since they may be sorted after the specified one.
            return this.DeleteWhere(x => x.JournalPosition.CircularCompareTo(waypoint.JournalPosition) >= 0 && !x.Equals(waypoint));
        }

        public async Task<CrystalResult> DeleteAll()
        {
            if (this.rawFiler == null)
            {
                return CrystalResult.NotPrepared;
            }

            Waypoint[] waypoints;
            using (this.lockObject.EnterScope())
            {// Waypoints are not listed when a file without history was loaded, but that file must still be deleted.
                waypoints = this.waypoints is null ? [] : this.waypoints.ToArray();
                this.waypoints?.Clear();
            }

            var tasks = waypoints.Select(x => this.rawFiler.DeleteAsync(this.GetFilePath(x))).Append(this.rawFiler.DeleteAsync(this.GetFilePath())).ToArray();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var overallResult = CrystalResult.Success;
            for (var i = 0; i < results.Length; i++)
            {
                if (results[i].IsSuccess())
                {
                    continue;
                }

                if (overallResult.IsSuccess())
                {
                    overallResult = results[i];
                }

                if (i < waypoints.Length)
                {
                    using (this.lockObject.EnterScope())
                    {
                        this.waypoints?.Add(waypoints[i]);
                    }
                }
            }

            return overallResult;
        }

        /// <summary>
        /// Deletes the files saved before the histories were enabled or disabled, so that old data is not loaded after the setting is restored.
        /// </summary>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public async Task DeletePreviousFiles()
        {
            if (this.rawFiler == null)
            {
                return;
            }

            if (this.crystalFiler.HasHistoryFiles)
            {
                if (this.HasPlainFile &&
                    (await this.rawFiler.DeleteAsync(this.GetFilePath()).ConfigureAwait(false)).IsSuccess())
                {
                    this.HasPlainFile = false;
                }
            }
            else if ((await this.ListData().ConfigureAwait(false)).IsSuccess())
            {
                await this.DeleteWhere(static x => true).ConfigureAwait(false);
            }
        }

        internal Waypoint[] GetWaypoints()
        {
            using (this.lockObject.EnterScope())
            {
                return this.waypoints == null ? Array.Empty<Waypoint>() : this.waypoints.ToArray();
            }
        }

        internal async Task<CrystalMemoryOwnerResult> LoadWaypoint(Waypoint waypoint)
        {
            if (this.rawFiler is null)
            {
                return new(CrystalResult.NotPrepared);
            }

            var path = this.GetFilePath(waypoint);
            var result = await this.rawFiler.ReadAsync(path, 0, -1).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return result;
            }

            if (FarmHash.Hash64(result.Data.Memory.Span) != waypoint.Hash)
            {
                result.Return();
                return new(CrystalResult.CorruptedData);
            }

            // Success
            return result;
        }

        private async Task<CrystalResult> DeleteWhere(Func<Waypoint, bool> predicate)
        {
            Waypoint[] array;
            using (this.lockObject.EnterScope())
            {
                if (this.waypoints is null)
                {
                    return CrystalResult.Success;
                }

                array = this.waypoints.Where(predicate).ToArray();
            }

            foreach (var x in array)
            {
                var result = await this.Delete(x).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    return result;
                }
            }

            return CrystalResult.Success;
        }

        private async Task<bool> IsDirectory(string path)
        {
            var fileName = StorageHelper.PathToDirectoryAndFile(path).File;
            var (_, list) = await this.rawFiler!.TryListAsync(path).ConfigureAwait(false);
            foreach (var x in list)
            {
                if (!x.IsFile && StorageHelper.PathToDirectoryAndFile(x.Path).File == fileName)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsPlainFile(ReadOnlySpan<char> path)
        {// The listed paths may be normalized, so only the file name is compared.
            if (!path.EndsWith(this.extension, StringComparison.Ordinal))
            {
                return false;
            }

            path = path[..^this.extension.Length];
            var fileName = this.prefixFileName.AsSpan(0, this.prefixFileName.Length - 1); // "File." -> "File"
            return path.EndsWith(fileName, StringComparison.Ordinal) &&
                (path.Length == fileName.Length || StorageHelper.IsSeparator(path[^(fileName.Length + 1)]));
        }

        private string GetFilePath()
        {
            return this.filePath;
        }

        private string GetFilePath(Waypoint waypoint)
        {
            return $"{this.prefix}{waypoint.ToBase32()}{this.extension}";
        }

        private void TryDeleteWaypoint(Waypoint waypoint)
        {
            using (this.lockObject.EnterScope())
            {
                if (this.waypoints is { } waypoints)
                {
                    waypoints.Remove(waypoint);
                }
            }
        }

        private Waypoint[] GetReverseWaypointArray()
        {
            using (this.lockObject.EnterScope())
            {
                if (this.waypoints == null)
                {
                    return Array.Empty<Waypoint>();
                }

                return this.waypoints.Reverse().ToArray();
            }
        }
    }

    #region PropertyAndField

    /// <summary>
    /// Gets the control.
    /// </summary>
    public CrystalControl CrystalControl { get; }

    private readonly ILogger logger;
    private CrystalConfiguration configuration;
    private Output? main;
    private Output? backup;
    private bool hasPreviousFiles; // Whether the data was loaded from the files saved before the histories were enabled or disabled.

    /// <summary>
    /// Gets a value indicating whether each save writes a new file, see <see cref="CrystalConfiguration.NumberOfHistoryFiles"/>.
    /// </summary>
    public bool HasHistoryFiles => this.configuration.HasHistoryFiles;

    internal Output? Main => this.main;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalFiler"/> class.
    /// </summary>
    /// <param name="crystalControl">The control.</param>
    public CrystalFiler(CrystalControl crystalControl)
    {
        this.CrystalControl = crystalControl;
        this.configuration = CrystalConfiguration.Default;
        this.logger = this.CrystalControl.LogUnit.RootLogService.GetLogger<CrystalFiler>();
    }

    /// <summary>
    /// Checks the locations of the main file and the backup, and lists the existing snapshots. Call it before the other methods.
    /// </summary>
    /// <param name="param">The context of the preparation.</param>
    /// <param name="configuration">The settings of the crystal.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the first failure.</returns>
    public async Task<CrystalResult> PrepareAndCheck(PrepareParam param, CrystalConfiguration configuration)
    {
        this.configuration = configuration;

        // Output
        this.main ??= new(this, this.configuration.FileConfiguration);
        var result = await this.main.PrepareAndCheck(param, this.configuration).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        if (this.configuration.BackupFileConfiguration != null)
        {
            this.backup ??= new(this, this.configuration.BackupFileConfiguration);
            result = await this.backup.PrepareAndCheck(param, this.configuration).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        if (this.HasHistoryFiles)
        {// List data
            result = await this.main.ListData().ConfigureAwait(false);
            if (result.IsSuccess() && this.backup is not null)
            {
                result = await this.backup.ListData().ConfigureAwait(false);
            }
        }

        return result;
    }

    /// <summary>
    /// Writes a snapshot to the main file and the backup.
    /// </summary>
    /// <param name="rentedMemory">The serialized data. The caller keeps its reference.</param>
    /// <param name="waypoint">The journal position and the hash of the data, which become a part of the file name.</param>
    /// <returns><see cref="CrystalResult.Success"/> if both files were written; otherwise, the reason of the first failure.</returns>
    public async Task<CrystalResult> Save(BytePool.RentedReadOnlyMemory rentedMemory, Waypoint waypoint)
    {
        if (this.main is null)
        {
            return CrystalResult.NotPrepared;
        }

        var result = await this.main.Save(rentedMemory, waypoint).ConfigureAwait(false);
        if (this.backup is not null)
        {
            var backupResult = await this.backup.Save(rentedMemory, waypoint).ConfigureAwait(false);
            if (result.IsSuccess())
            {
                result = backupResult;
            }
        }

        if (this.hasPreviousFiles && result.IsSuccess())
        {
            this.hasPreviousFiles = false;
            await this.main.DeletePreviousFiles().ConfigureAwait(false);
            if (this.backup is not null)
            {
                await this.backup.DeletePreviousFiles().ConfigureAwait(false);
            }
        }

        return result;
    }

    /// <summary>
    /// Deletes the oldest snapshots, so that <see cref="CrystalConfiguration.NumberOfHistoryFiles"/> files are left.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the first failure.</returns>
    public async Task<CrystalResult> LimitNumberOfFiles()
    {
        if (this.main is null)
        {
            return CrystalResult.NotPrepared;
        }

        var result = await this.main.LimitNumberOfFiles().ConfigureAwait(false);
        if (this.backup is not null)
        {
            var backupResult = await this.backup.LimitNumberOfFiles().ConfigureAwait(false);
            if (result.IsSuccess())
            {
                result = backupResult;
            }
        }

        return result;
    }

    /// <summary>
    /// Loads the latest valid snapshot from the main file or the backup.
    /// </summary>
    /// <typeparam name="TData">The data type.</typeparam>
    /// <param name="param">The context of the preparation, including the query that is asked if the backup is newer.</param>
    /// <param name="formatHint">The format that is tried first. The other format is tried afterwards.</param>
    /// <param name="singletonData">An existing object that receives the data, or <see langword="null"/> to create a new one.</param>
    /// <returns>The result with the data, its waypoint, and the path of the loaded file.</returns>
    /// <remarks><b>Snapshots that are damaged or cannot be deserialized are deleted.</b> A loaded backup is copied to the main location.</remarks>
    public async Task<(CrystalObjectResult<TData> Result, Waypoint Waypoint, string Path)> LoadLatest<TData>(PrepareParam param, SaveFormat formatHint, TData? singletonData)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var result = await this.LoadLatestInternal(param, formatHint, singletonData).ConfigureAwait(false);
        this.hasPreviousFiles = result.Result.IsSuccess && result.Waypoint.IsValid != this.HasHistoryFiles;
        return result;
    }

    /// <summary>
    /// Deletes all snapshots of the main file and the backup.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the first failure.</returns>
    public async Task<CrystalResult> DeleteAll()
    {
        if (this.main is null)
        {
            return CrystalResult.NotPrepared;
        }

        var result = await this.main.DeleteAll().ConfigureAwait(false);
        if (this.backup is not null)
        {
            var backupResult = await this.backup.DeleteAll().ConfigureAwait(false);
            if (result.IsSuccess())
            {
                result = backupResult;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the latest waypoint among the primary and backup snapshots.
    /// </summary>
    /// <returns>The latest waypoint, or an invalid waypoint if there is no snapshot.</returns>
    internal Waypoint GetLatestWaypoint()
    {
        var waypoint = this.main is null ? Waypoint.Invalid : this.main.GetLatestWaypoint();
        if (this.backup is not null && this.backup.GetLatestWaypoint() is var backupWaypoint && backupWaypoint > waypoint)
        {
            waypoint = backupWaypoint;
        }

        return waypoint;
    }

    /// <summary>
    /// Deletes the snapshots that would be loaded instead of the specified one.
    /// </summary>
    /// <param name="waypoint">The snapshot of the latest data.</param>
    /// <returns>The first deletion failure, or success.</returns>
    internal async Task<CrystalResult> DeleteAfter(Waypoint waypoint)
    {
        var result = this.main is null ? CrystalResult.Success : await this.main.DeleteAfter(waypoint).ConfigureAwait(false);
        if (result.IsSuccess() && this.backup is not null)
        {
            result = await this.backup.DeleteAfter(waypoint).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<(CrystalObjectResult<TData> Result, Waypoint Waypoint, string Path)> LoadLatestInternal<TData>(PrepareParam param, SaveFormat formatHint, TData? singletonData)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        if (this.main is null)
        {
            return (new(CrystalResult.NotPrepared), Waypoint.Invalid, string.Empty);
        }

        var useLaterBackup = this.HasHistoryFiles; // Protected
        if (this.HasHistoryFiles && this.backup is not null)
        {
            var mainLatest = this.main.GetLatestWaypoint();
            var backupLatest = this.backup.GetLatestWaypoint();
            if (backupLatest > mainLatest)
            {// Backup ahead
                var resultBackup = await this.backup.LoadLatest<TData>(param, formatHint, singletonData).ConfigureAwait(false);
                if (resultBackup.Result.IsSuccess)
                {
                    if (await param.Query.LoadBackup(resultBackup.Path).ConfigureAwait(false) == UserInterface.YesOrNo.Yes)
                    {
                        await RestoreMain(resultBackup.Waypoint, resultBackup.Path).ConfigureAwait(false);
                        return resultBackup;
                    }

                    useLaterBackup = false;
                }
            }
        }

        var result = await this.main.LoadLatest<TData>(param, formatHint, singletonData).ConfigureAwait(false);
        if (this.backup is null)
        {
            return result;
        }

        if (result.Result.IsFailure ||
            (useLaterBackup && this.backup.GetLatestWaypoint() > result.Waypoint))
        {// Load backup (the latest snapshots of Main are missing or invalid)
            var resultBackup = await this.backup.LoadLatest<TData>(param, formatHint, singletonData, result.Waypoint).ConfigureAwait(false);
            if (resultBackup.Result.IsSuccess)
            {// Backup restored
                await RestoreMain(resultBackup.Waypoint, resultBackup.Path).ConfigureAwait(false);
                return resultBackup;
            }
            else if (result.Result.IsFailure && !result.Result.Result.IsUnreadable())
            {
                return resultBackup;
            }
        }

        return result;

        async Task RestoreMain(Waypoint waypoint, string path)
        {// Save the loaded backup also to Main.
            await this.backup.CopyTo(this.main, waypoint).ConfigureAwait(false);
            this.logger.GetWriter(LogLevel.Warning)?.Write(string.Format(HashedString.Get(CrystalDataHashed.CrystalFiler.BackupLoaded), path));
        }
    }
}
