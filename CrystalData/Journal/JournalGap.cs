// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Tinyhand.IO;

namespace CrystalData.Journal;

/// <summary>
/// Marks the changes that are missing in the journal, because their records would exceed <see cref="IJournal.MaxRecordLength"/>, or have been lost by a crash after a snapshot had been saved.
/// </summary>
/// <remarks>
/// A mark follows the locators of the root object (a crystal, or the data of a storage point):<br/>
/// Without a position: a change is missing. The following records depend on it, so they are not applied until the complete data follows: a snapshot, a storage file, or a record with <see cref="JournalRecordType.Value"/>.<br/>
/// With the position of such a mark: the changes since then were discarded after a crash. The following records are based on the data before the missing change.<br/>
/// With position 0: the snapshots were deleted, so no earlier record is necessary.<br/>
/// Version 0.56.0 and earlier ignore the marks, because they cannot be applied to any object.
/// </remarks>
internal static class JournalGap
{
    /// <summary>
    /// The position of changes that are missing because the records have been lost. No mark refers to it.
    /// </summary>
    public const ulong LostRecords = ulong.MaxValue;

    private const uint Signature = 0x9F3C_51E7; // Distinguishes a mark from the custom records of applications, which can start with any byte.
    private const int MarkLength = 5; // JournalRecordType.Invalid(1), Signature(4)

    /// <summary>
    /// Writes a mark that takes the place of a change.
    /// </summary>
    /// <param name="writer">The writer, which contains the locators of the root object.</param>
    public static void Write(ref TinyhandWriter writer)
    {
        writer.WriteRawUInt8((byte)JournalRecordType.Invalid);
        writer.WriteRawUInt32(Signature);
    }

    /// <summary>
    /// Records that changes are missing which are included in the latest snapshot or storage file, because the journal has lost its latest records.
    /// </summary>
    /// <param name="journal">The journal.</param>
    /// <param name="plane">The plane of the crystal, or of the storage map.</param>
    /// <param name="pointId">The identifier of the storage point, or 0 for a crystal.</param>
    /// <returns>The position after the mark, from which later changes can be applied to the latest data.</returns>
    public static ulong Add(IJournal journal, uint plane, ulong pointId)
    {
        journal.GetWriter(JournalType.Record, out var writer);
        writer.WriteLocatorRecord();
        writer.Write(plane);
        if (pointId != 0)
        {
            writer.WriteLocatorRecord();
            writer.Write(pointId);
        }

        Write(ref writer);
        return journal.Add(ref writer);
    }

    /// <summary>
    /// Writes a mark that is added when earlier records have been discarded.
    /// </summary>
    /// <param name="writer">The writer, which contains the locators of the root object.</param>
    /// <param name="gapPosition">The journal position of the first missing change, or 0 for all earlier records.</param>
    public static void WriteDiscarded(ref TinyhandWriter writer, ulong gapPosition)
    {
        Write(ref writer);
        writer.Write(gapPosition);
    }

    /// <summary>
    /// Determines whether a record is a mark.
    /// </summary>
    /// <param name="reader">The reader positioned after the locators of the root object. It does not move.</param>
    /// <returns><see langword="true"/> if the record is a mark.</returns>
    public static bool IsMark(ref TinyhandReader reader)
    {
        if (!reader.TryPeekJournalRecord(out var record) || record != JournalRecordType.Invalid)
        {
            return false;
        }

        var fork = reader.Fork();
        fork.Advance(1);
        return fork.TryReadBigEndian(out uint signature) && signature == Signature;
    }

    /// <summary>
    /// Determines whether no record before this one is necessary.
    /// </summary>
    /// <param name="reader">The reader positioned after the locators of the root object. It does not move.</param>
    /// <returns><see langword="true"/> if the record is a mark with position 0.</returns>
    public static bool IsDeletion(ref TinyhandReader reader)
    {
        if (!IsMark(ref reader))
        {
            return false;
        }

        var fork = reader.Fork();
        fork.Advance(MarkLength);
        return fork.TryReadUInt64(out var position) && position == 0;
    }

    /// <summary>
    /// Determines whether a record must not be applied to the data of a root object, and updates the state of the object.
    /// </summary>
    /// <param name="reader">The reader positioned after the locators of the root object. It does not move if the record can be applied.</param>
    /// <param name="recordPosition">The journal position of the record.</param>
    /// <param name="gapPosition">The journal position of the first change that is missing in the data, or 0 if there is none.</param>
    /// <returns><see langword="true"/> if the record is a mark, or depends on a missing change; <see langword="false"/> if it can be applied.</returns>
    public static bool Skip(ref TinyhandReader reader, ulong recordPosition, ref ulong gapPosition)
    {
        if (!IsMark(ref reader))
        {
            return gapPosition != 0;
        }

        reader.Advance(MarkLength);
        if (reader.Remaining == 0)
        {
            gapPosition = gapPosition == 0 ? recordPosition : gapPosition;
        }
        else if (reader.ReadUInt64() == gapPosition)
        {
            gapPosition = 0;
        }

        return true;
    }
}
