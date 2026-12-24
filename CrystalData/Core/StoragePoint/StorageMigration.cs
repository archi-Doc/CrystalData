// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Arc;
using CrystalData.Internal;

namespace CrystalData;

/// <summary>
/// Protects the data that is moved from its parent to a storage, e.g. because a storage has been added to the configuration of a crystal.<br/>
/// The saved parent contains the only copy of the data, so it must not be replaced before the data can be restored from the storage and the journal.
/// </summary>
/// <remarks>
/// The data is recorded in the journal or written to a file as soon as it is moved, see <see cref="StorageObject.RecordInlineData(bool)"/>.<br/>
/// A crystal is saved after <see cref="Save(int, CancellationToken)"/>. A storage file and the journal, which can also refer to the data, are saved after the files have been written.
/// </remarks>
internal sealed class StorageMigration
{
    private const int MaxConcurrentWrites = 8; // A crystal can contain many points, and an operation that waits too long in the queue of the filer fails with a timeout.

    /// <summary>
    /// Represents the first file of moved data.
    /// </summary>
    /// <param name="storageId">The location of the file.</param>
    /// <param name="data">The serialized data.</param>
    internal sealed class MovedFile(StorageId storageId, BytePool.RentedReadOnlyMemory data)
    {
        public StorageId StorageId { get; } = storageId;

        public BytePool.RentedReadOnlyMemory Data { get; } = data;

        public StorageObject? StorageObject { get; set; }
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the number of times that the data of an object could not be written. The object then depends on its parent again, and the data is written again when the parent is serialized.<br/>
    /// Obtain it before a parent is serialized, and pass it to <see cref="WaitForFiles(int, CancellationToken)"/> or <see cref="Save(int, CancellationToken)"/>.
    /// </summary>
    public int NumberOfFailures => Volatile.Read(ref this.numberOfFailures);

    private readonly StorageMap storageMap;
    private readonly Queue<MovedFile> filesToWrite = new(); // Lock:StorageControl
    private int numberOfWriters; // Lock:StorageControl
    private TaskCompletionSource? writing; // Lock:StorageControl It ends when all files have been written or have failed (null if there are none).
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
    /// <returns>The file, or <see langword="null"/> after a failure.</returns>
    public MovedFile? CreateFile(BytePool.RentedMemory data, ulong journalPosition)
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
        return new(new(journalPosition, fileId, FarmHash.Hash64(data.Span)), BytePool.RentedReadOnlyMemory.CreateFrom(data.Span.ToArray()));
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
        this.writing ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    /// Waits until the files of the moved data have been written, regardless of the results.
    /// </summary>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <returns>A task that represents the operation.</returns>
    public Task WaitForFiles(TimeSpan timeout)
        => this.GetTask()?.WaitAsync(timeout) ?? Task.CompletedTask;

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

    private Task? GetTask()
    {
        using (this.lockObject.EnterScope())
        {
            return this.writing?.Task;
        }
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

            if (!isWritten)
            {
                this.RemoveFile(file);
            }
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
            if (this.numberOfWriters == 0)
            {
                this.writing?.SetResult();
                this.writing = default;
            }

            return false;
        }
    }

    /// <summary>
    /// Makes an object depend on its parent again, because its file could not be written.
    /// </summary>
    private void RemoveFile(MovedFile file)
    {
        var storageControl = this.storageMap.StorageControl;
        var storageObject = file.StorageObject!;
        using (this.lockObject.EnterScope())
        {
            if (storageObject.storageId0.FileId != file.StorageId.FileId)
            {// Deleted, or saved again.
                return;
            }

            storageObject.RemoveLatestStorage();
            if (!storageObject.storageId0.IsValid)
            {
                storageObject.SetRestorable(false);
                this.numberOfFailures++;
            }
        }

        this.storageMap.Storage.DeleteObsoleteFile(file.StorageId.FileId);
        storageControl.AddToSaveQueue(storageObject, true);
    }
}
