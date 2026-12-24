// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a journal that is written to files in a directory. It restores the changes made after the last snapshots if the process ends without a clean shutdown.
/// </summary>
/// <remarks>
/// One journal is used for all crystals. A crystal uses it if its data type is structural, <see cref="CrystalConfiguration.NumberOfHistoryFiles"/> is 1 or more, and <see cref="CrystalConfiguration.IsVolatile"/> is <see langword="false"/>.<br/>
/// <b>Journal files are never deleted.</b> To free the space, delete the directory after a clean shutdown, while the application is not running.
/// </remarks>
/// <example>
/// <code>
/// context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("Data/Journal")));
/// </code>
/// </example>
[TinyhandObject]
public partial record SimpleJournalConfiguration : JournalConfiguration
{
    /// <summary>
    /// The default of <see cref="JournalCapacityInMBs"/>: 256 MB.
    /// </summary>
    public const int DefaultJournalCapacityInMBs = 256; // 256 MB

    /// <summary>
    /// The default and minimum of <see cref="SaveIntervalInMilliseconds"/>: 1 second.
    /// </summary>
    public const int DefaultSaveIntervalInMilliseconds = 1_000;

    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleJournalConfiguration"/> class without a directory. This constructor is used for deserialization.
    /// </summary>
    public SimpleJournalConfiguration()
        : this(EmptyDirectoryConfiguration.Default, 0)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleJournalConfiguration"/> class.
    /// </summary>
    /// <param name="directoryConfiguration">The directory of the journal. Use it only for the journal.</param>
    /// <param name="journalCapacityInMBs">The capacity in megabytes. It has no effect at present. The minimum is 256.</param>
    /// <param name="saveIntervalInMilliseconds">The time between the writes to the files. The minimum is 1,000.</param>
    public SimpleJournalConfiguration(DirectoryConfiguration directoryConfiguration, int journalCapacityInMBs = DefaultJournalCapacityInMBs, int saveIntervalInMilliseconds = DefaultSaveIntervalInMilliseconds)
        : base()
    {
        this.DirectoryConfiguration = directoryConfiguration;

        this.JournalCapacityInMBs = journalCapacityInMBs;
        if (this.JournalCapacityInMBs < DefaultJournalCapacityInMBs)
        {
            this.JournalCapacityInMBs = DefaultJournalCapacityInMBs;
        }

        this.SaveIntervalInMilliseconds = saveIntervalInMilliseconds;
        if (this.SaveIntervalInMilliseconds < DefaultSaveIntervalInMilliseconds)
        {
            this.SaveIntervalInMilliseconds = DefaultSaveIntervalInMilliseconds;
        }
    }

    /// <summary>
    /// Gets or sets the directory of the journal.
    /// </summary>
    [MemberNameAsKey]
    public DirectoryConfiguration DirectoryConfiguration { get; protected set; }

    /// <summary>
    /// Gets the directory for the second copy of the journal, or <see langword="null"/> to use <see cref="CrystalOptions.DefaultBackupDirectory"/>.
    /// </summary>
    /// <remarks>At the start, files that are missing in the main directory are copied from the backup.</remarks>
    [MemberNameAsKey]
    public DirectoryConfiguration? BackupDirectoryConfiguration { get; init; }

    /// <summary>
    /// Gets or sets the capacity of the journal in megabytes.
    /// </summary>
    /// <remarks><b>This value has no effect at present.</b> Journal files are kept until the application deletes them.</remarks>
    [MemberNameAsKey]
    public int JournalCapacityInMBs { get; protected set; }

    /// <summary>
    /// Gets or sets the time between the writes to the files, in milliseconds. The default and minimum is 1,000.
    /// </summary>
    /// <remarks>A crash can lose the changes of this time.</remarks>
    [MemberNameAsKey]
    public int SaveIntervalInMilliseconds { get; protected set; }

    /// <summary>
    /// Gets or sets the maximum size of one change in bytes: 16 KB.
    /// </summary>
    /// <remarks>A larger change is not journaled, and an error is logged. It is saved with the next snapshot. Keep large data in a <see cref="StoragePoint{TData}"/>.</remarks>
    [IgnoreMember]
    public int MaxRecordLength { get; protected set; } = 1024 * 16; // 16 KB

    /// <summary>
    /// Gets or sets the size of a completed journal file in bytes: 16 MB. Smaller files are merged up to this size.
    /// </summary>
    [IgnoreMember]
    public int CompleteBookLength { get; protected set; } = 1024 * 1024 * 16; // 16 MB

    /// <summary>
    /// Gets or sets the maximum size of the journal files that are kept in memory after they have been written, in bytes: 64 MB.
    /// </summary>
    [IgnoreMember]
    public int MaxMemoryCapacity { get; protected set; } = 1024 * 1024 * 64; // 64 MB
}
