// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies where data was loaded from.
/// </summary>
public enum CrystalSource
{
    /// <summary>
    /// The data was not loaded.
    /// </summary>
    None,

    /// <summary>
    /// A snapshot file.
    /// </summary>
    File,

    /// <summary>
    /// A storage.
    /// </summary>
    Storage,

    /// <summary>
    /// The journal.
    /// </summary>
    Journal,
}
