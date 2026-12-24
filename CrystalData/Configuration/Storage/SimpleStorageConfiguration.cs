// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a storage that saves the data of each <see cref="StoragePoint{TData}"/> as a file in a directory.
/// </summary>
/// <remarks>Several crystals can use the same directory. Use equal settings in all of them.</remarks>
/// <example>
/// <code>
/// StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Data/Storage"))
/// {
///     NumberOfHistoryFiles = 2,
/// },
/// </code>
/// </example>
[TinyhandObject]
public partial record SimpleStorageConfiguration : StorageConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleStorageConfiguration"/> class.
    /// </summary>
    /// <param name="directoryConfiguration">The directory of the storage: local, global, or Amazon S3.</param>
    /// <param name="backupDirectoryConfiguration">The directory for the second copy, or <see langword="null"/> to use <see cref="CrystalOptions.DefaultBackupDirectory"/>.</param>
    public SimpleStorageConfiguration(DirectoryConfiguration directoryConfiguration, DirectoryConfiguration? backupDirectoryConfiguration = null)
        : base(directoryConfiguration, backupDirectoryConfiguration)
    {
    }
}
