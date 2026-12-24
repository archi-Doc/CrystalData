// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using CrystalData.Filer;
using Tinyhand.IO;

namespace CrystalData.Journal;

/// <summary>
/// A journal that consists of files in a directory. Configure it with <see cref="CrystalData.SimpleJournalConfiguration"/>; do not create it directly.
/// </summary>
/// <remarks>The files are never deleted automatically.</remarks>
public partial class SimpleJournal : IJournal
{
    /// <summary>
    /// The file extension of a complete journal file.
    /// </summary>
    public const string CompleteSuffix = ".complete";

    /// <summary>
    /// The file extension of a journal file that is merged into a complete file later.
    /// </summary>
    public const string IncompleteSuffix = ".incomplete";

    /// <summary>
    /// The size of the memory buffer in bytes, which is the upper limit of <see cref="SimpleJournalConfiguration.MaxRecordLength"/>.
    /// </summary>
    public const int RecordBufferLength = 1024 * 1024 * 1; // 1MB
    internal const int WaypointRecordLength = 4; // Size(3), JournalType(1)
    private const int MergeThresholdNumber = 100;

    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleJournal"/> class. It is called by <see cref="CrystalControl"/>.
    /// </summary>
    /// <param name="crystalControl">The control.</param>
    /// <param name="configuration">The settings of the journal.</param>
    /// <param name="logger">The logger.</param>
    public SimpleJournal(CrystalControl crystalControl, SimpleJournalConfiguration configuration, ILogger<SimpleJournal> logger)
    {
        this.crystalControl = crystalControl;
        this.SimpleJournalConfiguration = configuration;
        this.MainConfiguration = this.SimpleJournalConfiguration.DirectoryConfiguration;
        this.BackupConfiguration = this.SimpleJournalConfiguration.BackupDirectoryConfiguration;
        this.logger = logger;
    }

    #region PropertyAndField

    /// <summary>
    /// Gets the settings of the journal.
    /// </summary>
    public SimpleJournalConfiguration SimpleJournalConfiguration { get; }

    /// <summary>
    /// Gets the directory of the journal files.
    /// </summary>
    public DirectoryConfiguration MainConfiguration { get; private set; }

    /// <summary>
    /// Gets the directory of the backup, or <see langword="null"/> if there is no backup.
    /// </summary>
    public DirectoryConfiguration? BackupConfiguration { get; private set; }

    Type IPersistable.DataType => typeof(SimpleJournal);

    int IJournal.MaxRecordLength => Math.Min(this.SimpleJournalConfiguration.MaxRecordLength, RecordBufferLength);

    internal ILogger logger { get; private set; }

    private readonly SemaphoreLock storeLock = new();
    private CrystalControl crystalControl;
    private bool prepared;
    private IFiler? rawFiler;
    private IFiler? backupFiler;
    private SimpleJournalTask? task;

    // Record buffer: lockRecordBuffer
    private Lock lockRecordBuffer = new(); // Acquire before lockBooks when both are needed.
    private byte[] recordBuffer = new byte[RecordBufferLength];
    private ulong recordBufferPosition = 1; // JournalPosition
    private int recordBufferLength = 0;

    private int recordBufferRemaining => RecordBufferLength - this.recordBufferLength;

    // Books: lockBooks
    private Lock lockBooks = new();
    private Book.GoshujinClass books = new();
    private int memoryUsage;
    private ulong incompleteSize;

    #endregion

