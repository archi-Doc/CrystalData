// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1202

using System.Text;
using CrystalData.Internal;
using CrystalData.Journal;
using CrystalData.Storage;
using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// Maps structural storage points to their persisted storage objects.
/// </summary>
[TinyhandObject(ExplicitKeysOnly = true)]
public sealed partial class StorageMap : IStructuralObject, IEquatableObject
{
    public const string FileName = "Map";

    public static readonly StorageMap Disabled = new();

    #region FiendAndProperty

    public CrystalControl? CrystalControl { get; private set; }

    public IJournal? Journal { get; private set; }

    public IStorage Storage { get; private set; }

    public StorageControl StorageControl { get; private set; }

    internal CrystalObjectBase? CrystalObject { get; set; }

    private bool enabledStorageMap;

    [Key(0)]
    private StorageObject.GoshujinClass storageObjects = new(); // Lock:StorageControl

    internal StorageObject.GoshujinClass StorageObjects => this.storageObjects; // Lock:StorageControl

    internal Lock StorageObjectsLock => this.StorageControl.LowestLockObject; // Taken while the map is saved (CrystalObject.StoreData()).

    public bool IsEnabled => this.enabledStorageMap;

    /// <summary>
    /// Gets the total bytes tracked by the backing storage, including retained histories.
    /// </summary>
    public long StorageUsage => this.Storage.StorageUsage;

    #endregion

    public StorageMap()
    {
        this.StorageControl = StorageControl.Disabled;
        this.Journal = EmptyJournal.Default;
        this.Storage = EmptyStorage.Default;
        this.enabledStorageMap = false;
    }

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
    {
        if (!reader.TryReadJournalRecord(out JournalRecordType record))
        {
            return false;
        }

        if (record == JournalRecordType.AddItem)
        {
            var pointId = reader.ReadUInt64();
            var typeIdentifier = reader.ReadUInt32();
            if (!this.storageObjects.PointIdChain.TryGetValue(pointId, out var storageObject))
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
                return ((IStructuralObject)storageObject).ProcessJournalRecord(ref reader);
            }
        }

        return false;
    }

    void IStructuralObject.WriteLocator(ref TinyhandWriter writer)
    {
    }

    #endregion

    internal void Enable(StorageControl storageControl, CrystalObjectBase crystalObject, IStorage storage)
    {
        this.StorageControl = storageControl;
        this.CrystalControl = this.StorageControl.CrystalControl;
        this.Journal = this.CrystalControl?.Journal;
        this.Storage = storage;
        this.CrystalObject = crystalObject;
        this.enabledStorageMap = true;
        storageControl.AddStorageMap(this);
    }

    internal async Task<bool> TestJournal(SimpleJournal journal)
    {
        foreach (var x in this.StorageObjects)
        {
            if (!await x.TestJournal(journal))
            {
                return false;
            }
        }

        return true;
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
