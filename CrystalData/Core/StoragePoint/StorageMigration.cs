// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using CrystalData.Internal;

namespace CrystalData;

/// <summary>
/// Protects the data that is moved from its parent to a storage, e.g. because a storage has been added to the configuration of a crystal.<br/>
/// The saved parent contains the only copy of the data, so it must not be replaced before the data can be restored from the storage and the journal.
/// </summary>
/// <remarks>
/// The data is recorded in the journal or written to a file as soon as it is moved, see <see cref="StorageObject.RecordInlineData(bool)"/>.<br/>
/// A crystal is saved after <see cref="Save(int, CancellationToken)"/>, and a storage file that can refer to the data after <see cref="WaitForFiles(int, CancellationToken)"/>.<br/>
/// The journal does not wait for the files. The new location of the data is recorded for the parent after the file has been written, see <see cref="StorageObject.RecordPointId(IStructuralObject)"/>,
/// and an object whose file was not written is deleted after a crash. Only if a parent with such an object is recorded itself, the journal is saved later, see <see cref="StorageControl.HoldJournal(StorageObject)"/>.
/// </remarks>
internal sealed class StorageMigration
{
    private const int MaxConcurrentWrites = 8; // A crystal can contain many points, and an operation that waits too long in the queue of the filer fails with a timeout.

    /// <summary>
    /// Represents the first file of moved data.
    /// </summary>
    /// <param name="storageId">The location of the file.</param>
    /// <param name="data">The serialized data.</param>
    /// <param name="numberOfFailures">The value of <see cref="NumberOfFailures"/> before the serialization, or <see langword="null"/> if the data does not depend on other files.</param>
    internal sealed class MovedFile(StorageId storageId, BytePool.RentedReadOnlyMemory data, int? numberOfFailures)
    {
        public StorageId StorageId { get; } = storageId;

        public BytePool.RentedReadOnlyMemory Data { get; } = data;

        public int? NumberOfFailures { get; } = numberOfFailures;

        public StorageObject? StorageObject { get; set; }

        public bool? IsWritten { get; set; } // Lock:StorageControl Null until the operation has ended.

        public TaskCompletionSource? Completion { get; set; } // Lock:StorageControl Null unless the file is waited for.
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the number of times that the data of some objects could not be written. The objects then depend on their parents again, and the data is written again when the parent is serialized.<br/>
    /// Obtain it before a parent is serialized, and pass it to <see cref="WaitForFiles(int, CancellationToken)"/> or <see cref="Save(int, CancellationToken)"/>.
    /// </summary>
    public int NumberOfFailures => Volatile.Read(ref this.numberOfFailures);

    /// <summary>
    /// Gets the number of files that have been added. If it changes while data is being serialized, the data can contain points whose files are being written.
    /// </summary>
    public int NumberOfFiles => Volatile.Read(ref this.numberOfFiles);

    private readonly StorageMap storageMap;
    private readonly Queue<MovedFile> filesToWrite = new(); // Lock:StorageControl
    private readonly Queue<MovedFile> unfinishedFiles = new(); // Lock:StorageControl The files are completed in this order, since the data in a file can refer to objects whose files were added before.
    private MovedFile? lastFile; // Lock:StorageControl The last file in unfinishedFiles.
    private bool isCompleting; // Lock:StorageControl Whether a thread is processing unfinishedFiles.
    private bool hasDependentFiles; // Lock:StorageControl Whether files that depend on other files have been added since the last failure.
    private int numberOfWriters; // Lock:StorageControl
    private int numberOfFiles; // Lock:StorageControl (write)
    private int numberOfFailures; // Lock:StorageControl (write)
    private long numberOfMoves; // Lock:StorageControl The number of objects whose data has become restorable without the parent.
    private long numberOfSavedMoves; // Lock:StorageControl The number of moves that are included in the saved journal, or in the saved metadata if there is no journal.

    private Lock lockObject => this.storageMap.StorageControl.LowestLockObject;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageMigration"/> class.
    /// </summary>
    /// <param name="storageMap">The map to which the data is moved.</param>
    public StorageMigration(StorageMap storageMap)
    {
        this.storageMap = storageMap;
    }