    /// <inheritdoc/>
    public async Task<CrystalResult> Prepare(PrepareParam param)
    {
        if (this.prepared)
        {
            return CrystalResult.Success;
        }

        if (this.rawFiler == null)
        {
            (this.rawFiler, this.MainConfiguration) = this.crystalControl.ResolveFiler(this.MainConfiguration);
            var result = await this.rawFiler.PrepareAndCheck(param, this.MainConfiguration).ConfigureAwait(false);
            if (result != CrystalResult.Success)
            {
                this.rawFiler = null;
                return result;
            }
        }

        if (this.BackupConfiguration is not null &&
            this.backupFiler == null)
        {
            (this.backupFiler, this.BackupConfiguration) = this.crystalControl.ResolveFiler(this.BackupConfiguration);
            var result = await this.backupFiler.PrepareAndCheck(param, this.BackupConfiguration).ConfigureAwait(false);
            if (result != CrystalResult.Success)
            {
                this.backupFiler = null;
                return result;
            }
        }

        // List main books
        var mainList = await this.ListBooks(this.rawFiler, this.MainConfiguration).ConfigureAwait(false);
        if (mainList.Result.IsFailure())
        {// Existing books must not be treated as missing.
            return mainList.Result;
        }

        this.books = mainList.Books;
        this.recordBufferPosition = mainList.Position;

        // Listed books are linked to IncompleteChain without IncompleteLinkAdded(), while deleting them calls IncompleteLinkRemoved().
        this.incompleteSize = 0;
        foreach (var x in this.books.IncompleteChain)
        {
            this.incompleteSize += (ulong)x.Length;
        }

        await this.Merge(false).ConfigureAwait(false);

        if (this.task is null)
        {
            this.task = new(this.crystalControl.Root, this);
            this.task.SendSignal(ExecutionSignal.Start);
        }

        this.logger.GetWriter()?.Write($"Prepared: {this.books.PositionChain.First?.Position} - {this.books.PositionChain.Last?.NextPosition} ({this.books.PositionChain.Count})");

        this.prepared = true;
        return CrystalResult.Success;
    }

    void IJournal.GetWriter(JournalType recordType, out TinyhandWriter writer)
    {
        writer = TinyhandWriter.CreateFromBytePool();
        writer.Advance(3); // Size(0-16MB): byte[3]
        writer.WriteUnsafe(Unsafe.As<JournalType, byte>(ref recordType)); // JournalRecordType: byte
    }

    ulong IJournal.Add(ref TinyhandWriter writer)
    {
        var rentMemory = writer.FlushAndGetRentMemory();
        writer.Dispose();
        try
        {
            var memory = rentMemory.Memory;
            if (memory.Length < 4 || memory.Length > Math.Min(this.SimpleJournalConfiguration.MaxRecordLength, RecordBufferLength))
            {
                // throw new InvalidOperationException($"The maximum length per record is {this.SimpleJournalConfiguration.MaxRecordLength} bytes.");
                this.logger.GetWriter(LogLevel.Error)?.Write($"A record must contain its 4-byte header and fit within {Math.Min(this.SimpleJournalConfiguration.MaxRecordLength, RecordBufferLength)} bytes.");
                return ((IJournal)this).GetCurrentPosition();
            }

            // Size (0-16MB)
            var span = memory.Span;
            var length = memory.Length - 4;
            span[2] = (byte)length;
            span[1] = (byte)(length >> 8);
            span[0] = (byte)(length >> 16);

            using (this.lockRecordBuffer.EnterScope())
            {
                if (this.recordBufferRemaining < span.Length)
                {
                    this.FlushRecordBufferInternal();
                }

                span.CopyTo(this.recordBuffer.AsSpan(this.recordBufferLength));
                this.recordBufferLength += span.Length;
                return this.recordBufferPosition + (ulong)this.recordBufferLength;
            }
        }
        finally
        {
            rentMemory.Return();
        }
    }

    ulong IJournal.AddWaypoint()
    {
        Span<byte> span = stackalloc byte[WaypointRecordLength];
        span[3] = (byte)JournalType.Waypoint;
        span[2] = 0;
        span[1] = 0;
        span[0] = 0;

        using (this.lockRecordBuffer.EnterScope())
        {
            if (this.recordBufferRemaining < span.Length)
            {
                this.FlushRecordBufferInternal();
            }

            span.CopyTo(this.recordBuffer.AsSpan(this.recordBufferLength));
            this.recordBufferLength += span.Length;
            return this.recordBufferPosition + (ulong)this.recordBufferLength;
        }
    }

    Task<CrystalResult> IPersistable.StoreData(StoreMode storeMode, CancellationToken cancellationToken)
        => this.StoreJournalAsync(true, storeMode, cancellationToken);

