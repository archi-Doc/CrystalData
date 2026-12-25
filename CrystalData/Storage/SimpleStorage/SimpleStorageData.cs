// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Tinyhand.IO;

namespace CrystalData.Storage;

/// <summary>
/// The list of the files of a storage and their sizes. It is a part of the metadata; applications do not use it.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class SimpleStorageData : ITinyhandSerializable<SimpleStorageData>, ITinyhandCustomJournal, IEquatableObject
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleStorageData"/> class without files.
    /// </summary>
    public SimpleStorageData()
    {
    }

    #region PropertyAndField

    /// <summary>
    /// Gets the size of all files in bytes.
    /// </summary>
    public long StorageUsage
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                return this.storageUsage;
            }
        }
    }

    /// <summary>
    /// Gets the number of files.
    /// </summary>
    public int Count
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                return this.fileToSize.Count;
            }
        }
    }

    private Lock lockObject = new();
    private long storageUsage; // syncObject
    private Dictionary<uint, int> fileToSize = new(); // syncObject
    private HashSet<uint> pendingFiles = new(); // syncObject: Included in fileToSize, but not saved or recorded yet.

    #endregion

    static void ITinyhandSerializable<SimpleStorageData>.Serialize(ref TinyhandWriter writer, scoped ref SimpleStorageData? value, TinyhandSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNil();
            return;
        }

        using (value.lockObject.EnterScope())
        {
            // writer.WriteArrayHeader(2);

            // 1st item
            var storageUsage = value.storageUsage;
            foreach (var x in value.pendingFiles)
            {
                storageUsage -= value.fileToSize[x];
            }

            writer.Write(storageUsage);

            // 2nd item
            writer.WriteMapHeader(value.fileToSize.Count - value.pendingFiles.Count);
            foreach (var x in value.fileToSize)
            {
                if (value.pendingFiles.Contains(x.Key))
                {
                    continue;
                }

                writer.Write(x.Key);
                writer.Write(x.Value);
            }
        }
    }

    static void ITinyhandSerializable<SimpleStorageData>.Deserialize(ref TinyhandReader reader, scoped ref SimpleStorageData? value, TinyhandSerializerOptions options)
    {
        if (reader.TryReadNil())
        {
            value = null;
            return;
        }

        value ??= new();
        using (value.lockObject.EnterScope())
        {
            /*if (reader.ReadArrayHeader() != 2)
            {
                return;
            }*/

            // 1st item
            var storageUsage = reader.ReadInt64();

            // 2nd item
            var count = reader.ReadMapHeaderOrEmptyArray();
            var fileToSize = new Dictionary<uint, int>(count);
            long actualUsage = 0;
            for (var i = 0; i < count; i++)
            {
                var file = reader.ReadUInt32();
                var size = reader.ReadInt32();
                if (file == 0 || size < 0 || !fileToSize.TryAdd(file, size))
                {
                    throw new TinyhandException("Invalid storage file index.");
                }

                actualUsage += size;
            }

            if (storageUsage != actualUsage)
            {
                throw new TinyhandException("Storage usage does not match the file index.");
            }

            value.fileToSize = fileToSize;
            value.storageUsage = actualUsage;
        }
    }

    /// <summary>
    /// Removes a file from the list. The file itself is not deleted.
    /// </summary>
    /// <param name="file">The number of the file.</param>
    /// <returns><see langword="true"/> if the file was in the list; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(uint file)
    {
        using (this.lockObject.EnterScope())
        {
            if (!this.TryRemoveFile(file))
            {
                return false;
            }

            if (!this.pendingFiles.Remove(file) && ((IStructuralObject)this).TryGetJournalWriter(out var root, out var writer, false))
            {
                writer.Write(JournalRecordType.DeleteItem);
                writer.Write(file);
                root.AddJournalAndDispose(ref writer);
            }

            return true;
        }
    }

    /// <summary>
    /// Gets the size of a file.
    /// </summary>
    /// <param name="file">The number of the file.</param>
    /// <param name="size">When this method returns <see langword="true"/>, the size in bytes.</param>
    /// <returns><see langword="true"/> if the file is in the list; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(uint file, out int size)
    {
        using (this.lockObject.EnterScope())
        {
            return this.fileToSize.TryGetValue(file, out size);
        }
    }

    /// <summary>
    /// Gets the numbers of all files.
    /// </summary>
    /// <returns>A new array.</returns>
    public uint[] GetFileArray()
    {
        using (this.lockObject.EnterScope())
        {
            return this.fileToSize.Keys.ToArray();
        }
    }

    /*[MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint NewFile(int size)
    {
        using (this.lockObject.EnterScope())
        {
            return this.NewFileInternal(size);
        }
    }*/

    /// <summary>
    /// Adds a file, or changes the size of a file.
    /// </summary>
    /// <param name="file">The number of the file. If it is not in the list, it is replaced with a new number.</param>
    /// <param name="dataSize">The size in bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dataSize"/> is negative.</exception>
    public void Put(ref uint file, int dataSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataSize);
        using (this.lockObject.EnterScope())
        {
            if (file != 0 && this.fileToSize.TryGetValue(file, out var size))
            {
                var sizeDiff = dataSize - size;
                this.storageUsage += sizeDiff;

                this.fileToSize[file] = dataSize;

                if (sizeDiff != 0)
                {
                    this.AddItemJournal(file, dataSize, sizeDiff);
                }
            }
            else
            {// Not found
                file = this.CreateFileInternal(dataSize);
                this.AddItemJournal(file, dataSize, dataSize);
            }
        }
    }

    /// <summary>
    /// Adds a file with a new number.
    /// </summary>
    /// <param name="size">The size in bytes.</param>
    /// <returns>The number of the file, which is not 0.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is negative.</exception>
    public uint NewFileInternal(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        using (this.lockObject.EnterScope())
        {
            var file = this.CreateFileInternal(size);
            this.AddItemJournal(file, size, size);
            return file;
        }
    }

    /// <summary>
    /// Determines whether two lists contain the same files and sizes. This method is for tests.
    /// </summary>
    /// <param name="other">The other list.</param>
    /// <returns><see langword="true"/> if the lists are equal; otherwise, <see langword="false"/>.</returns>
    public bool EqualsForTest(SimpleStorageData? other)
    {
        if (other is null)
        {
            return false;
        }

        if (this.storageUsage != other.storageUsage ||
            this.fileToSize.Count != other.fileToSize.Count)
        {
            return false;
        }

        foreach (var x in this.fileToSize)
        {
            if (!other.fileToSize.TryGetValue(x.Key, out var size) ||
                size != x.Value)
            {
                return false;
            }
        }

        return true;
    }

    bool IEquatableObject.ObjectEquals(object? otherObject)
        => this.EqualsForTest(otherObject as SimpleStorageData); // The order of the serialized files depends on the history of the dictionary.

    bool ITinyhandCustomJournal.ReadCustomRecord(ref TinyhandReader reader)
    {
        if (!reader.TryReadJournalRecord(out var record))
        {
            return false;
        }

        using (this.lockObject.EnterScope())
        {
            if (record == JournalRecordType.AddItem)
            {
                var file = reader.ReadUInt32();
                var size = reader.ReadInt32();
                reader.ReadInt32(); // Legacy size delta; derive usage from the current index for idempotent replay.
                if (file == 0 || size < 0)
                {
                    return false;
                }

                this.fileToSize.TryGetValue(file, out var previousSize);
                this.fileToSize[file] = size;
                this.storageUsage += (long)size - previousSize;
                return true;
            }
            else if (record == JournalRecordType.DeleteItem)
            {
                var file = reader.ReadUInt32();
                this.TryRemoveFile(file);

                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Adds a new file that is not saved or recorded before <see cref="Commit(uint)"/> is called. If the process ends earlier, the file is not listed, so it is deleted after the next start.
    /// </summary>
    /// <param name="size">The size of the file.</param>
    /// <returns>The file number.</returns>
    internal uint AddPendingFile(int size)
    {
        using (this.lockObject.EnterScope())
        {
            var file = this.CreateFileInternal(size);
            this.pendingFiles.Add(file);
            return file;
        }
    }

    /// <summary>
    /// Records a file that was added by <see cref="AddPendingFile(int)"/>, and is now used by a storage point. It has no effect on other files.
    /// </summary>
    /// <param name="file">The file number.</param>
    internal void Commit(uint file)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.pendingFiles.Remove(file))
            {
                var size = this.fileToSize[file];
                this.AddItemJournal(file, size, size);
            }
        }
    }

    /// <summary>
    /// Removes all files from the list, because the directory has been deleted. This is not recorded in the journal, so a new snapshot is necessary.
    /// </summary>
    internal void Clear()
    {
        using (this.lockObject.EnterScope())
        {
            this.pendingFiles.Clear();
            this.fileToSize.Clear();
            this.storageUsage = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint CreateFileInternal(int size)
    {// this.syncObject
        while (true)
        {
            var file = RandomVault.Default.NextUInt32();
            if (file != 0 && this.fileToSize.TryAdd(file, size))
            {
                this.storageUsage += size;
                return file;
            }
        }
    }

    private void AddItemJournal(uint file, int size, int sizeDiff)
    {// this.syncObject
        if (((IStructuralObject)this).TryGetJournalWriter(out var root, out var writer, false))
        {
            writer.Write(JournalRecordType.AddItem);
            writer.Write(file);
            writer.Write(size);
            writer.Write(sizeDiff);
            root.AddJournalAndDispose(ref writer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRemoveFile(uint file)
    {
        if (this.fileToSize.Remove(file, out var size))
        {
            this.storageUsage -= size;
            return true;
        }
        else
        {// Not found
            return false;
        }
    }
}
