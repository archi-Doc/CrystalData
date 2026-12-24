// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// A collection of keys and values with a maximum size, see <see cref="MonoData{TIdentifier, TDatum}"/>.
/// </summary>
/// <typeparam name="TIdentifier">The type of the keys.</typeparam>
/// <typeparam name="TDatum">The type of the values.</typeparam>
public interface IMonoData<TIdentifier, TDatum>
{
    /// <summary>
    /// Gets the number of entries.
    /// </summary>
    int Count { get; }

    /// <summary>
    /// Sets the maximum number of entries. If there are more entries, the oldest ones are removed.
    /// </summary>
    /// <param name="capacity">The maximum number of entries. With 0, nothing is stored.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is negative.</exception>
    void SetCapacity(int capacity);

    /// <summary>
    /// Adds an entry, or replaces its value. In both cases, the entry becomes the newest one.
    /// </summary>
    /// <param name="id">The key.</param>
    /// <param name="value">The value.</param>
    /// <remarks>If the maximum number of entries is exceeded, the oldest entry is removed.</remarks>
    void Set(in TIdentifier id, in TDatum value);

    /// <summary>
    /// Gets the value of a key. The order of the entries does not change.
    /// </summary>
    /// <param name="id">The key.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the value; otherwise, the default value.</param>
    /// <returns><see langword="true"/> if the key exists; otherwise, <see langword="false"/>.</returns>
    bool TryGet(in TIdentifier id, out TDatum value);

    /// <summary>
    /// Removes an entry.
    /// </summary>
    /// <param name="id">The key.</param>
    /// <returns><see langword="true"/> if the entry was removed; <see langword="false"/> if the key does not exist.</returns>
    bool Remove(in TIdentifier id);
}
