// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Contains the settings of one crystal: the file, the backup, the storage, the format, and the save interval.
/// </summary>
/// <remarks>
/// All settings are optional. Without a <see cref="FileConfiguration"/>, the data is only kept in memory.<br/>
/// The settings that apply to all crystals are in <see cref="CrystalOptions"/>.
/// </remarks>
/// <example>
/// <code>
/// context.AddCrystal&lt;AppData&gt;(new CrystalConfiguration(new LocalFileConfiguration("Data/App.th"))
/// {
///     NumberOfHistoryFiles = 3,
///     StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Data/Storage")),
/// });
/// </code>
/// </example>
[TinyhandObject(ImplicitMemberNameAsKey = true, EnumAsString = true)]
public sealed partial record CrystalConfiguration
{
    /// <summary>
    /// Gets the default configuration. It has no file, so the data is only kept in memory.
    /// </summary>
    public static readonly CrystalConfiguration Default = new();

    /// <summary>
    /// Gets the default of <see cref="SaveInterval"/>: 1 hour.
    /// </summary>
    public static readonly TimeSpan DefaultSaveInterval = TimeSpan.FromHours(1); // 1 Hour

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalConfiguration"/> class without a file. Set <see cref="FileConfiguration"/> to save the data.
    /// </summary>
    public CrystalConfiguration()
    {
        this.SaveInterval = DefaultSaveInterval;
        this.FileConfiguration = EmptyFileConfiguration.Default;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalConfiguration"/> class with a snapshot file.
    /// </summary>
    /// <param name="fileConfiguration">The snapshot file, see <see cref="FileConfiguration"/>.</param>
    public CrystalConfiguration(FileConfiguration fileConfiguration)
    {
        this.SaveInterval = DefaultSaveInterval;
        this.FileConfiguration = fileConfiguration;
        this.StorageConfiguration = EmptyStorageConfiguration.Default;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalConfiguration"/> class with a snapshot file and a storage.
    /// </summary>
    /// <param name="fileConfiguration">The snapshot file, see <see cref="FileConfiguration"/>.</param>
    /// <param name="storageConfiguration">The storage for the data of storage points, or <see langword="null"/> for none.</param>
    public CrystalConfiguration(FileConfiguration fileConfiguration, StorageConfiguration? storageConfiguration = null)
    {
        this.SaveInterval = DefaultSaveInterval;
        this.FileConfiguration = fileConfiguration;
        this.StorageConfiguration = storageConfiguration ?? EmptyStorageConfiguration.Default;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalConfiguration"/> class with a format, a snapshot file, and a storage.
    /// </summary>
    /// <param name="saveFormat">The format of the snapshot file.</param>
    /// <param name="fileConfiguration">The snapshot file, see <see cref="FileConfiguration"/>.</param>
    /// <param name="storageConfiguration">The storage for the data of storage points, or <see langword="null"/> for none.</param>
    public CrystalConfiguration(SaveFormat saveFormat, FileConfiguration fileConfiguration, StorageConfiguration? storageConfiguration = null)
    {
        this.SaveFormat = saveFormat;
        this.SaveInterval = DefaultSaveInterval;
        this.FileConfiguration = fileConfiguration;
        this.StorageConfiguration = storageConfiguration ?? EmptyStorageConfiguration.Default;
    }

    /// <summary>
    /// Gets the format of the snapshot file: binary, or UTF-8 text.
    /// The default is <see cref="SaveFormat.Default"/>, which uses <see cref="CrystalOptions.DefaultSaveFormat"/>.
    /// </summary>
    /// <remarks>
    /// Files are read in either format, so the format can be changed later.
    /// However, if the path has no extension, the format also determines the name of the file, and the existing file is not found.
    /// </remarks>
    public SaveFormat SaveFormat { get; init; }

    /// <summary>
    /// Gets a value indicating whether the data is only kept in memory and never saved. The default is <see langword="false"/>.
    /// </summary>
    /// <remarks>Changes are lost when the data is released, for example by <see cref="CrystalControl.StoreAndRelease(CancellationToken)"/>. An existing file is loaded, but never written.</remarks>
    [Key("Volatile")]
    public bool IsVolatile { get; init; }

    /// <summary>
    /// Gets the time between the automatic saves of the crystal. The default is 1 hour, and the minimum is 5 seconds.
    /// </summary>
    /// <remarks>Changes of structural data are saved earlier, after <see cref="CrystalOptions.SaveDelay"/>. The file is only written if the data has changed. The storage points in memory are also saved at this interval, because some changes are not detected.</remarks>
    public TimeSpan SaveInterval { get; init; }

    /// <summary>
    /// Gets the number of snapshots to keep. The default is 1.
    /// </summary>
    /// <remarks>
    /// <b>1 or more</b>: each save writes a new file, named <c>Name.&lt;waypoint&gt;.extension</c>, and then deletes the oldest files.
    /// The waypoint contains a journal position and the hash of the data. If a snapshot is damaged, an older one is loaded.<br/>
    /// <b>0</b>: each save overwrites one file, named <c>Name.extension</c>. The hash is not checked, and the journal is not used.<br/>
    /// The number can be changed later, because existing files of both kinds are loaded. The files of the previous kind are deleted after the next save.
    /// </remarks>
    [Key("NumberOfFileHistories")]
    public int NumberOfHistoryFiles { get; init; } = 1;

    /// <summary>
    /// Gets the snapshot file. The default is <see cref="EmptyFileConfiguration"/>: the data is not saved.
    /// </summary>
    /// <remarks>
    /// If the path is empty or ends with a separator, the name of the data type is used as the file name.
    /// If the file name has no '.', the extension of the format is added: <c>.th</c> for binary data, or <c>.tinyhand</c> for text.<br/>
    /// Each crystal needs its own file.
    /// </remarks>
    public FileConfiguration FileConfiguration { get; init; }

    /// <summary>
    /// Gets the file for the second copy of the data, or <see langword="null"/> to use <see cref="CrystalOptions.DefaultBackupDirectory"/>.
    /// </summary>
    /// <remarks>
    /// The backup is written with each save, and has the same number of history files. A new or empty location receives the data with the next save, even if it has not changed.
    /// It is loaded if the main file is missing, damaged, or older. Without history files, an older main file is not detected. The rules for the path are the same as for <see cref="FileConfiguration"/>.
    /// </remarks>
    public FileConfiguration? BackupFileConfiguration { get; init; }

    /// <summary>
    /// Gets the storage for the data of <see cref="StoragePoint{TData}"/> objects. The default is <see cref="EmptyStorageConfiguration"/>: no storage.
    /// </summary>
    /// <remarks>
    /// Without a storage, the data of a <see cref="StoragePoint{TData}"/> member is saved in the file of the crystal, but the data of a class derived from <see cref="StoragePoint{TData}"/> is <b>not saved</b>.<br/>
    /// The data in the file of the crystal is saved after <see cref="CrystalOptions.SaveDelay"/>, and its changes are not recorded in the journal.<br/>
    /// If a storage is added later, the data in the file of the crystal is moved to it.<br/>
    /// Several crystals can use the same directory. Use equal settings in all of them.
    /// </remarks>
    public StorageConfiguration StorageConfiguration { get; init; } = EmptyStorageConfiguration.Default;

    /// <summary>
    /// Gets a value indicating whether <see cref="UserInterface.ICrystalDataQuery.FailedToLoad(FileConfiguration, CrystalResult)"/> is called if the data was saved before but cannot be loaded.
    /// The default is <see langword="false"/>: new data with default values is created.
    /// </summary>
    /// <remarks>
    /// This only has an effect with <c>PrepareAndLoad(useQuery: true)</c>. If the query returns <see cref="AbortOrContinue.Abort"/>, loading fails, and no new data is saved. Do not access the data afterwards, because <see cref="ICrystal.Data"/> loads it without a query.<br/>
    /// The supplement file records which data was saved, by the name of the type and the file. It contains the last 100 entries.
    /// </remarks>
    public bool RequiredForLoading { get; init; } = false;

    /// <summary>
    /// Gets a value indicating whether snapshots are saved as history files (<see cref="NumberOfHistoryFiles"/> is 1 or more).
    /// </summary>
    public bool HasHistoryFiles => this.NumberOfHistoryFiles > 0;

    [IgnoreMember]
    internal bool IsSingleton { get; init; }
}
