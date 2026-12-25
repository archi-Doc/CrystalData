// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The base class of the configurations for the data of <see cref="StoragePoint{TData}"/> objects.
/// </summary>
/// <remarks>
/// <see cref="SimpleStorageConfiguration"/>: a directory with one file for each storage point.<br/>
/// <see cref="GlobalStorageConfiguration"/>: the storage in <see cref="CrystalOptions.GlobalStorage"/>.<br/>
/// <see cref="EmptyStorageConfiguration"/>: no storage.<br/>
/// Configurations of the same directory share one storage, even if its path is written differently (e.g. relative and absolute), so the other settings must be equal, too.
/// </remarks>
[TinyhandUnion("EmptyStorage", typeof(EmptyStorageConfiguration))]
[TinyhandUnion("SimpleStorage", typeof(SimpleStorageConfiguration))]
[TinyhandUnion("GlobalStorage", typeof(GlobalStorageConfiguration))]
public abstract partial record StorageConfiguration
{
    #region MainDirectoryComparer

    /// <summary>
    /// Compares storage configurations by <see cref="StorageConfiguration.DirectoryConfiguration"/> only.
    /// </summary>
    public class MainDirectoryComparer : IEqualityComparer<StorageConfiguration>
    {
        /// <summary>
        /// Gets the shared instance.
        /// </summary>
        public static readonly MainDirectoryComparer Instance = new();

        /// <summary>
        /// Determines whether two configurations have the same primary directory.
        /// </summary>
        /// <param name="x">The first configuration.</param>
        /// <param name="y">The second configuration.</param>
        /// <returns><see langword="true"/> if the directories are equal, or both configurations are <see langword="null"/>; otherwise, <see langword="false"/>.</returns>
        public bool Equals(StorageConfiguration? x, StorageConfiguration? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }
            else if (x is null || y is null)
            {
                return false;
            }

            return x.DirectoryConfiguration.Equals(y.DirectoryConfiguration);
        }

        /// <summary>
        /// Returns the hash code of the primary directory.
        /// </summary>
        /// <param name="obj">The configuration.</param>
        /// <returns>The hash code.</returns>
        public int GetHashCode(StorageConfiguration obj)
        {
            return obj.DirectoryConfiguration.GetHashCode();
        }
    }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageConfiguration"/> class.
    /// </summary>
    /// <param name="directoryConfiguration">The directory of the storage.</param>
    /// <param name="backupDirectoryConfiguration">The directory for the second copy, or <see langword="null"/> to use <see cref="CrystalOptions.DefaultBackupDirectory"/>.</param>
    public StorageConfiguration(DirectoryConfiguration directoryConfiguration, DirectoryConfiguration? backupDirectoryConfiguration = null)
    {
        this.DirectoryConfiguration = directoryConfiguration;
        this.BackupDirectoryConfiguration = backupDirectoryConfiguration;
    }

    /// <summary>
    /// Gets the directory of the storage. Do not put other files in it, because it is deleted together with the crystal.
    /// </summary>
    /// <remarks>After a crash, files with the names of storage files that are not listed in the metadata are deleted. If metadata has been lost, they are kept.</remarks>
    [Key("Directory")]
    public DirectoryConfiguration DirectoryConfiguration { get; init; }

    /// <summary>
    /// Gets the directory for the second copy, or <see langword="null"/> to use <see cref="CrystalOptions.DefaultBackupDirectory"/>.
    /// </summary>
    [Key("BackupDirectory")]
    public DirectoryConfiguration? BackupDirectoryConfiguration { get; init; }

    /// <summary>
    /// Gets the number of versions to keep of each storage point: 1 (default) to 3.
    /// </summary>
    /// <remarks>With older versions, a damaged file can be rebuilt as long as the journal contains all changes since then. With only one version, a storage point can lose its data if the journal file with the location of its new file is damaged after a crash.</remarks>
    [MemberNameAsKey]
    public int NumberOfHistoryFiles { get; init; } = 1;
}