    async Task IJournal.Terminate()
    {
        if (this.task is { } task)
        {// Wait for the task to complete; the journal is written upon termination.
            task.RequestTermination();
            await task.WaitForTerminationAsync().ConfigureAwait(false);
        }

        using var storeScope = await this.storeLock.EnterScopeAsync().ConfigureAwait(false); // The memory of books is returned, so wait for StoreJournalAsync().
        using (this.lockBooks.EnterScope())
        {
            var array = this.books.ToArray();
            foreach (var x in array)
            {
                x.Goshujin = null;
            }
        }

        this.logger.GetWriter()?.Write($"Terminated - {this.memoryUsage}");
    }

    ulong IJournal.GetStartingPosition()
    {
        using (this.lockBooks.EnterScope())
        {
            if (this.books.PositionChain.First is { } firstBook)
            {
                return firstBook.Position;
            }
            else
            {
                return 0;
            }
        }
    }

    ulong IJournal.GetCurrentPosition()
    {
        using (this.lockRecordBuffer.EnterScope())
        {
            return this.recordBufferPosition + (ulong)this.recordBufferLength;
        }
    }

    void IJournal.ResetJournal(ulong position)
    {
        using var storeScope = this.storeLock.EnterScope();
        using var bufferScope = this.lockRecordBuffer.EnterScope();
        using (this.lockBooks.EnterScope())
        {
            var array = this.books.ToArray();
            foreach (var x in array)
            {
                x.DeleteInternal();
            }

            this.books.ClearChains();

            this.recordBufferPosition = position;
            this.recordBufferLength = 0;
        }
    }

    /// <inheritdoc/>
    public async Task<(ulong NextPosition, BytePool.RentedMemory Data)> ReadJournalAsync(ulong position)
    {
        using (this.lockRecordBuffer.EnterScope())
        {
            this.FlushRecordBufferInternal();
        }

        ulong length, nextPosition;
        using (this.lockBooks.EnterScope())
        {
            var startBook = this.books.PositionChain.GetUpperBound(position);
            if (startBook == null || startBook.NextPosition <= position)
            {
                return (0, default);
            }

            var requestedLength = (ulong)Math.Max(this.SimpleJournalConfiguration.CompleteBookLength, 0);
            var lastPosition = position > ulong.MaxValue - requestedLength ? ulong.MaxValue : position + requestedLength;
            var endBook = this.books.PositionChain.GetUpperBound(lastPosition);
            if (endBook == null)
            {
                return (0, default);
            }

            length = endBook.NextPosition - position; // > 0
            nextPosition = endBook.NextPosition;
            if (length > int.MaxValue)
            {
                return (0, default);
            }
        }

        var memoryOwner = BytePool.Default.Rent((int)length).AsMemory(0, (int)length);
        var success = await this.ReadJournalAsync(position, nextPosition, memoryOwner.Memory).ConfigureAwait(false);
        if (!success)
        {
            memoryOwner.Return();
            return (0, default);
        }

        return (nextPosition, memoryOwner);
    }

    /// <summary>
    /// Reads the records between two positions.
    /// </summary>
    /// <param name="start">The position of the first byte.</param>
    /// <param name="end">The position after the last byte.</param>
    /// <param name="data">The memory that receives the data, with at least <paramref name="end"/> - <paramref name="start"/> bytes.</param>
    /// <returns><see langword="true"/> if all bytes were read; otherwise, <see langword="false"/>.</returns>
    public async Task<bool> ReadJournalAsync(ulong start, ulong end, Memory<byte> data)
    {// [start, end) = [start, end -1]
        if (end < start || end - start > (ulong)data.Length)
        {
            return false;
        }

        var length = (int)(end - start);
        if (length == 0)
        {
            return true;
        }

        using (this.lockRecordBuffer.EnterScope())
        {
            this.FlushRecordBufferInternal();
        }

        data = data[..length];
        var retry = 0;
        List<Book>? loadList = null;

Load:
        if (retry++ >= 2 || this.rawFiler == null)
        {
            return false;
        }

        if (loadList is not null)
        {
            foreach (var x in loadList)
            {
                if (!await this.LoadBook(x).ConfigureAwait(false))
                {
                    return false;
                }
            }
        }

        using (this.lockBooks.EnterScope())
        {
            var startBook = this.books.PositionChain.GetUpperBound(start);
            var endBook = this.books.PositionChain.GetUpperBound(end - 1);
            if (startBook is null || endBook is null)
            {
                return false;
            }
            else if (endBook.NextPosition < end)
            {
                return false;
            }

            // range.Lower.Position <= start, range.Upper.Position < end

            // Check
            loadList?.Clear();
            for (var book = startBook; book != null; book = book.PositionLink.Next)
            {
                if (!book.IsInMemory)
                {// Load
                    if (book.Path is not null)
                    {
                        (loadList ??= new()).Add(book);
                    }
                }

                if (book == endBook)
                {
                    break;
                }
            }

            // Load
            if (loadList is { Count: > 0 })
            {
                goto Load;
            }

            // Read
            var dataPosition = 0;
            for (var book = startBook; book != null; book = book.PositionLink.Next)
            {
                if (!book.TryReadBufferInternal(start, data.Span.Slice(dataPosition), out var readLength))
                {// Fatal
                    return false;
                }

                dataPosition += readLength;
                start += (ulong)readLength;

                if (book == endBook)
                {// Complete
                    return dataPosition == length;
                }
            }

            return false;
        }
    }

