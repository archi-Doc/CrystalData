// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1401 // Fields should be private

using Tinyhand.IO;

namespace CrystalData;

/// <summary>
/// A thread-safe collection of keys and values with a maximum size. When it is full, the oldest entry is removed.
/// </summary>
/// <typeparam name="TIdentifier">The type of the keys.</typeparam>
/// <typeparam name="TDatum">The type of the values.</typeparam>
/// <remarks>
/// <b>Set the capacity</b>: the default is 0, which stores nothing. Setting a value makes the entry the newest one, reading does not.<br/>
/// Tinyhand can serialize it, so it can be a member of saved data. Its changes are not detected: they are saved with the next snapshot, or after <c>crystal.AddToSaveQueue()</c>.
/// </remarks>
/// <example>
/// <code>
/// var cache = new MonoData&lt;int, string&gt;(capacity: 2);
/// cache.Set(1, "A");
/// cache.Set(2, "B");
/// cache.Set(3, "C"); // Removes the oldest entry.
/// var found = cache.TryGet(1, out _); // false
/// </code>
/// </example>
[TinyhandObject]
public partial class MonoData<TIdentifier, TDatum> : IMonoData<TIdentifier, TDatum>, ITinyhandSerializable<MonoData<TIdentifier, TDatum>>, ITinyhandCloneable<MonoData<TIdentifier, TDatum>>, ITinyhandSingleLayoutSerializable
{
    [ValueLinkObject(Isolation = IsolationLevel.Serializable)]
    private sealed partial class Item
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="Item"/> class.
        /// </summary>
        /// <param name="key">The identifier.</param>
        /// <param name="datum">The data associated with the key.</param>
        [Link(Primary = true, Name = "Queue", Type = ChainType.QueueList)]
        public Item(TIdentifier key, TDatum datum)
        {
            this.Key = key;
            this.Datum = datum;
        }

        [Link(Type = ChainType.Unordered)]
        internal TIdentifier Key = default!;

        internal TDatum Datum = default!;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MonoData{TIdentifier, TDatum}"/> class with a capacity of 0. Call <see cref="SetCapacity(int)"/> before you add entries.
    /// </summary>
    public MonoData()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MonoData{TIdentifier, TDatum}"/> class.
    /// </summary>
    /// <param name="capacity">The maximum number of entries. With 0, nothing is stored.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is negative.</exception>
    public MonoData(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        this.capacity = capacity;
    }

    static void ITinyhandSerializable<MonoData<TIdentifier, TDatum>>.Serialize(ref TinyhandWriter writer, scoped ref MonoData<TIdentifier, TDatum>? value, TinyhandSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNil();
            return;
        }

        using (value.lockObject.EnterScope())
        {
            writer.WriteArrayHeader(2);
            writer.Write(value.capacity);
            writer.WriteArrayHeader(value.goshujin.QueueChain.Count);
            foreach (var item in value.goshujin.QueueChain)
            {
                writer.WriteArrayHeader(2);
                TinyhandSerializer.Serialize(ref writer, item.Key, options);
                TinyhandSerializer.Serialize(ref writer, item.Datum, options);
            }
        }
    }

    static void ITinyhandSerializable<MonoData<TIdentifier, TDatum>>.Deserialize(ref TinyhandReader reader, scoped ref MonoData<TIdentifier, TDatum>? value, TinyhandSerializerOptions options)
    {
        if (reader.TryReadNil())
        {
            return;
        }

        value ??= new();
        var start = reader.Fork();
        Item.GoshujinClass? g = default;
        var capacity = 0;
        try
        {
            var length = reader.ReadArrayHeader();
            if (length >= 2)
            {
                capacity = reader.ReadInt32();
                ArgumentOutOfRangeException.ThrowIfNegative(capacity);
                var count = reader.ReadArrayHeader();
                if (count > capacity)
                {
                    throw new InvalidDataException("The entry count exceeds the collection capacity.");
                }

                g = new();
                for (var i = 0; i < count; i++)
                {
                    var itemLength = reader.ReadArrayHeader();
                    if (itemLength < 2)
                    {
                        g = null;
                        break;
                    }

                    var key = TinyhandSerializer.Deserialize<TIdentifier>(ref reader, options)!;
                    var datum = TinyhandSerializer.Deserialize<TDatum>(ref reader, options)!;
                    if (g.KeyChain.TryGetValue(key, out _))
                    {
                        throw new InvalidDataException("The collection contains a duplicate key.");
                    }

                    g.Add(new(key, datum));
                    while (itemLength-- > 2)
                    {// Unknown elements
                        reader.Skip();
                    }
                }

                while (g is not null && length-- > 2)
                {// Unknown elements
                    reader.Skip();
                }
            }
        }
        catch
        {
            g = null;
        }

        if (g is null)
        {// Invalid data: the whole value is skipped, so that the data after this value is read correctly.
            reader = start;
            reader.Skip();
            return;
        }

        using (value.lockObject.EnterScope())
        {
            value.goshujin = g;
            Volatile.Write(ref value.capacity, capacity);
        }
    }

    static MonoData<TIdentifier, TDatum>? ITinyhandCloneable<MonoData<TIdentifier, TDatum>>.Clone(scoped ref MonoData<TIdentifier, TDatum>? value, TinyhandSerializerOptions options)
    {// The generated method would create an empty object, since it copies only the members with keys.
        if (value is null)
        {
            return null;
        }

        using (value.lockObject.EnterScope())
        {
            var clone = new MonoData<TIdentifier, TDatum>(value.capacity);
            foreach (var item in value.goshujin.QueueChain)
            {
                clone.goshujin.Add(new(TinyhandSerializer.Clone(item.Key, options)!, TinyhandSerializer.Clone(item.Datum, options)!));
            }

            return clone;
        }
    }

    /// <inheritdoc/>
    public int Count
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                return this.goshujin.QueueChain.Count;
            }
        }
    }

    /// <summary>
    /// Gets the maximum number of entries.
    /// </summary>
    [IgnoreMember]
    public int Capacity => Volatile.Read(ref this.capacity);

    [IgnoreMember]
    private readonly Lock lockObject = new();

    [IgnoreMember]
    private Item.GoshujinClass goshujin = new();

    [IgnoreMember]
    private int capacity;

    /// <inheritdoc/>
    public void SetCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        using (this.lockObject.EnterScope())
        {
            Volatile.Write(ref this.capacity, capacity);
            while (this.goshujin.QueueChain.Count > capacity)
            {
                this.goshujin.QueueChain.Dequeue().Goshujin = null;
            }
        }
    }

    /// <inheritdoc/>
    public void Set(in TIdentifier id, in TDatum value)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.capacity == 0)
            {
                return;
            }

            if (this.goshujin.KeyChain.TryGetValue(id, out var item))
            {// Update
                item.Datum = value;
                this.goshujin.QueueChain.Enqueue(item); // Moves the entry to the end.
            }
            else
            {// New
                item = new Item(id, value);
                this.goshujin.Add(item);

                if (this.goshujin.QueueChain.Count > this.capacity)
                {// Remove the oldest item;
                    this.goshujin.QueueChain.Dequeue().Goshujin = null;
                }
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGet(in TIdentifier id, out TDatum value)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.goshujin.KeyChain.TryGetValue(id, out var item))
            {// Get
                value = item.Datum;
                return true;
            }
        }

        value = default!;
        return false;
    }

    /// <inheritdoc/>
    public bool Remove(in TIdentifier id)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.goshujin.KeyChain.TryGetValue(id, out var item))
            {
                item.Goshujin = null;
                return true;
            }
            else
            {
                return false;
            }
        }
    }
}
