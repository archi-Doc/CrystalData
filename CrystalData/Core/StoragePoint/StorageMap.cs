// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1202

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Arc;
using CrystalData.Internal;
using CrystalData.Journal;
using CrystalData.Storage;
using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// The metadata of a storage: the list of its storage points, and their versions. It is saved in the storage directory.
/// </summary>
[TinyhandObject(ExplicitKeysOnly = true)]
public sealed partial class StorageMap : IStructuralObject, IEquatableObject
{
    /// <summary>
    /// The name of the file in the storage directory.
    /// </summary>
    public const string FileName = "Map";

    /// <summary>
    /// The instance that is used if there is no storage.
    /// </summary>
    public static readonly StorageMap Disabled = new();

    #region FiendAndProperty

    /// <summary>
    /// Gets the control, or <see langword="null"/> if there is no storage.
    /// </summary>
    public CrystalControl? CrystalControl { get; private set; }

    /// <summary>
    /// Gets the journal, or <see langword="null"/> if no journal is configured.
    /// </summary>
    public IJournal? Journal { get; private set; }

    /// <summary>
    /// Gets the storage.
    /// </summary>
    public IStorage Storage { get; internal set; }

    /// <summary>
    /// Gets the object that manages the data in memory.
    /// </summary>
    public StorageControl StorageControl { get; private set; }

    internal CrystalObjectBase? CrystalObject { get; set; }

    /// <summary>
    /// Gets the object that protects the data moved to this map, or <see langword="null"/> if there is no storage.
    /// </summary>
    internal StorageMigration? Migration { get; private set; }

    private bool enabledStorageMap;

    [Key(0)]
    private StorageObject.GoshujinClass storageObjects = new(); // Lock:StorageControl

    [Key(1)]
    private ulong unsavedPosition; // Lock:StorageControl

    private Dictionary<StorageObject, ulong>? replayedObjects; // The position of the last record that changed the data of each object (null unless the journal is being replayed).

    internal StorageObject.GoshujinClass StorageObjects => this.storageObjects; // Lock:StorageControl

    internal Lock StorageObjectsLock => this.StorageControl.LowestLockObject; // Taken while the map is saved (CrystalObject.StoreData()).

    /// <summary>
    /// Gets a value indicating whether there is a storage.
    /// </summary>
    public bool IsEnabled => this.enabledStorageMap;

    /// <summary>
    /// Gets the journal position of the first change that was not reflected in the storage files when the map was saved, or 0 if there was none.
    /// </summary>
    internal ulong UnsavedPosition => this.unsavedPosition;

    /// <summary>
    /// Gets a value indicating whether the map and its storage objects include the changes in the journal.
    /// </summary>
    internal bool IsReplayed => this.CrystalObject is not { ReplayResult: not CrystalResult.Success, };

    /// <summary>
    /// Gets the size of the files of the storage in bytes, including older versions.
    /// </summary>
    public long StorageUsage => this.Storage.StorageUsage;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageMap"/> class. It is called when a storage is loaded.
    /// </summary>
    public StorageMap()
    {
        this.StorageControl = StorageControl.Disabled;
        this.Journal = EmptyJournal.Default;
        this.Storage = EmptyStorage.Default;
        this.enabledStorageMap = false;
    }

    /// <summary>
    /// Lists the storage points and their versions as text, for debugging.
    /// </summary>
    /// <returns>One line for each storage point.</returns>
    public string Dump()
    {
        var sb = new StringBuilder();
        using (this.StorageObjectsLock.EnterScope())
        {
            foreach (var x in this.StorageObjects.PointIdChain)
            {
                sb.AppendLine(x.ToString());
            }
        }

        return sb.ToString();
    }

    /*
    #region IStructuralRoot

    bool IStructuralRoot.TryGetJournalWriter(JournalType recordType, out TinyhandWriter writer)
    {
        if (this.crystalControl.Journal is not null)
        {
            this.crystalControl.Journal.GetWriter(recordType, out writer);

            writer.WriteLocatorRecord();
            writer.Write(this.);
            return true;
        }
        else
        {
            writer = default;
            return false;
        }
    }

    ulong IStructuralRoot.AddJournal(ref TinyhandWriter writer)
    {
        if (this.crystalControl.Journal is not null)
        {
            return this.crystalControl.Journal.Add(ref writer);
        }
        else
        {
            return 0;
        }
    }

    void IStructuralRoot.AddToSaveQueue()
    {
        if (this.CrystalConfiguration.SavePolicy == SavePolicy.OnChanged)
        {
            this.CrystalControl.AddToSaveQueue(this);
            return true;
        }
        else
        {
            return false;
        }
    }

    #endregion*/

