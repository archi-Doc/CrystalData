// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Describes the states of the data of a <see cref="StoragePoint{TData}"/>. It is not used by the API at present.
/// </summary>
public enum StoragePointState
{
    /// <summary>
    /// The crystal has no storage. The data is a part of the crystal.
    /// </summary>
    Disabled,

    /// <summary>
    /// The data is in the storage, and not in memory.
    /// </summary>
    OnStorage,

    /// <summary>
    /// The data is in memory.
    /// </summary>
    InMemory,

    /// <summary>
    /// The data is in memory, and locked.
    /// </summary>
    Locked,

    /// <summary>
    /// The storage has been shut down.
    /// </summary>
    Rip,
}
