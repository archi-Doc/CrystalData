// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// Records the changes of structural data, so that they can be restored after a crash. Configure it with <see cref="ICrystalConfigurationContext.SetJournal(JournalConfiguration)"/>; applications usually do not call it.
/// </summary>
/// <remarks>
/// A position is the number of bytes since the start of the journal, and is never 0 for a valid journal. Structural objects add their records automatically.<br/>
/// Get the instance from <see cref="CrystalControl.Journal"/>.
/// </remarks>
public interface IJournal : IPersistable
{
    /// <summary>
    /// Gets the maximum size of a record in bytes. Larger changes are not recorded.
    /// </summary>
    int MaxRecordLength { get; }

    /// <summary>
    /// Loads the list of the journal files, and starts the background task. It is called by <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.
    /// </summary>
    /// <param name="param">The context of the preparation.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason of the failure.</returns>
    Task<CrystalResult> Prepare(PrepareParam param);

    /// <summary>
    /// Creates a writer for one record. Write the content of the record, and pass the writer to <see cref="Add(ref TinyhandWriter)"/>.
    /// </summary>
    /// <param name="recordType">The type of the record.</param>
    /// <param name="writer">The writer. It must be passed to <see cref="Add(ref TinyhandWriter)"/>, or disposed.</param>
    void GetWriter(JournalType recordType, out TinyhandWriter writer);

    /// <summary>
    /// Adds a record to the memory buffer, and disposes the writer. The buffer is written to the files every second.
    /// </summary>
    /// <param name="writer">The writer from <see cref="GetWriter(JournalType, out TinyhandWriter)"/>.</param>
    /// <returns>The position after the record. If the record is larger than <see cref="MaxRecordLength"/>, it is not added, an error is logged, and the current position is returned.</returns>
    ulong Add(ref TinyhandWriter writer);

    /// <summary>
    /// Adds an empty record, so that the position increases.
    /// </summary>
    /// <returns>The position after the record.</returns>
    ulong AddWaypoint();

    /// <summary>
    /// Gets the position of the oldest record.
    /// </summary>
    /// <returns>The position, or 0 if the journal has no files.</returns>
    ulong GetStartingPosition();

    /// <summary>
    /// Gets the position after the latest record, including records in memory.
    /// </summary>
    /// <returns>The position.</returns>
    ulong GetCurrentPosition();

    /// <summary>
    /// <b>Deletes all journal files</b>, and continues at another position. It is called if the journal does not match the data; do not call it directly.
    /// </summary>
    /// <param name="position">The position of the next record.</param>
    void ResetJournal(ulong position);

    /// <summary>
    /// Reads the records from a position. To read the whole journal, continue at the returned position.
    /// </summary>
    /// <param name="position">The position of the first byte.</param>
    /// <returns>The position after the data, and the data. Call <c>Data.Return()</c> once. If there is no data at the position, or after a failure, the position is 0 and the data is empty.</returns>
    Task<(ulong NextPosition, BytePool.RentedMemory Data)> ReadJournalAsync(ulong position);

    /// <summary>
    /// Writes the remaining records, and stops the background task. It is called by <see cref="CrystalControl.StoreAndRip"/>; do not call it directly.
    /// </summary>
    /// <returns>A task that completes when the journal has been stopped.</returns>
    Task Terminate();
}
