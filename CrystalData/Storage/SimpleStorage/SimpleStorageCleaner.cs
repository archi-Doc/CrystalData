// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Text;
using CrystalData.Filer;

namespace CrystalData.Storage;

/// <summary>
/// Deletes the files that a crash has left in the directory.
/// </summary>
internal partial class SimpleStorage
{
    private const string KeepFilename = "KeepUnlistedFiles.txt";
    private const string KeepText = """
        The metadata of this storage has been lost or damaged, so the directory can contain files that are not listed in it.
        CrystalData does not delete such files as long as this file exists.
        If you do not need them, delete this file (also in the backup directory): unlisted files are then deleted after the next crash.
        """;

    private const int NumberOfDirectories = 256;
    private const int DirectoryNameLength = 2;
    private const int FilenameLength = 6;

    private volatile bool keepsUnlistedFiles;
    private Cleaner? cleaner;

    /// <summary>
    /// Deletes a part of the files that are not listed in the metadata. A crash leaves such a file if it occurs between writing the file and saving its record in the journal.
    /// </summary>
    /// <param name="duration">The time after which the method returns, and continues at the next call.</param>
    /// <returns><see langword="true"/> if there is nothing left to do; <see langword="false"/> to call the method again later.</returns>
    internal async Task<bool> DeleteUnlistedFiles(TimeSpan duration)
    {
        if (!this.IsReplayed)
        {// Some records in the journal cannot be read at present.
            return false;
        }

        this.cleaner ??= new(this);
        var completed = true;
        try
        {
            completed = await this.cleaner.Process(duration).ConfigureAwait(false);
            return completed;
        }
        finally
        {
            if (completed)
            {
                this.cleaner = null;
            }
        }
    }

    /// <summary>
    /// Reads the last part of a path that was created by <see cref="FileToPath(string, uint)"/>.
    /// </summary>
    private static bool TryParseName(ReadOnlySpan<char> path, int length, out uint number)
    {
        number = 0;
        path = path.TrimEnd("/\\");
        path = path[(path.LastIndexOfAny('/', '\\') + 1)..];
        if (path.Length != length)
        {
            return false;
        }

        foreach (var x in path)
        {
            if (!char.IsAsciiHexDigitLower(x))
            {
                return false;
            }

            number = (number << 4) | (uint)(x <= '9' ? x - '0' : x - 'a' + 10);
        }

        return true;
    }

    /// <summary>
    /// Prevents the files that are not listed in the metadata from being deleted, since they may contain lost data. A file in the directory informs the next sessions.
    /// </summary>
    private async Task KeepUnlistedFiles()
    {
        if (this.keepsUnlistedFiles || this.mainFiler is not { } filer)
        {
            return;
        }

        this.keepsUnlistedFiles = true;
        if (!await this.HasDataFiles(filer, this.directory).ConfigureAwait(false) &&
            (this.backupFiler is null || !await this.HasDataFiles(this.backupFiler, this.backupDirectory).ConfigureAwait(false)))
        {// New storage. If only the main directory has been lost, the latest data can be in the backup.
            return;
        }

        var data = BytePool.RentedReadOnlyMemory.CreateFrom(Encoding.UTF8.GetBytes(KeepText));
        this.backupFiler?.WriteAndForget(this.BackupFile(KeepFilename), 0, data);
        var result = await filer.WriteAsync(this.MainFile(KeepFilename), 0, data, this.timeout).ConfigureAwait(false);
        this.crystalControl.Logger.GetWriter(result.IsSuccess() ? LogLevel.Warning : LogLevel.Error)?.Write(CrystalDataHashed.StorageControl.UnlistedFilesKept, this.directory);
    }

