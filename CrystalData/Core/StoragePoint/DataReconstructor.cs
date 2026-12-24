// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData.Internal;
using CrystalData.Journal;
using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// Restores data from the records of a journal. CrystalData calls it while loading; applications usually do not use it.
/// </summary>
public static class JournalExtensions
{
    /// <summary>
    /// Applies the records between two positions to an object.
    /// </summary>
    /// <typeparam name="TData">The type of the object.</typeparam>
    /// <param name="journal">The journal.</param>
    /// <param name="startPosition">The position of the first record, usually the position of the snapshot. If it is 0, no record is applied.</param>
    /// <param name="upperLimit">The position after the last record, or 0 for all records.</param>
    /// <param name="data">The object. It is changed directly.</param>
    /// <param name="plane">The number that identifies the crystal in the journal, see <see cref="Waypoint.Plane"/>.</param>
    /// <param name="pointId">The identifier of a storage point, or 0 for the data of a crystal.</param>
    /// <returns>The restored object, which can be a different instance, or <see langword="null"/> if the journal could not be read or applied.</returns>
    public static Task<object?> RestoreData<TData>(this IJournal journal, ulong startPosition, ulong upperLimit, TData data, uint plane, ulong pointId = 0)
        => RestoreData(journal, startPosition, upperLimit, data, TinyhandTypeIdentifier.GetTypeIdentifier<TData>(), plane, pointId);

    /// <summary>
    /// Applies the records between two positions to an object whose type is only known at run time.
    /// </summary>
    /// <param name="journal">The journal.</param>
    /// <param name="startPosition">The position of the first record, usually the position of the snapshot. If it is 0, no record is applied.</param>
    /// <param name="upperLimit">The position after the last record, or 0 for all records.</param>
    /// <param name="originalData">The object. It is changed directly.</param>
    /// <param name="typeIdentifier">The identifier of the type, see <see cref="StoragePoint{TData}.TypeIdentifier"/>.</param>
    /// <param name="plane">The number that identifies the crystal in the journal, see <see cref="Waypoint.Plane"/>.</param>
    /// <param name="pointId">The identifier of a storage point, or 0 for the data of a crystal.</param>
    /// <returns>The restored object, which can be a different instance, or <see langword="null"/> if the journal could not be read or applied.</returns>
    public static async Task<object?> RestoreData(this IJournal journal, ulong startPosition, ulong upperLimit, object? originalData, uint typeIdentifier, uint plane, ulong pointId = 0)
        => (await TryRestoreData(journal, startPosition, upperLimit, originalData, typeIdentifier, plane, pointId).ConfigureAwait(false)).Data;

    /// <summary>
    /// Applies the records between two positions to an object, and distinguishes lost records from records that may be readable later.
    /// </summary>
    /// <param name="journal">The journal.</param>
    /// <param name="startPosition">The position of the first record. If it is 0, no record is applied.</param>
    /// <param name="upperLimit">The position after the last record, or 0 for all records.</param>
    /// <param name="originalData">The object. It is changed directly, also if a later record cannot be read.</param>
    /// <param name="typeIdentifier">The identifier of the type.</param>
    /// <param name="plane">The number that identifies the crystal in the journal.</param>
    /// <param name="pointId">The identifier of a storage point, or 0 for the data of a crystal.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> and the restored object; otherwise, the reason and <see langword="null"/>.
    /// If the reason is <see cref="CrystalExtensions.IsUnreadable(CrystalResult)"/>, the older data must not be used instead: load it again later, and restore it.
    /// </returns>
    internal static async Task<(CrystalResult Result, object? Data)> TryRestoreData(this IJournal journal, ulong startPosition, ulong upperLimit, object? originalData, uint typeIdentifier, uint plane, ulong pointId = 0)
    {
        var data = originalData;
        if (upperLimit <= 0)
        {
            upperLimit = journal.GetCurrentPosition();
        }

        while (startPosition != 0 && startPosition < upperLimit)
        {
            var journalResult = await ReadBooks(journal, startPosition).ConfigureAwait(false);
            try
            {
                if (journalResult.Result.IsFailure())
                {
                    return (journalResult.Result, default);
                }
                else if (journalResult.Position <= startPosition ||
                    journalResult.Position - startPosition != (ulong)journalResult.Data.Length ||
                    !RestoreFromMemory(startPosition, upperLimit, journalResult.Data.Memory, ref data, typeIdentifier, plane, pointId))
                {
                    return (CrystalResult.CorruptedData, default);
                }
            }
            finally
            {
                journalResult.Data.Return();
            }

            if (journalResult.Position >= upperLimit)
            {
                break;
            }

            startPosition = journalResult.Position;
        }

        return (CrystalResult.Success, data);

        static async Task<SimpleJournal.ReadResult> ReadBooks(IJournal journal, ulong position)
        {
            if (journal is SimpleJournal simpleJournal)
            {
                return await simpleJournal.ReadBooks(position).ConfigureAwait(false);
            }

            var result = await journal.ReadJournalAsync(position).ConfigureAwait(false);
            return new(result.NextPosition == 0 ? CrystalResult.NotFound : CrystalResult.Success, result.NextPosition, result.Data);
        }
    }

