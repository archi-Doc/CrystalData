// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies that a crystal has no storage. This is the default.
/// </summary>
/// <remarks>
/// The data of a <see cref="StoragePoint{TData}"/> member is saved in the file of the crystal, but the data of a class derived from <see cref="StoragePoint{TData}"/> is <b>not saved</b>.
/// </remarks>
[TinyhandObject]
public partial record EmptyStorageConfiguration : StorageConfiguration
{
    /// <summary>
    /// Gets the shared instance.
    /// </summary>
    public static readonly EmptyStorageConfiguration Default = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyStorageConfiguration"/> class. Use <see cref="Default"/> instead.
    /// </summary>
    public EmptyStorageConfiguration()
        : base(EmptyDirectoryConfiguration.Default)
    {
    }
}