    /// <summary>
    /// Determines whether a directory contains files with data, or cannot be listed.
    /// </summary>
    private async Task<bool> HasDataFiles(IFiler filer, string baseDirectory)
    {
        if (await this.ListDirectories(filer, baseDirectory).ConfigureAwait(false) is not { } directories)
        {
            return true;
        }

        for (var i = 0; i < NumberOfDirectories; i++)
        {
            if (directories[i] &&
                await this.ListFiles(filer, baseDirectory, i).ConfigureAwait(false) is not { Count: 0, })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the directories of the data files, whose names are the first byte of the file numbers.
    /// </summary>
    /// <returns>Whether each directory may exist, or <see langword="null"/> if the base directory cannot be listed.</returns>
    private async Task<bool[]?> ListDirectories(IFiler filer, string baseDirectory)
    {
        var directories = new bool[NumberOfDirectories];
        var (result, list) = await filer.TryListAsync(baseDirectory, this.timeout).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return default;
        }

        foreach (var x in list)
        {
            if (x.IsDirectory && TryParseName(x.Path, DirectoryNameLength, out var number))
            {
                directories[number] = true;
            }
        }

        return directories;
    }

    /// <summary>
    /// Gets the data files in one of the directories.
    /// </summary>
    /// <returns>The numbers of the files and the times when they were written, or <see langword="null"/> if the directory cannot be listed.</returns>
    private async Task<Dictionary<uint, DateTime>?> ListFiles(IFiler filer, string baseDirectory, int directoryNumber)
    {
        var path = $"{baseDirectory}{directoryNumber:x2}/";
        var (result, list) = await filer.TryListAsync(path, this.timeout).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return default;
        }

        var files = new Dictionary<uint, DateTime>(list.Count);
        foreach (var x in list)
        {
            if (x.IsFile && TryParseName(x.Path, FilenameLength, out var number))
            {
                files[((uint)directoryNumber << 24) | number] = x.LastWriteTime;
            }
        }

        return files;
    }

    /// <summary>
    /// Finds and deletes the unlisted files step by step. Nothing is deleted before the whole directory has been listed, and all files in the metadata have been found.
    /// </summary>
    private sealed class Cleaner(SimpleStorage storage)
    {
        private const int DeletionsPerStep = 1_000;

        #region FieldAndProperty

        private readonly HashSet<uint> unlistedFiles = new();
        private readonly HashSet<uint> missingFiles = new();
        private readonly DateTime timeLimit = GetTimeLimit(storage.crystalControl);
        private bool[]? directories;
        private bool[]? backupDirectories;
        private uint[] referencedFiles = [];
        private int referencedIndex;
        private int directoryNumber;
        private uint[]? filesToDelete;
        private int deletedIndex;

        #endregion

        public async Task<bool> Process(TimeSpan duration)
        {
            var timestamp = Stopwatch.GetTimestamp();
            if (storage.mainFiler is not { } filer ||
                (this.directories is null && !await this.Prepare(filer).ConfigureAwait(false)))
            {
                return true;
            }

            while (this.directoryNumber < NumberOfDirectories)
            {
                if (storage.keepsUnlistedFiles ||
                    !await this.ExamineDirectory(filer).ConfigureAwait(false))
                {
                    return true;
                }

                this.directoryNumber++;
                if (Stopwatch.GetElapsedTime(timestamp) >= duration)
                {
                    return false;
                }
            }

            this.filesToDelete ??= await this.GetFilesToDelete().ConfigureAwait(false);
            for (var i = 0; i < DeletionsPerStep && this.deletedIndex < this.filesToDelete.Length; i++)
            {
                if (storage.keepsUnlistedFiles)
                {
                    return true;
                }

                storage.DeleteUnlistedFile(filer, this.filesToDelete[this.deletedIndex++]);
            }

            if (this.deletedIndex < this.filesToDelete.Length)
            {
                return false;
            }
            else if (this.deletedIndex > 0)
            {
                storage.crystalControl.Logger.GetWriter(LogLevel.Information)?.Write(CrystalDataHashed.StorageControl.UnlistedFilesDeleted, storage.directory, this.deletedIndex);
            }

            return true;
        }

        /// <summary>
        /// Gets the time before which a file must have been written to be deleted.<br/>
        /// If another process still uses the storage by mistake, its latest files are not listed in the metadata of this process. They must not be deleted.
        /// </summary>
        private static DateTime GetTimeLimit(CrystalControl crystalControl)
        {
            var seconds = 60d + crystalControl.DefaultSaveDelaySeconds;
            if (crystalControl.JournalConfiguration is SimpleJournalConfiguration journalConfiguration)
            {
                seconds += journalConfiguration.SaveIntervalInMilliseconds / 1000d;
            }

            return crystalControl.StartTime.AddSeconds(-seconds);
        }

