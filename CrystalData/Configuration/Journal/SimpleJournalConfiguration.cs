// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a journal that is written to files in a directory. It restores the changes made after the last snapshots if the process ends without a clean shutdown.
/// </summary>
/// <remarks>
/// One journal is used for all crystals. A crystal uses it if its data type is structural, <see cref="CrystalConfiguration.NumberOfHistoryFiles"/> is 1 or more, and <see cref="CrystalConfiguration.IsVolatile"/> is <see langword="false"/>.<br/>
/// The size is limited: the oldest files are deleted after their changes have been saved, see <see cref="JournalCapacityInMBs"/>.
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
    /// <param name="journalCapacityInMBs">The maximum size in megabytes, see <see cref="JournalCapacityInMBs"/>. The minimum is 256.</param>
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
    /// <remarks>
    /// It has the same maximum size as the main directory. At the start, files that are missing in the main directory are copied from the backup.<br/>
    /// While one of the directories fails, the journal is still written to the other one. Files that are missing in the backup are copied in the background, if their changes have not been saved in snapshots and storage files.
    /// </remarks>
    [MemberNameAsKey]
    public DirectoryConfiguration? BackupDirectoryConfiguration { get; init; }

    /// <summary>
    /// Gets or sets the maximum size of the journal in megabytes. The default and minimum is 256.
    /// </summary>
    /// <remarks>
    /// The oldest files are deleted, but only after all changes in them have been saved in snapshots and storage files. If necessary, data is saved earlier than usual. To keep all files, use <see cref="int.MaxValue"/>.<br/>
    /// The journal can exceed this size while data cannot be saved, for example because a storage point stays locked after a change, and after a crash, until all crystals with journaled changes have been loaded. A warning is logged if the journal becomes twice as large.<br/>
    /// A damaged snapshot can be rebuilt from an older one only if the journal still contains all changes since then.
    /// </remarks>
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
    /// <remarks>A larger change is not journaled, and an error is logged. The crystal or the storage point is saved within about a second instead. Keep large data in a <see cref="StoragePoint{TData}"/>.</remarks>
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