    /// <summary>
    /// Creates the first file of moved data. Pass it to <see cref="AddFile"/> or <see cref="DiscardFile"/>.
    /// </summary>
    /// <param name="data">The serialized data, or empty if it could not be serialized, e.g. because it is being changed.</param>
    /// <param name="journalPosition">The journal position before the serialization.</param>
    /// <param name="numberOfFailures">The value of <see cref="NumberOfFailures"/> before the serialization if the data can contain other points, whose data must be written before the data refers to them.</param>
    /// <returns>The file, or <see langword="null"/> after a failure.</returns>
    public MovedFile? CreateFile(BytePool.RentedMemory data, ulong journalPosition, int? numberOfFailures = default)
    {
        var fileId = data.IsEmpty ? 0 : this.storageMap.Storage.ReserveFile(data.Memory.Length);
        if (fileId == 0)
        {
            using (this.lockObject.EnterScope())
            {
                this.numberOfFailures++;
            }

            return default;
        }

        // The rented memory can be much larger than the data, and many files can wait.
        return new(new(journalPosition, fileId, FarmHash.Hash64(data.Span)), BytePool.RentedReadOnlyMemory.CreateFrom(data.Span.ToArray()), numberOfFailures);
    }

    /// <summary>
    /// Starts to write a file. The caller must hold the StorageControl lock, and have set the location of the file.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="storageObject">The object that refers to the file.</param>
    public void AddFile(MovedFile file, StorageObject storageObject)
    {
        file.StorageObject = storageObject;
        this.filesToWrite.Enqueue(file);
        this.unfinishedFiles.Enqueue(file);
        this.lastFile = file;
        this.hasDependentFiles |= file.NumberOfFailures is not null;
        Volatile.Write(ref this.numberOfFiles, this.numberOfFiles + 1);
        if (this.numberOfWriters < MaxConcurrentWrites)
        {
            this.numberOfWriters++;
            _ = Task.Run(this.WriteFiles);
        }
    }

    /// <summary>
    /// Discards a file that is not necessary, because another thread has moved the data.
    /// </summary>
    /// <param name="file">The file.</param>
    public void DiscardFile(MovedFile file)
        => this.storageMap.Storage.DeleteObsoleteFile(file.StorageId.FileId);

    /// <summary>
    /// Reports that the data of an object can be restored without its parent. The caller must hold the StorageControl lock.
    /// </summary>
    public void ReportMove()
        => this.numberOfMoves++;

    /// <summary>
    /// Waits until the files of the moved data have been written.
    /// </summary>
    /// <param name="numberOfFailures">The value of <see cref="NumberOfFailures"/> before the parent was serialized.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or a failure if the parent must not be saved, because some data can only be restored from its previous version.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<CrystalResult> WaitForFiles(int numberOfFailures, CancellationToken cancellationToken)
    {
        if (this.GetTask() is { } task)
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return this.NumberOfFailures == numberOfFailures ? CrystalResult.Success : CrystalResult.FileOperationError;
    }

    /// <summary>
    /// Gets a task that ends when all files that have been added until now have been written, or have failed.
    /// </summary>
    /// <returns>The task, or <see langword="null"/> if there are no such files.</returns>
    public Task? GetTask()
    {
        using (this.lockObject.EnterScope())
        {
            return this.lastFile is { } file ? (file.Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : default;
        }
    }

    /// <summary>
    /// Makes sure that the moved data can be restored without the previous snapshot of its crystal.
    /// </summary>
    /// <param name="numberOfFailures">The value of <see cref="NumberOfFailures"/> before the crystal was serialized.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or a failure if the previous snapshot must be kept.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async Task<CrystalResult> Save(int numberOfFailures, CancellationToken cancellationToken)
    {
        long numberOfMoves;
        bool isSaved;
        using (this.lockObject.EnterScope())
        {
            numberOfMoves = this.numberOfMoves;
            isSaved = numberOfMoves == this.numberOfSavedMoves;
        }

        var result = await this.WaitForFiles(numberOfFailures, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure() || isSaved)
        {
            return result;
        }

        var journal = this.storageMap.Journal;
        if (journal is null || this.storageMap.CrystalObject is not { } crystalObject || !await crystalObject.WaitForFirstSnapshot().ConfigureAwait(false))
        {// The files are found with the metadata. The records in the journal can only be applied to a snapshot of the metadata.
            StoreContext.Current = default; // If the metadata is being saved by another thread, wait for it: users cannot lock it.
            result = await this.storageMap.Storage.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
        }

        if (journal is not null && result.IsSuccess())
        {
            result = await journal.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
        }

        if (result.IsSuccess())
        {
            using (this.lockObject.EnterScope())
            {
                this.numberOfSavedMoves = Math.Max(this.numberOfSavedMoves, numberOfMoves);
            }
        }

        return result;
    }

    private async Task WriteFiles()
    {
        while (this.TryGetFile(out var file))
        {
            var isWritten = false;
            try
            {
                var fileId = file.StorageId.FileId;
                isWritten = (await this.storageMap.Storage.PutAsync(ref fileId, file.Data).ConfigureAwait(false)).IsSuccess();
                if (fileId != file.StorageId.FileId)
                {// The data has been deleted in the meantime, so a new file was created.
                    this.storageMap.Storage.DeleteObsoleteFile(fileId);
                }
            }
            catch (Exception ex)
            {// Continue, since the other files are waited for.
                this.storageMap.StorageControl.Logger?.GetWriter(LogLevel.Error)?.Write(ex.Message);
            }

            this.CompleteFiles(file, isWritten);
        }
    }

    private bool TryGetFile([NotNullWhen(true)] out MovedFile? file)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.filesToWrite.TryDequeue(out file))
            {
                return true;
            }

