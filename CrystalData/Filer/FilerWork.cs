// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Filer;

/// <summary>
/// One operation in the queue of a <see cref="FilerBase"/>. It is only needed for implementations of filers.
/// </summary>
public sealed record class FilerWork : ReusableTaskJob, IEquatable<FilerWork>
{
    /// <summary>
    /// Specifies the kind of an operation.
    /// </summary>
    public enum WorkType
    {
        /// <summary>
        /// Write a file or a part of it.
        /// </summary>
        Write,

        /// <summary>
        /// Read a file or a part of it.
        /// </summary>
        Read,

        /// <summary>
        /// Delete a file.
        /// </summary>
        Delete,

        /// <summary>
        /// Delete a directory only if it contains no files.
        /// </summary>
        DeleteEmptyDirectory,

        /// <summary>
        /// Delete a directory and everything in it.
        /// </summary>
        DeleteDirectory,

        /// <summary>
        /// List the files and directories in a directory.
        /// </summary>
        List,
    }

    /// <summary>
    /// Gets the kind of the operation.
    /// </summary>
    public WorkType Type { get; private set; }

    /// <summary>
    /// Gets the result, which is set when the operation has been executed.
    /// </summary>
    public CrystalResult Result { get; internal set; } = CrystalResult.NotStarted;

    /// <summary>
    /// Gets the path of the file or directory.
    /// </summary>
    public string Path { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the position of the first byte to read or write.
    /// </summary>
    public long Offset { get; private set; }

    /// <summary>
    /// Gets the number of bytes to read, or -1 for the whole file.
    /// </summary>
    public int Length { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the bytes after the written data are removed.
    /// </summary>
    public bool Truncate { get; private set; }

    /// <summary>
    /// Gets the data to write. It is released when the operation has finished.
    /// </summary>
    public BytePool.RentedReadOnlyMemory WriteData { get; private set; }

    /// <summary>
    /// Gets the data that was read.
    /// </summary>
    public BytePool.RentedMemory ReadData { get; internal set; }

    /// <summary>
    /// Gets the result of <see cref="WorkType.List"/>: a list of <see cref="PathInformation"/>.
    /// </summary>
    public object? OutputObject { get; internal set; }

    internal string QueuePath { get; set; } = string.Empty;

    internal FilerWork? NextWork { get; set; }

    internal List<FilerBase.Flush>? Flushes { get; set; } // The flushes that wait for this operation.

    internal bool IsQueued { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="FilerWork"/> class. Call one of the <c>Initialize()</c> methods before it is queued.
    /// </summary>
    public FilerWork()
    {
    }

    /// <summary>
    /// Sets up a <see cref="WorkType.Write"/> operation.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="offset">The position of the first byte.</param>
    /// <param name="dataToBeShared">The data. This object takes its own reference, and the caller keeps its reference.</param>
    /// <param name="truncate"><see langword="true"/> to remove the bytes after the written data.</param>
    public void Initialize(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate)
    {// Write
        this.Reset(WorkType.Write, path);
        this.Offset = offset;
        this.Truncate = truncate;
        this.WriteData = dataToBeShared.IncrementAndShare();
    }

    /// <summary>
    /// Sets up a <see cref="WorkType.Read"/> operation.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="offset">The position of the first byte.</param>
    /// <param name="length">The number of bytes, or -1 to read the whole file.</param>
    public void Initialize(string path, long offset, int length)
    {// Read
        this.Reset(WorkType.Read, path);
        this.Offset = offset;
        this.Length = length;
    }

    /// <summary>
    /// Sets up an operation without data: deleting or listing.
    /// </summary>
    /// <param name="workType">The kind of the operation.</param>
    /// <param name="path">The path of the file or directory.</param>
    public void Initialize(WorkType workType, string path)
    {// Delete/List
        this.Reset(workType, path);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.Type, this.Path, this.Offset, this.Truncate, this.WriteData.Memory.Length, this.Length);

    /// <summary>
    /// Determines whether two operations are equal, including the data to write. The results are not compared.
    /// </summary>
    /// <param name="other">The other operation.</param>
    /// <returns><see langword="true"/> if the operations are equal; otherwise, <see langword="false"/>.</returns>
    public bool Equals(FilerWork? other)
    {
        if (other == null)
        {
            return false;
        }

        return this.Type == other.Type &&
            this.Path == other.Path &&
            this.Offset == other.Offset &&
            this.Truncate == other.Truncate &&
            this.WriteData.Memory.Span.SequenceEqual(other.WriteData.Memory.Span) &&
            this.Length == other.Length;
    }

    /// <summary>
    /// Returns the kind and the path as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"{this.Type.ToString()}:{this.Path}";

    internal void ReturnWriteData()
        => this.WriteData = this.WriteData.Return();

    private void Reset(WorkType workType, string path)
    {// Pooled jobs are reused, so every field is reset (e.g. a stale Success must not be reported for an aborted job).
        this.Type = workType;
        this.Result = CrystalResult.NotStarted;
        this.Path = path;
        this.Offset = 0;
        this.Length = 0;
        this.Truncate = false;
        this.WriteData = default;
        this.ReadData = default;
        this.OutputObject = null;
        this.QueuePath = string.Empty;
        this.NextWork = null;
        this.Flushes = null;
        this.IsQueued = false;
    }
}
