// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Internal;

/// <summary>
/// Indicates that the current thread is serializing data for a snapshot or a storage file, which is saved after the data of the storage points in it.<br/>
/// Otherwise, the serialized data is probably added to the journal, see <see cref="StorageControl.HoldJournal(StorageObject)"/>.
/// </summary>
internal ref struct SnapshotScope
{
    [ThreadStatic]
    private static int depth;

    [ThreadStatic]
    private static List<StorageObject>? storageObjects;

    /// <summary>
    /// Gets a value indicating whether the current thread is in a snapshot scope.
    /// </summary>
    public static bool IsActive => depth != 0;

    /// <summary>
    /// Gets the list that receives the storage objects of the serialized points, or <see langword="null"/>. In this case, the serialized data is not used.
    /// </summary>
    public static List<StorageObject>? StorageObjects => storageObjects;

    /// <summary>
    /// Enters a snapshot scope. The scope must be disposed on the same thread.
    /// </summary>
    /// <returns>The scope to dispose.</returns>
    public static SnapshotScope Enter()
    {
        depth++;
        return default;
    }

    /// <summary>
    /// Gets the storage objects that are referenced by an object, including those in the data of these objects. The data of storage points that is not in memory is not visited.
    /// </summary>
    /// <param name="data">The object.</param>
    /// <returns>The storage objects.</returns>
    /// <typeparam name="TData">The type of the object.</typeparam>
    public static List<StorageObject> GetStorageObjects<TData>(TData data)
        where TData : ITinyhandSerializable<TData>
    {
        var list = new List<StorageObject>();
        storageObjects = list;
        try
        {
            TinyhandSerializer.SerializeObjectToRentMemory(data).Return();
            for (var i = 0; i < list.Count; i++)
            {
                list[i].SerializeData();
            }
        }
        catch
        {// The data is being changed.
        }
        finally
        {
            storageObjects = default;
        }

        return list;
    }

    public readonly void Dispose()
        => depth--;
}