            this.numberOfWriters--;
            return false;
        }
    }

    /// <summary>
    /// Completes the files that have been written, and that do not follow an unfinished file.
    /// </summary>
    /// <param name="writtenFile">The file whose operation has ended.</param>
    /// <param name="isWritten">Whether the file has been written.</param>
    private void CompleteFiles(MovedFile writtenFile, bool isWritten)
    {
        using (this.lockObject.EnterScope())
        {
            writtenFile.IsWritten = isWritten;
            if (this.isCompleting)
            {// Another thread continues with this file.
                return;
            }

            this.isCompleting = true;
        }

        while (true)
        {
            MovedFile? file;
            IStructuralObject? storagePoint = default;
            List<MovedFile>? failedFiles = default;
            using (this.lockObject.EnterScope())
            {
                if (!this.unfinishedFiles.TryPeek(out file) || file.IsWritten is null)
                {
                    this.isCompleting = false;
                    return;
                }

                this.unfinishedFiles.Dequeue();
                if (this.lastFile == file)
                {
                    this.lastFile = default;
                }

                if (file.StorageObject!.storageId0.FileId != file.StorageId.FileId)
                {// Deleted, or saved again.
                }
                else if (file.IsWritten == true && (file.NumberOfFailures is null || file.NumberOfFailures == this.numberOfFailures))
                {
                    storagePoint = this.CompleteFile(file.StorageObject);
                }
                else
                {
                    failedFiles = this.RemoveFiles(file);
                }
            }

            try
            {
                if (failedFiles is not null)
                {
                    foreach (var x in failedFiles)
                    {
                        this.storageMap.Storage.DeleteObsoleteFile(x.StorageId.FileId);
                        this.storageMap.StorageControl.AddToSaveQueue(x.StorageObject!, true);
                    }
                }
                else if (storagePoint is not null)
                {
                    file.StorageObject.RecordPointId(storagePoint);
                }
            }
            catch (Exception ex)
            {// Continue, since the other files are waited for.
                this.storageMap.StorageControl.Logger?.GetWriter(LogLevel.Error)?.Write(ex.Message);
            }

            file.Completion?.SetResult(); // It is not created any more, since the file has been removed.
        }
    }

    /// <summary>
    /// Makes an object independent of its parent, because its file has been written.
    /// </summary>
    /// <returns>The storage point whose identifier must be recorded, or <see langword="null"/>.</returns>
    private IStructuralObject? CompleteFile(StorageObject storageObject)
    {// Lock:StorageControl
        storageObject.SetFirstFilePending(false);
        storageObject.AddStorageJournal();
        return this.storageMap.StorageControl.CompleteMoveInternal(storageObject);
    }

    /// <summary>
    /// Makes an object depend on its parent again, because its file could not be written. The unfinished files that can refer to this object are discarded at the same time: if this was done one after another, each of them would be another failure for the files that are added in the meantime.
    /// </summary>
    /// <returns>The files that are not necessary any more. Their objects must be saved again.</returns>
    private List<MovedFile> RemoveFiles(MovedFile failedFile)
    {// Lock:StorageControl
        List<MovedFile> files = [failedFile,];
        if (this.hasDependentFiles)
        {
            this.hasDependentFiles = false;
            foreach (var x in this.unfinishedFiles)
            {
                if (x.NumberOfFailures is not null && x.StorageObject!.storageId0.FileId == x.StorageId.FileId)
                {
                    files.Add(x);
                }
            }
        }

        foreach (var x in files)
        {
            x.StorageObject!.SetFirstFilePending(false);
            x.StorageObject.RemoveLatestStorage(); // The object has no other file.
            x.StorageObject.SetRestorable(false);
        }

        this.numberOfFailures++;
        return files;
    }
}