        private async Task<bool> Prepare(IFiler filer)
        {
            if (await this.HasKeepFile(filer, storage.MainFile(KeepFilename)).ConfigureAwait(false) ||
                (storage.backupFiler is not null && await this.HasKeepFile(storage.backupFiler, storage.BackupFile(KeepFilename)).ConfigureAwait(false)))
            {// The backup is examined, too, and the main directory may have been lost.
                return false;
            }

            // The references are obtained first, so that all of these files exist when the directories are listed.
            this.referencedFiles = storage.storageMap.GetReferencedFiles();
            Array.Sort(this.referencedFiles);
            this.directories = await storage.ListDirectories(filer, storage.directory).ConfigureAwait(false);
            if (this.directories is null || storage.backupFiler is null)
            {
                return this.directories is not null;
            }

            this.backupDirectories = await storage.ListDirectories(storage.backupFiler, storage.backupDirectory).ConfigureAwait(false);
            return this.backupDirectories is not null;
        }

        /// <summary>
        /// Determines whether the file exists, or cannot be listed.
        /// </summary>
        private async Task<bool> HasKeepFile(IFiler filer, string path)
        {
            var (result, list) = await filer.TryListAsync(path, storage.timeout).ConfigureAwait(false);
            return result.IsFailure() || list.Count > 0;
        }

        private async Task<bool> ExamineDirectory(IFiler filer)
        {
            Dictionary<uint, DateTime>? files = default;
            if (this.directories![this.directoryNumber])
            {
                files = await storage.ListFiles(filer, storage.directory, this.directoryNumber).ConfigureAwait(false);
                if (files is null)
                {
                    return false;
                }

                this.AddUnlistedFiles(files);
            }

            Dictionary<uint, DateTime>? backupFiles = default;
            if (this.backupDirectories?[this.directoryNumber] == true)
            {// The main file may not have been written, or the main directory may have been lost.
                backupFiles = await storage.ListFiles(storage.backupFiler!, storage.backupDirectory, this.directoryNumber).ConfigureAwait(false);
                if (backupFiles is null)
                {
                    return false;
                }

                this.AddUnlistedFiles(backupFiles);
            }

            for (; this.referencedIndex < this.referencedFiles.Length; this.referencedIndex++)
            {
                var file = this.referencedFiles[this.referencedIndex];
                if ((file >> 24) != this.directoryNumber)
                {
                    break;
                }
                else if (files?.ContainsKey(file) != true && backupFiles?.ContainsKey(file) != true)
                {
                    this.missingFiles.Add(file);
                }
            }

            return true;
        }

        private void AddUnlistedFiles(Dictionary<uint, DateTime> files)
        {
            foreach (var x in files)
            {
                if (x.Value != default && x.Value < this.timeLimit &&
                    storage.storageData?.TryGetValue(x.Key, out _) == false)
                {
                    this.unlistedFiles.Add(x.Key);
                }
            }
        }

        /// <summary>
        /// Checks the result again, since the metadata may have changed while the directories were being listed.
        /// </summary>
        private async Task<uint[]> GetFilesToDelete()
        {
            if (this.missingFiles.Count > 0 &&
                storage.storageMap.GetReferencedFiles(this.missingFiles).Length > 0)
            {// The metadata does not match the files, so the unlisted files may contain the latest data.
                await storage.KeepUnlistedFiles().ConfigureAwait(false);
                return [];
            }

            // A file that is being replaced is moved from the map to the queue of obsolete files, so the map is checked first.
            this.unlistedFiles.ExceptWith(storage.storageMap.GetReferencedFiles(this.unlistedFiles));
            using (storage.obsoleteLock.EnterScope())
            {
                foreach (var x in storage.obsoleteFiles)
                {// Deleted after the journal has been saved.
                    this.unlistedFiles.Remove(x.File);
                }
            }

            return this.unlistedFiles.ToArray();
        }
    }
}