    Task<bool> IPersistable.TestJournal()
        => Task.FromResult(true);

    internal async Task<CrystalResult> StoreJournalAsync(bool mergeBooks, StoreMode storeMode, CancellationToken cancellationToken)
    {
        using var storeScope = await this.storeLock.EnterScopeAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ulong position;
        using (this.lockRecordBuffer.EnterScope())
        {
            this.FlushRecordBufferInternal();
            position = this.recordBufferPosition;
        }

        List<Book>? pending = null;
        using (this.lockBooks.EnterScope())
        {
            foreach (var book in this.books.PositionChain)
            {
                if (!book.IsSaved)
                {
                    (pending ??= new()).Add(book);
                }
            }
        }

        if (pending is not null)
        {
            foreach (var book in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await book.SaveAsync().ConfigureAwait(false))
                {
                    return CrystalResult.FileOperationError;
                }
            }
        }

        this.crystalControl.DeleteObsoleteFiles(position);

        using (this.lockBooks.EnterScope())
        {
            // Limit memory usage
            while (this.memoryUsage > this.SimpleJournalConfiguration.MaxMemoryCapacity)
            {
                if (this.books.InMemoryChain.First is { } b)
                {
                    if (!b.IsSaved)
                    {
                        break;
                    }

                    b.ReleaseMemoryInternal();
                }
                else
                {
                    break;
                }
            }

            if (!mergeBooks)
            {
                return CrystalResult.Success;
            }

            if (this.books.IncompleteChain.Count >= MergeThresholdNumber ||
            this.incompleteSize >= (ulong)this.SimpleJournalConfiguration.CompleteBookLength)
            {
                mergeBooks = true;
            }
            else
            {
                mergeBooks = false;
            }
        }

        if (mergeBooks)
        { // Merge books
            await this.Merge(false).ConfigureAwait(false);
        }