    private static bool RestoreFromMemory(ulong position, ulong upperLimit, ReadOnlyMemory<byte> memory, ref object? data, uint typeIdentifier, uint targetPlane, ulong targetPointId)
    {
        using var replayScope = ReplayScope.Enter();
        var result = true;
        var reader = new TinyhandReader(memory.Span);
        while (reader.Consumed < memory.Length)
        {
            if (position + (ulong)reader.Consumed >= upperLimit)
            {// The records after the upper limit are not restored (the memory is read by book).
                break;
            }

            if (!reader.TryReadJournalHeader(out var length, out var journalType))
            {// Not journal
                return false;
            }

            if (length > reader.Remaining || (ulong)reader.Consumed > upperLimit - position ||
                (ulong)length > upperLimit - position - (ulong)reader.Consumed)
            {
                return false;
            }

            var recordReader = reader.CreateSubReader(reader.ReadRaw(length));
            try
            {
                if (journalType == JournalType.Record)
                {// Record
                    recordReader.ReadLocatorRecord();
                    var plane = recordReader.ReadUInt32();
                    if (plane != targetPlane)
                    {// Non-matching plane
                        continue;
                    }

                    if (targetPointId == 0)
                    {// No point id specified, read all
                        if (!ReadValueRecord(ref recordReader, ref data, typeIdentifier))
                        {// Failure
                            result = false;
                        }
                    }
                    else
                    {// Point id specified, read only matching point id
                        if (!recordReader.TryPeekJournalRecord(out var record))
                        {
                            return false;
                        }

                        if (record != JournalRecordType.Locator)
                        {// Map-level records do not address a storage point.
                            continue;
                        }

                        recordReader.ReadLocatorRecord();
                        var pointId = recordReader.ReadUInt64();
                        if (pointId == targetPointId)
                        {// Matching point id
                            if (!ReadValueRecord(ref recordReader, ref data, typeIdentifier))
                            {// Failure
                                result = false;
                            }
                        }
                    }
                }
            }
            catch
            {// A malformed matching record must not be reported as successful recovery.
                result = false;
            }
        }

        return result;
    }

    /// <summary>
    /// Restores value and structural changes while ignoring storage-history metadata.
    /// </summary>
    private static bool ReadValueRecord(ref TinyhandReader reader, ref object? data, uint typeIdentifier)
    {
        reader.TryPeekJournalRecord(out var record);

        if (record == JournalRecordType.Value)
        {
            reader.Advance(1);
            data = TinyhandTypeIdentifier.TryDeserialize(typeIdentifier, ref reader);
            return data is not null;

            /* if (TinyhandSerializer.Deserialize<TData>(ref reader) is { } newData)
             {
                 data = newData;
                 return true;
             }
             else
             {
                 return false;
             }*/
        }
        else if (record == JournalRecordType.AddCustom)
        {
            return true;
        }

        // Other (Key or Locator)
        if (data is IStructuralObject structuralObject)
        {
            return structuralObject.ProcessJournalRecord(ref reader);
        }
        else
        {
            return false;
        }
    }
}
