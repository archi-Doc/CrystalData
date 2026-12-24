// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Contains the settings that apply to all crystals, such as the data directory, the save delay, and the memory limit.
/// </summary>
/// <remarks>
/// Set the options with <see cref="ICrystalConfigurationContext.SetCrystalOptions(CrystalOptions)"/>, which replaces all of them.<br/>
/// The settings of one crystal are in <see cref="CrystalConfiguration"/>.
/// </remarks>
/// <example>
/// <code>
/// new CrystalUnit.Builder().ConfigureCrystal(context =&gt;
/// {
///     context.SetCrystalOptions(new CrystalOptions
///     {
///         DataDirectory = "Data",
///         SaveDelay = TimeSpan.FromSeconds(10),
///     });
/// });
/// </code>
/// </example>
public partial record class CrystalOptions
{
    /// <summary>
    /// The default of <see cref="MemoryUsageLimit"/>: 500 MiB.
    /// </summary>
    public const int DefaultMemoryUsageLimit = 1024 * 1024 * 500; // 500MB

    /// <summary>
    /// Gets the default of <see cref="SaveInterval"/>: 1 hour.
    /// </summary>
    public static readonly TimeSpan DefaultSaveInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the default of <see cref="SaveDelay"/>: 1 minute.
    /// </summary>
    public static readonly TimeSpan DefaultSaveDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalOptions"/> class with the default settings.
    /// </summary>
    public CrystalOptions()
    {
        this.FilerTimeout = TimeSpan.FromSeconds(3); // await this.Add(job).ConfigureAwait(false);
        this.TimeoutUntilForcedRelease = TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Gets a value indicating whether each file operation is logged, for debugging. The default is <see langword="false"/>.
    /// </summary>
    public bool EnableFilerLogger { get; init; } = false;

    /// <summary>
    /// Gets the directory that is the base of relative local paths. An empty string (default) means the current directory.
    /// </summary>
    /// <remarks>
    /// If <see cref="ICrystalConfigurationContext.SetCrystalOptions(CrystalOptions)"/> is not called, the data directory of Arc.Unit is used, which can be set with the command-line option <c>-DataDirectory</c>.<br/>
    /// Each application and each <see cref="CrystalControl"/> needs its own directory.
    /// </remarks>
    public string DataDirectory { get; init; } = string.Empty;

    /// <summary>
    /// Gets the maximum time to wait for a file operation of a storage or an <see cref="ISingleFiler"/>. The default is 3 seconds.
    /// </summary>
    /// <remarks>After this time, the operation returns <see cref="CrystalResult.Aborted"/>, but it can still be completed in the background.</remarks>
    public TimeSpan FilerTimeout { get; init; }

    /// <summary>
    /// Gets the maximum size of the data of storage points in memory, in bytes. The default is 500 MiB.
    /// </summary>
    /// <remarks>
    /// Above the limit, the least recently used data is saved and removed from memory. Locked and pinned data stays, so the limit can be exceeded.
    /// The limit is compared with the estimate in <see cref="StorageControl.MemoryUsage"/>. The data of crystals is not included.
    /// </remarks>
    public long MemoryUsageLimit { get; init; } = DefaultMemoryUsageLimit;

    /// <summary>
    /// Gets the number of crystals that <see cref="CrystalControl.Store(CancellationToken)"/> and similar methods save at the same time. The default is 8.
    /// </summary>
    public int MaxConcurrentUnloads { get; init; } = 8;

    /// <summary>
    /// Gets the time that <see cref="CrystalControl.StoreAndRelease(CancellationToken)"/> and <see cref="CrystalControl.StoreAndRip(CancellationToken)"/> wait for the writers of <c>RepeatableRead</c> collections. The default is 10 seconds.
    /// </summary>
    /// <remarks>
    /// After this time, the data is saved and released by force, and changes that a writer commits later are lost.
    /// For locked storage points, the methods always wait until the scopes are disposed.
    /// </remarks>
    public TimeSpan TimeoutUntilForcedRelease { get; init; }

    /// <summary>
    /// Gets the time from a change of structural data to its automatic save. The default is 1 minute.
    /// </summary>
    /// <remarks>
    /// All changes during this time are saved together. The same time is used for <c>AddToSaveQueue()</c>, and for the next attempt after a failed save.<br/>
    /// Without a journal, a crash can lose the changes of this time.
    /// </remarks>
    public TimeSpan SaveDelay { get; init; } = DefaultSaveDelay;

    /// <summary>
    /// Gets the value of <see cref="StorageControl.SaveInterval"/>. <b>It has no effect on the saves.</b> Use <see cref="CrystalConfiguration.SaveInterval"/> instead.
    /// </summary>
    public TimeSpan SaveInterval { get; init; } = DefaultSaveInterval;

    /// <summary>
    /// Gets the format of crystals whose <see cref="CrystalConfiguration.SaveFormat"/> is <see cref="SaveFormat.Default"/>. The default is <see cref="SaveFormat.Binary"/>.
    /// </summary>
    public SaveFormat DefaultSaveFormat { get; init; } = SaveFormat.Binary;

    /// <summary>
    /// Gets the directory for the backups of all crystals, storages, and the journal, or <see langword="null"/> (default) for no backups.
    /// </summary>
    /// <remarks>
    /// It applies to configurations without their own backup. Each backup has the same relative path as the main file.
    /// The supplement file is not included, see <see cref="BackupSupplementFile"/>.
    /// </remarks>
    public DirectoryConfiguration? DefaultBackupDirectory { get; init; }

    /// <summary>
    /// Gets the file for the metadata, or <see langword="null"/> (default) for <c>CrystalData.Supplement</c> in <see cref="DataDirectory"/>.
    /// </summary>
    /// <remarks>
    /// It records which data was saved, and whether the shutdown was clean. A second file with the extension <c>.Rip</c> exists after a clean shutdown.
    /// If the file is lost, the data is still loaded, and the journal is applied.
    /// </remarks>
    public FileConfiguration? SupplementFile { get; init; }

    /// <summary>
    /// Gets the file for the second copy of the metadata, or <see langword="null"/> (default) for none. <see cref="DefaultBackupDirectory"/> does not include it.
    /// </summary>
    public FileConfiguration? BackupSupplementFile { get; init; }

    /// <summary>
    /// Gets the base directory of <see cref="GlobalFileConfiguration"/> and <see cref="GlobalDirectoryConfiguration"/>. The default is <see cref="DataDirectory"/>.
    /// </summary>
    public DirectoryConfiguration GlobalDirectory { get; init; } = new LocalDirectoryConfiguration();

    /// <summary>
    /// Gets the storage of the crystals with <see cref="GlobalStorageConfiguration.Default"/>. The default is the directory <c>Storage</c> in <see cref="DataDirectory"/>.
    /// </summary>
    public StorageConfiguration GlobalStorage { get; init; } = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Storage"));
}