    #region IStructuralObject

    IStructuralRoot? IStructuralObject.StructuralRoot { get; set; }

    IStructuralObject? IStructuralObject.StructuralParent { get; set; }

    int IStructuralObject.StructuralKey { get; set; }

    bool IStructuralObject.ProcessJournalRecord(ref TinyhandReader reader)
        => this.ProcessJournalRecord(ref reader, 0, true);

    void IStructuralObject.WriteLocator(ref TinyhandWriter writer)
    {
    }

    #endregion

    /// <summary>
    /// Applies a journal record to the map and its storage objects.
    /// </summary>
    /// <param name="reader">The reader positioned at the record.</param>
    /// <param name="position">The journal position of the record, or 0 to restore only the map (points and storage files).</param>
    /// <param name="includeMap">Whether the record was added after the map was saved. The data of storage objects may have been saved earlier than the map.</param>
    /// <returns><see langword="true"/> if the record was applied, or is already reflected in the data.</returns>
    internal bool ProcessJournalRecord(ref TinyhandReader reader, ulong position, bool includeMap)
    {
        if (!reader.TryReadJournalRecord(out JournalRecordType record))
        {
            return false;
        }

        if (record == JournalRecordType.AddItem)
        {
            var pointId = reader.ReadUInt64();
            var typeIdentifier = reader.ReadUInt32();
            if (includeMap &&
                !this.storageObjects.PointIdChain.TryGetValue(pointId, out var storageObject))
            {
                storageObject = new();
                storageObject.Initialize(pointId, typeIdentifier, this);
                storageObject.Goshujin = this.StorageObjects;
            }

            return true;
        }
        else if (record == JournalRecordType.Locator)
        {
            var pointId = reader.ReadUInt64();
            if (this.storageObjects.PointIdChain.TryGetValue(pointId, out var storageObject))
            {
                return storageObject.ProcessJournalRecord(ref reader, position, includeMap);
            }

            // The point was deleted before the map was saved.
            return !includeMap || (reader.TryPeekJournalRecord(out record) && record == JournalRecordType.Delete);
        }

        return false;
    }

    /// <summary>
    /// Restores the storage objects whose files were not available while the journal was being replayed.
    /// </summary>
    /// <returns><see langword="true"/> if all changes in the journal are reflected in the data.</returns>
    internal async Task<bool> CompleteReplay()
    {
        var result = true;
        if (this.replayedObjects is { } replayedObjects)
        {
            this.replayedObjects = null;
            foreach (var x in replayedObjects.Keys)
            {
                if (!await x.CompleteReplay(true).ConfigureAwait(false))
                {
                    result = false;
                }
            }
        }

        return result;
    }

    internal bool TryGetReplayedPosition(StorageObject storageObject, out ulong position)
    {
        if (this.replayedObjects is null)
        {
            position = 0;
            return false;
        }

        return this.replayedObjects.TryGetValue(storageObject, out position);
    }

    internal void SetReplayedPosition(StorageObject storageObject, ulong position)
    {
        this.replayedObjects ??= new(ReferenceEqualityComparer.Instance);
        this.replayedObjects[storageObject] = position;
    }

    internal void ClearReplayedPosition(StorageObject storageObject)
        => this.replayedObjects?.Remove(storageObject);

    /// <summary>
    /// Updates the state to be saved with the map. The caller must hold <see cref="StorageObjectsLock"/> until the map is serialized.
    /// </summary>
    internal void BeginStoring()
    {
        if (!this.enabledStorageMap)
        {// Loaded, but the journal has not been replayed.
            return;
        }

        ulong position = 0;
        foreach (var x in this.storageObjects)
        {
            var objectPosition = x.UnsavedPosition;
            if (objectPosition != 0 &&
                (position == 0 || objectPosition.CircularCompareTo(position) < 0))
            {
                position = objectPosition;
            }
        }

        this.unsavedPosition = position;
        this.Storage.BeginStoringMap();
    }

    /// <summary>
    /// Limits the recorded positions to the current position of a journal that has lost its latest records.<br/>
    /// Otherwise, records added after that position would be regarded as already reflected in the storage files.
    /// </summary>
    /// <param name="journalPosition">The current journal position.</param>
    internal void LimitJournalPosition(ulong journalPosition)
    {
        if (this.unsavedPosition.CircularCompareTo(journalPosition) > 0)
        {
            this.unsavedPosition = journalPosition;
        }

        foreach (var x in this.storageObjects)
        {
            x.LimitJournalPosition(journalPosition);
        }
    }