        return CrystalResult.Success;
    }

    internal async Task MergeForTest()
    {
        using var storeScope = await this.storeLock.EnterScopeAsync().ConfigureAwait(false);
        await this.Merge(true).ConfigureAwait(false);
    }

    internal async Task Merge(bool forceMerge)
    {// using var storeScope = this.storeLock.EnterScope(), or before the journal task starts.
        var mergeCount = 0;
        var lastLength = 0;
        ulong start, end;

        using (this.lockBooks.EnterScope())
        {
            if (!forceMerge &&
                this.books.IncompleteChain.Count < MergeThresholdNumber &&
                this.incompleteSize < (ulong)this.SimpleJournalConfiguration.CompleteBookLength)
            {// Same condition as StoreJournalAsync().
                return;
            }

            // A merged incomplete book is appended to IncompleteChain, so the chain is not ordered by position.
            Book? first = null;
            foreach (var x in this.books.IncompleteChain)
            {
                if (first is null || x.Position < first.Position)
                {
                    first = x;
                }
            }

            if (first is null)
            {
                return;
            }

            // Merge contiguous incomplete books from the oldest one, so that the range ends on a book boundary.
            // If a book cannot be merged with the next one (too large), the run from the next book is tried.
            start = 0;
            for (var candidate = first; candidate is not null && mergeCount < 2; candidate = candidate.PositionLink.Next)
            {
                if (!candidate.IsIncomplete)
                {
                    continue;
                }

                start = candidate.Position;
                mergeCount = 0;
                lastLength = 0;
                for (var book = candidate; book is not null && book.IsIncomplete; book = book.PositionLink.Next)
                {
                    if (book.Position != start + (ulong)lastLength ||
                        (long)lastLength + book.Length > this.SimpleJournalConfiguration.CompleteBookLength)
                    {
                        break;
                    }

                    mergeCount++;
                    lastLength += book.Length;
                }
            }

            end = start + (ulong)lastLength;
        }

        if (mergeCount < 2)
        {
            return;
        }

        var owner = BytePool.Default.Rent(lastLength);
        if (!await this.ReadJournalAsync(start, end, owner.AsMemory(0, lastLength).Memory).ConfigureAwait(false))
        {
            owner.Return();
            return;
        }

        if (await Book.MergeBooks(this, start, end, owner.AsReadOnlyMemory(0, lastLength)).ConfigureAwait(false))
        {// Success
            this.logger.GetWriter()?.Write($"Merged: {start} - {end}");
        }
    }

    private void FlushRecordBufferInternal()
    {// using (this.lockRecordBuffer.EnterScope())
        if (this.recordBufferLength == 0)
        {// Empty
            return;
        }

        Book.AppendNewBook(this, this.recordBufferPosition, this.recordBuffer, this.recordBufferLength);

        this.recordBufferPosition += (ulong)this.recordBufferLength;
        this.recordBufferLength = 0;
    }

    private async Task<(CrystalResult Result, Book.GoshujinClass Books, ulong Position)> ListBooks(IFiler rawFiler, DirectoryConfiguration directoryConfiguration)
    {
        Book.GoshujinClass books = new();
        var listResult = await rawFiler.TryListAsync(directoryConfiguration.Path).ConfigureAwait(false);
        if (listResult.Result.IsFailure())
        {
            return (listResult.Result, books, 1);
        }

        foreach (var x in listResult.List)
        {
            _ = Book.TryAdd(this, books, x);
        }

        var restoreResult = await this.RestoreBooks(rawFiler, directoryConfiguration, books).ConfigureAwait(false);
        if (restoreResult.IsFailure())
        {
            return (restoreResult, books, 1);
        }

        await this.RemoveOverlappingBooks(rawFiler, books).ConfigureAwait(false);

        foreach (var x in books)
        {
            if (x.IsIncomplete)
            {
                books.IncompleteChain.AddLast(x);
            }
        }

        var position = this.CheckBooksInternal(books);
        return (CrystalResult.Success, books, position);
    }

    /// <summary>
    /// Copies the books that have been lost in the main directory from the backup directory.
    /// </summary>
    private async Task<CrystalResult> RestoreBooks(IFiler filer, DirectoryConfiguration directoryConfiguration, Book.GoshujinClass books)
    {
        if (this.backupFiler is null || this.BackupConfiguration is null)
        {
            return CrystalResult.Success;
        }

        var listResult = await this.backupFiler.TryListAsync(this.BackupConfiguration.Path).ConfigureAwait(false);
        if (listResult.Result.IsFailure())
        {
            return listResult.Result;
        }

        Book.GoshujinClass backupBooks = new();
        foreach (var x in listResult.List)
        {
            _ = Book.TryAdd(this, backupBooks, x);
        }

        foreach (var x in backupBooks.OrderBy(x => x.Position).ThenByDescending(x => x.Length))
        {
            if (IsCovered(x))
            {
                continue;
            }

            var result = await this.backupFiler.ReadAsync(x.Path!, 0, -1).ConfigureAwait(false);
            try
            {
                if (result.IsFailure || !x.IsValidData(result.Data.Span))
                {
                    this.logger.GetWriter(LogLevel.Warning)?.Write($"Invalid backup: {x}");
                    continue;
                }

                var fileName = x.GetFileName();
                var path = StorageHelper.CombineWithSlash(directoryConfiguration.Path, fileName);
                var writeResult = await filer.WriteAsync(path, 0, result.Data).ConfigureAwait(false);
                if (writeResult.IsFailure())
                {
                    return writeResult;
                }

                if (books.FirstOrDefault(y => y.Position == x.Position && y.GetFileName() == fileName) is { } incomplete)
                {// The file was shorter than the backup.
                    incomplete.Goshujin = null;
                }

                _ = Book.TryAdd(this, books, new(path, x.Length));
                this.logger.GetWriter(LogLevel.Warning)?.Write($"Restored from the backup: {x}");
            }
            finally
            {
                result.Return();
            }
        }

        return CrystalResult.Success;

        bool IsCovered(Book target)
        {
            var position = target.Position;
            foreach (var x in books)
            {// Ordered by position
                if (x.Position > position)
                {
                    break;
                }
                else if (x.NextPosition > position)
                {
                    position = x.NextPosition;
                }
            }

            return position >= target.NextPosition;
        }
    }

    private async Task<bool> LoadBook(Book book)
    {
        if (this.rawFiler is not null && book.Path is { } path &&
            await Load(this.rawFiler, path).ConfigureAwait(false))
        {
            return true;
        }

        return this.backupFiler is not null && this.BackupConfiguration is not null &&
            await Load(this.backupFiler, StorageHelper.CombineWithSlash(this.BackupConfiguration.Path, book.GetFileName())).ConfigureAwait(false);

        async Task<bool> Load(IFiler filer, string path)
        {
            var result = await filer.ReadAsync(path, 0, -1).ConfigureAwait(false);
            try
            {
                using (this.lockBooks.EnterScope())
                {// The book may have been merged or loaded in the meantime.
                    return book.Goshujin is null || book.IsInMemory || (result.IsSuccess && book.TrySetBuffer(result.Data));
                }
            }
            finally
            {
                result.Return();
            }
        }
    }

    private async Task RemoveOverlappingBooks(IFiler filer, Book.GoshujinClass books)
    {
        // A crash during merge cleanup can leave a merged book alongside the originals it covers.
        var ordered = books.OrderBy(x => x.Position).ThenByDescending(x => x.Length).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var candidate = ordered[i];
            if (candidate.Goshujin is null || candidate.Path is null)
            {
                continue;
            }

            var hasCoveredBook = false;
            for (var j = i + 1; j < ordered.Length && ordered[j].Position < candidate.NextPosition; j++)
            {
                if (ordered[j].Goshujin is not null && ordered[j].NextPosition <= candidate.NextPosition)
                {
                    hasCoveredBook = true;
                    break;
                }
            }

            if (!hasCoveredBook)
            {
                continue;
            }

            var result = await filer.ReadAsync(candidate.Path, 0, -1).ConfigureAwait(false);
            try
            {
                if (result.IsFailure || !candidate.IsValidData(result.Data.Span))
                {// Keep the originals if their replacement is unreadable or incomplete.
                    candidate.Goshujin = null;
                    if (result.IsSuccess)
                    {
                        filer.DeleteAndForget(candidate.Path);
                    }

                    continue;
                }
            }
            finally
            {
                result.Return();
            }

            for (var j = i + 1; j < ordered.Length && ordered[j].Position < candidate.NextPosition; j++)
            {
                var covered = ordered[j];
                if (covered.Goshujin is not null && covered.NextPosition <= candidate.NextPosition)
                {
                    covered.DeleteInternal();
                }
            }
        }
    }

    private ulong CheckBooksInternal(Book.GoshujinClass books)
    {
        ulong position = 1; // Initial position
        ulong previousPosition = 0;
        Book? previous = null;
        Book? toDelete = null;

        foreach (var book in books)
        {
            if (previous != null && book.Position != previousPosition)
            {
                toDelete = previous;
            }

            previousPosition = book.NextPosition;
            previous = book;
        }

        if (books.PositionChain.Last is { } last)
        {// The books after the last discontinuity are contiguous and kept, so the journal continues from the last book.
            position = last.NextPosition;
        }

        if (toDelete == null)
        {// Ok
            return position;
        }

        while (true)
        {// Delete books that have lost journal consistency.
            var first = books.PositionChain.First;
            if (first == null)
            {
                return position;
            }

            first.DeleteInternal();
            if (first == toDelete)
            {
                return position;
            }
        }
    }
}
