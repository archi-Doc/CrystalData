// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies the storage in <see cref="CrystalOptions.GlobalStorage"/>, which can be used by all crystals. Use <see cref="Default"/>.
/// </summary>
[TinyhandObject]
public partial record GlobalStorageConfiguration : StorageConfiguration
{
    /// <summary>
    /// Gets the shared instance.
    /// </summary>
    public static readonly GlobalStorageConfiguration Default = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalStorageConfiguration"/> class. Use <see cref="Default"/> instead.
    /// </summary>
    public GlobalStorageConfiguration()
        : base(EmptyDirectoryConfiguration.Default)
    {
    }
}