    /// <summary>
    /// Gets the position that is saved with a storage file. Obtain it before the data is serialized, so that later changes are replayed on the file.
    /// </summary>
    /// <returns>The current journal position, or a fixed valid position if there is no journal.</returns>
    internal ulong GetJournalPosition()
        => this.Journal is { } journal ? journal.GetCurrentPosition() : Waypoint.ValidJournalPosition;

    /// <summary>
    /// Gets a writer for a record of a storage object.
    /// </summary>
    /// <param name="pointId">The identifier of the object.</param>
    /// <param name="journalType">The type of the record.</param>
    /// <param name="journal">When this method returns <see langword="true"/>, the journal to which the record is added.</param>
    /// <param name="writer">When this method returns <see langword="true"/>, the writer, which contains the locators of the map and the object.</param>
    /// <returns><see langword="true"/> if there is a journal.</returns>
    internal bool TryGetJournalWriter(ulong pointId, JournalType journalType, [NotNullWhen(true)] out IJournal? journal, out TinyhandWriter writer)
    {
        journal = this.CrystalControl?.Journal;
        if (journal is not null &&
            this.CrystalObject is { } crystalObject)
        {
            journal.GetWriter(journalType, out writer);

            writer.WriteLocatorRecord();
            writer.Write(crystalObject.Plane);
            writer.WriteLocatorRecord();
            writer.Write(pointId);
            return true;
        }
        else
        {
            writer = default;
            return false;
        }
    }

    /// <summary>
    /// Adds the map to the save queue if its changes are not recorded in the journal.
    /// </summary>
    internal void AddToSaveQueue()
    {
        if (this.Journal is null)
        {
            (this.CrystalObject as IStructuralRoot)?.AddToSaveQueue();
        }
    }

    internal void Enable(StorageControl storageControl, CrystalObjectBase crystalObject, IStorage storage)
    {
        this.StorageControl = storageControl;
        this.CrystalControl = this.StorageControl.CrystalControl;
        this.Journal = this.CrystalControl?.Journal;
        this.Storage = storage;
        this.CrystalObject = crystalObject;
        this.Migration = new(this);
        this.enabledStorageMap = true;
        storageControl.AddStorageMap(this);
    }

    /// <summary>
    /// Determines whether a point still refers to a storage file. Otherwise, the file is obsolete and may have been deleted.
    /// </summary>
    /// <param name="pointId">The identifier of the point.</param>
    /// <param name="fileId">The identifier of the storage file.</param>
    /// <returns><see langword="true"/> if the point exists and refers to the file.</returns>
    internal bool IsReferenced(ulong pointId, ulong fileId)
    {
        using (this.StorageObjectsLock.EnterScope())
        {
            return this.StorageObjects.PointIdChain.TryGetValue(pointId, out var x) &&
                (x.storageId0.FileId == fileId || x.storageId1.FileId == fileId || x.storageId2.FileId == fileId);
        }
    }

    /// <summary>
    /// Gets the storage files of all points, including older versions.
    /// </summary>
    /// <param name="files">The files to be searched for, or <see langword="null"/> to get all files.</param>
    /// <returns>The numbers of the files.</returns>
    internal uint[] GetReferencedFiles(HashSet<uint>? files = default)
    {
        if (files?.Count == 0)
        {
            return [];
        }

        var list = new List<uint>();
        using (this.StorageObjectsLock.EnterScope())
        {
            foreach (var x in this.StorageObjects)
            {
                Add(x.storageId0);
                Add(x.storageId1);
                Add(x.storageId2);
            }
        }

        return list.ToArray();

        void Add(in StorageId storageId)
        {
            var file = SimpleStorage.FileIdToFile(storageId.FileId);
            if (file != 0 && files?.Contains(file) != false)
            {
                list.Add(file);
            }
        }
    }

    internal async Task<bool> TestJournal(SimpleJournal journal, ILogger logger)
    {
        var result = true;
        foreach (var x in this.StorageObjects)
        {
            if (!await x.TestJournal(journal).ConfigureAwait(false))
            {
                logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.TestJournal.StorageFailure, x.ToString());
                result = false;
            }
        }

        return result;
    }

    [TinyhandOnDeserialized]
    private void OnDeserialized()
    {
        foreach (var x in this.StorageObjects)
        {
            x.storageMap = this;
        }
    }

    bool IEquatableObject.ObjectEquals(object? otherObject)
    {
        if (otherObject is not StorageMap map)
        {
            return false;
        }

        if (this.StorageObjects.Count != map.StorageObjects.Count)
        {
            return false;
        }

        foreach (var x in this.StorageObjects.PointIdChain)
        {
            if (!map.StorageObjects.PointIdChain.TryGetValue(x.PointId, out var y))
            {
                return false;
            }

            if (!x.Equals(y))
            {
                return false;
            }
        }

        return true;
    }
}
