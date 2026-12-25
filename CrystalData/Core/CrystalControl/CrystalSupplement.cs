// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Text;
using Arc;

namespace CrystalData.Supplement;

/// <summary>
/// Contains the metadata of the crystals: which data was saved, and whether the previous shutdown was clean. CrystalData updates it.
/// </summary>
/// <remarks>It is saved in <see cref="CrystalOptions.SupplementFile"/>.</remarks>
public sealed partial class CrystalSupplement
{
    /// <summary>
    /// The default file name: <c>CrystalData.Supplement</c>.
    /// </summary>
    public const string DefaultSupplementFileName = "CrystalData.Supplement";

    /// <summary>
    /// The extension of the file that marks a clean shutdown: <c>.Rip</c>. The file is written by <see cref="CrystalControl.StoreAndRip(CancellationToken)"/>, and deleted at the next start.
    /// </summary>
    public const string RipSuffix = ".Rip";
    private const int ItemLimit = 100;
    private static readonly SaveFormat Format = SaveFormat.Binary; // SaveFormat.Utf8;

    [TinyhandObject(LockMemberName = "lockObject")]
    private sealed partial class Data
    {
#pragma warning disable SA1401 // Fields should be private

        [TinyhandObject]
        [ValueLinkObject]
        private sealed partial class IdentifierItem
        {
            [Key(0)]
            [Link(Unique = true, Type = ChainType.Unordered)]
            public ulong Identifier;

            [Key(1)]
            public ulong JournalPosition;

            [Link(Name = "Timeline", Primary = true, Type = ChainType.QueueList)]
            public IdentifierItem()
            {
            }

            public IdentifierItem(ulong identifier, ulong journalPosition)
            {
                this.Identifier = identifier;
                this.JournalPosition = journalPosition;
            }
        }

        [TinyhandObject]
        [ValueLinkObject]
        private sealed partial class PlaneItem
        {
            [Key(0)]
            [Link(Unique = true, Type = ChainType.Unordered)]
            public uint Plane;

            [Key(1)]
            public Waypoint Waypoint0;

            [Key(2)]
            public ulong LeadingJournalPosition0;

            [Key(3)]
            public Waypoint Waypoint1;

            [Key(4)]
            public ulong LeadingJournalPosition1;

            [Key(5)]
            public Waypoint Waypoint2;

            [Key(6)]
            public ulong LeadingJournalPosition2;

            [Link(Name = "Timeline", Primary = true, Type = ChainType.QueueList)]
            public PlaneItem()
            {
            }

            public PlaneItem(uint plane)
            {
                this.Plane = plane;
            }
        }

#pragma warning restore SA1401 // Fields should be private

        #region FieldAndProperty

        private readonly Lock lockObject = new();

        [Key(0)]
        private IdentifierItem.GoshujinClass identifierItems = new();

        [Key(1)]
        private PlaneItem.GoshujinClass planeItems = new();

        [Key(2)]
        private ulong obsoleteJournalPosition;

        public ulong ObsoleteJournalPosition
        {
            get
            {
                using (this.lockObject.EnterScope())
                {
                    return this.obsoleteJournalPosition;
                }
            }
        }

        #endregion

        public void ReportStored<TData>(FileConfiguration fileConfiguration, ulong journalPosition)
        {
            var identifier = GetIdentifier<TData>(fileConfiguration);
            using (this.lockObject.EnterScope())
            {
                if (this.identifierItems.IdentifierChain.FindFirst(identifier) is { } item)
                {// Move to the end of the queue.
                    item.JournalPosition = journalPosition;
                    this.identifierItems.TimelineChain.Enqueue(item);
                }
                else
                {// New item.
                    this.identifierItems.Add(new(identifier, journalPosition));
                    while (this.identifierItems.Count > ItemLimit)
                    {// Remove the oldest item.
                        this.identifierItems.TimelineChain.Peek().Goshujin = default;
                    }
                }
            }
        }

        public void RemoveStored<TData>(FileConfiguration fileConfiguration)
        {
            var identifier = GetIdentifier<TData>(fileConfiguration);
            using (this.lockObject.EnterScope())
            {
                this.identifierItems.IdentifierChain.FindFirst(identifier)?.Goshujin = default;
            }
        }

        public bool TryGetStoredJournalPosition<TData>(FileConfiguration fileConfiguration, out ulong journalPosition)
        {
            var identifier = GetIdentifier<TData>(fileConfiguration);
            using (this.lockObject.EnterScope())
            {
                if (this.identifierItems.IdentifierChain.FindFirst(identifier) is { } item)
                {
                    journalPosition = item.JournalPosition;
                    return true;
                }
                else
                {
                    journalPosition = 0;
                    return false;
                }
            }
        }

        public ulong GetLeadingPosition(ref Waypoint waypoint)
        {
            var leadingJournalPosition = waypoint.JournalPosition;
            using (this.lockObject.EnterScope())
            {
                if (!this.planeItems.PlaneChain.TryGetValue(waypoint.Plane, out var planeItem))
                {
                    return leadingJournalPosition;
                }

                if (planeItem.Waypoint0.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(planeItem.LeadingJournalPosition0) < 0)
                    {
                        leadingJournalPosition = planeItem.LeadingJournalPosition0;
                    }
                }
                else if (planeItem.Waypoint1.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(planeItem.LeadingJournalPosition1) < 0)
                    {
                        leadingJournalPosition = planeItem.LeadingJournalPosition1;
                    }
                }
                else if (planeItem.Waypoint2.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(planeItem.LeadingJournalPosition2) < 0)
                    {
                        leadingJournalPosition = planeItem.LeadingJournalPosition2;
                    }
                }
            }

            return leadingJournalPosition;
        }

        public ulong SetLeadingPosition(ref Waypoint waypoint, ulong leadingJournalPosition)
        {
            leadingJournalPosition = Math.Max(leadingJournalPosition, waypoint.JournalPosition);

            using (this.lockObject.EnterScope())
            {
                if (this.planeItems.PlaneChain.TryGetValue(waypoint.Plane, out var item))
                {// Move to the end of the queue.
                    this.planeItems.TimelineChain.Enqueue(item);
                }
                else
                {// New item.
                    item = new(waypoint.Plane);
                    item.Goshujin = this.planeItems;
                    while (this.planeItems.Count > ItemLimit)
                    {// Remove the oldest item.
                        this.planeItems.TimelineChain.Peek().Goshujin = default;
                    }
                }

                if (item.Waypoint0.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(item.LeadingJournalPosition0) > 0)
                    {
                        item.LeadingJournalPosition0 = leadingJournalPosition;
                    }
                }
                else if (item.Waypoint1.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(item.LeadingJournalPosition1) > 0)
                    {
                        item.LeadingJournalPosition1 = leadingJournalPosition;
                    }
                }
                else if (item.Waypoint2.Equals(ref waypoint))
                {
                    if (leadingJournalPosition.CircularCompareTo(item.LeadingJournalPosition2) > 0)
                    {
                        item.LeadingJournalPosition2 = leadingJournalPosition;
                    }
                }
                else
                {// New waypoint.
                    if (waypoint.JournalPosition.CircularCompareTo(item.Waypoint0.JournalPosition) > 0)
                    {
                        item.Waypoint2 = item.Waypoint1;
                        item.LeadingJournalPosition2 = item.LeadingJournalPosition1;
                        item.Waypoint1 = item.Waypoint0;
                        item.LeadingJournalPosition1 = item.LeadingJournalPosition0;
                        item.Waypoint0 = waypoint;
                        item.LeadingJournalPosition0 = leadingJournalPosition;
                    }
                }
            }

            return leadingJournalPosition;
        }

        public void SetObsoletePosition(ulong journalPosition)
        {
            using (this.lockObject.EnterScope())
            {
                this.obsoleteJournalPosition = Arc.BaseHelper.CircularMax(this.obsoleteJournalPosition, journalPosition);
            }
        }

        public bool LimitLeadingPosition(ulong journalPosition)
        {
            var isLimited = false;
            using (this.lockObject.EnterScope())
            {
                Limit(ref this.obsoleteJournalPosition);
                foreach (var x in this.identifierItems)
                {// Snapshots ahead of the journal are saved again at the current position. They must not be regarded as outdated later.
                    Limit(ref x.JournalPosition);
                }

                foreach (var x in this.planeItems)
                {
                    Limit(ref x.LeadingJournalPosition0);
                    Limit(ref x.LeadingJournalPosition1);
                    Limit(ref x.LeadingJournalPosition2);
                }
            }

            return isLimited;

            void Limit(ref ulong leadingJournalPosition)
            {
                if (leadingJournalPosition.CircularCompareTo(journalPosition) > 0)
                {
                    leadingJournalPosition = journalPosition;
                    isLimited = true;
                }
            }
        }
    }

    #region FieldAndProperty

    private readonly CrystalControl crystalControl;
    private readonly ILogger logger;
    private int ripCount;
    private ulong storedHash; // The hash of the data that was written to both files, or 0 if it is not known.
    private Data data = new();
    private ISingleFiler? mainFiler;
    private ISingleFiler? backupFiler;
    private ISingleFiler? ripFiler;
    private FileConfiguration? mainConfiguration;
    private FileConfiguration? backupConfiguration;

    /// <summary>
    /// Gets a value indicating whether the previous shutdown was clean. If it was not, the journal is applied at the start.
    /// </summary>
    public bool IsRip => this.ripCount > 0;

    /// <summary>
    /// Gets a value indicating whether the supplement file was found and loaded.
    /// </summary>
    public bool IsSupplementLoaded { get; private set; }

    /// <summary>
    /// Gets the journal position before which all records are obsolete, or 0 if it is unknown.<br/>
    /// The changes before this position are included in the latest snapshots and storage files, so the journal files that contain them may have been deleted.
    /// </summary>
    internal ulong ObsoleteJournalPosition => this.data.ObsoleteJournalPosition;

    #endregion

    internal CrystalSupplement(CrystalControl crystalControl)
    {
        this.crystalControl = crystalControl;
        this.logger = this.crystalControl.LogUnit.RootLogService.GetLogger<CrystalSupplement>();
    }

    /// <summary>
    /// Gets the journal position at which a crystal was last saved.
    /// </summary>
    /// <typeparam name="TData">The data type of the crystal.</typeparam>
    /// <param name="fileConfiguration">The snapshot file of the crystal.</param>
    /// <param name="journalPosition">When this method returns, the position of the last save, or 0.</param>
    /// <returns><see langword="true"/> if the crystal was saved before; otherwise, <see langword="false"/>.</returns>
    public bool TryGetStoredJournalPosition<TData>(FileConfiguration fileConfiguration, out ulong journalPosition)
        => this.data.TryGetStoredJournalPosition<TData>(fileConfiguration, out journalPosition);

    /// <summary>
    /// Records that a crystal has been saved. The last 100 crystals are kept.
    /// </summary>
    /// <typeparam name="TData">The data type of the crystal.</typeparam>
    /// <param name="fileConfiguration">The snapshot file of the crystal.</param>
    /// <param name="journalPosition">The journal position of the saved data.</param>
    public void ReportStored<TData>(FileConfiguration fileConfiguration, ulong journalPosition)
        => this.data.ReportStored<TData>(fileConfiguration, journalPosition);

    /// <summary>
    /// Gets the journal position up to which all changes are included in a snapshot.
    /// </summary>
    /// <param name="waypoint">The waypoint of the snapshot. It is not changed.</param>
    /// <returns>The recorded position, or the position of the waypoint if nothing is recorded.</returns>
    /// <remarks>It can be later than the position of the waypoint, because data that has not changed is not written again.</remarks>
    public ulong GetLeadingJournalPosition(ref Waypoint waypoint)
        => this.data.GetLeadingPosition(ref waypoint);

    /// <summary>
    /// Records the journal position up to which all changes are included in a snapshot.
    /// </summary>
    /// <param name="waypoint">The waypoint of the snapshot. It is not changed.</param>
    /// <param name="leadingJournalPosition">The position up to which all changes are included.</param>
    /// <returns>The later one of the specified position and the position of the waypoint.</returns>
    public ulong SetLeadingJournalPosition(ref Waypoint waypoint, ulong leadingJournalPosition)
        => this.data.SetLeadingPosition(ref waypoint, leadingJournalPosition);

    /// <summary>
    /// Removes the record that a crystal was saved, because its files have been deleted on purpose. After the next save of the supplement, the missing files are not regarded as lost.
    /// </summary>
    /// <typeparam name="TData">The data type of the crystal.</typeparam>
    /// <param name="fileConfiguration">The snapshot file of the crystal.</param>
    internal void RemoveStored<TData>(FileConfiguration fileConfiguration)
        => this.data.RemoveStored<TData>(fileConfiguration);

    /// <summary>
    /// Records that all changes before a journal position are included in the latest snapshots and storage files.<br/>
    /// The supplement must be saved before the journal files are deleted.
    /// </summary>
    /// <param name="journalPosition">The journal position. It has no effect if it is earlier than the recorded position.</param>
    internal void SetObsoleteJournalPosition(ulong journalPosition)
        => this.data.SetObsoletePosition(journalPosition);

    /// <summary>
    /// Limits the positions of the snapshots to the current position of a journal that has lost its latest records.<br/>
    /// Otherwise, records added before a leading position would be regarded as already reflected in the snapshot.
    /// </summary>
    /// <param name="journalPosition">The current journal position.</param>
    /// <returns>The result of saving the limited positions, or success if no position was changed.</returns>
    internal async Task<CrystalResult> LimitLeadingJournalPosition(ulong journalPosition)
    {
        if (!this.data.LimitLeadingPosition(journalPosition))
        {
            return CrystalResult.Success;
        }

        try
        {// Save immediately, since new records are added after the current position.
            await this.Store(false).ConfigureAwait(false);
            return CrystalResult.Success;
        }
        catch (IOException ex)
        {
            this.logger.GetWriter(LogLevel.Error)?.Write(ex.Message);
            return CrystalResult.FileOperationError;
        }
    }

    internal async Task<CrystalResult> PrepareAndLoad()
    {
        if (this.mainFiler is null)
        {
            var fileConfiguration = this.crystalControl.Options.SupplementFile;
            fileConfiguration ??= new LocalFileConfiguration(DefaultSupplementFileName);
            (this.mainFiler, this.mainConfiguration) = await this.crystalControl.ResolveAndPrepareAndCheckSingleFiler<CrystalSupplement>(fileConfiguration).ConfigureAwait(false);
        }

        if (this.backupFiler is null && this.crystalControl.Options.BackupSupplementFile is not null)
        {
            (this.backupFiler, this.backupConfiguration) = await this.crystalControl.ResolveAndPrepareAndCheckSingleFiler<CrystalSupplement>(this.crystalControl.Options.BackupSupplementFile).ConfigureAwait(false);
        }

        if (this.mainFiler is null || (this.crystalControl.Options.BackupSupplementFile is not null && this.backupFiler is null))
        {
            return CrystalResult.FileOperationError;
        }

        if (this.ripFiler is null && this.mainConfiguration is not null)
        {
            var configuration = this.mainConfiguration.AppendPath(RipSuffix);
            (this.ripFiler, _) = await this.crystalControl.ResolveAndPrepareAndCheckSingleFiler<CrystalSupplement>(configuration).ConfigureAwait(false);
        }

        if (this.ripFiler is null)
        {
            return CrystalResult.FileOperationError;
        }

        var ripResult = await this.ripFiler.ReadAsync(0, -1).ConfigureAwait(false);
        var hasRipFile = ripResult.IsSuccess;
        if (hasRipFile)
        {
            if (Utf8Parser.TryParse(ripResult.Data.Span, out int ripCount, out var consumed) && consumed == ripResult.Data.Memory.Length && ripCount > 0)
            {
                this.ripCount = ripCount;
            }

            ripResult.Return();
        }
        else
        {
            ripResult.Return();
            if (ripResult.Result != CrystalResult.NotFound)
            {
                return ripResult.Result;
            }
        }

        var result = await LoadSupplementFile(this.mainFiler, this.mainConfiguration?.Path).ConfigureAwait(false);
        if (result.IsFailure() && this.backupFiler is not null)
        {
            var backupResult = await LoadSupplementFile(this.backupFiler, this.backupConfiguration?.Path).ConfigureAwait(false);
            if (backupResult.IsSuccess() || !result.IsUnreadable())
            {
                result = backupResult;
            }
        }

        if (result.IsUnreadable())
        {// The file may be readable later. It must not be treated as lost, since it would be replaced by the next save.
            return result;
        }

        if (hasRipFile)
        {// Deleted after the supplement has been loaded, so that the shutdown is still clean if the application is started again.
            var deleteResult = await this.ripFiler.DeleteAsync().ConfigureAwait(false);
            if (deleteResult.IsFailure())
            {
                return deleteResult;
            }
        }

        return CrystalResult.Success;

        async Task<CrystalResult> LoadSupplementFile(ISingleFiler filer, string? path)
        {
            var pathAndRip = $"'{path}' ({this.ripCount})";
            var fileResult = await filer.ReadAsync(0, -1).ConfigureAwait(false);
            try
            {
                var deserializeResult = SerializeHelper.TryDeserialize<Data>(fileResult.Data.Span, Format, false, default);
                if (deserializeResult.Data is not null)
                {
                    this.data = deserializeResult.Data;
                    this.IsSupplementLoaded = true;
                    this.logger.GetWriter()?.Write(CrystalDataHashed.CrystalSupplement.LoadSuccess, pathAndRip);
                    return CrystalResult.Success;
                }
            }
            finally
            {
                fileResult.Return();
            }

            this.logger.GetWriter()?.Write(CrystalDataHashed.CrystalSupplement.LoadFailure, pathAndRip);
            return fileResult.IsFailure ? fileResult.Result : CrystalResult.DeserializationFailed;
        }
    }

    internal async Task Store(bool rip)
    {
        BytePool.RentedMemory rentMemory = default;
        try
        {
            if (Format == SaveFormat.Binary)
            {
                rentMemory = TinyhandSerializer.SerializeObjectToRentMemory(this.data);
            }
            else
            {
                rentMemory = TinyhandSerializer.SerializeObjectToUtf8RentMemory(this.data);
            }

            var hash = FarmHash.Hash64(rentMemory.Span);
            if (hash != this.storedHash ||
                !await IsStored(this.mainFiler, hash).ConfigureAwait(false) ||
                !await IsStored(this.backupFiler, hash).ConfigureAwait(false))
            {// Unchanged files are only written again if they have been deleted or damaged.
                this.storedHash = 0;
                if (this.mainFiler is not null)
                {
                    CheckWrite(await this.mainFiler.WriteAsync(0, rentMemory.ReadOnly).ConfigureAwait(false));
                }

                if (this.backupFiler is not null)
                {
                    CheckWrite(await this.backupFiler.WriteAsync(0, rentMemory.ReadOnly).ConfigureAwait(false));
                }

                this.storedHash = hash;
            }
        }
        finally
        {
            rentMemory.Return();
        }

        if (rip && this.ripFiler is not null)
        {
            var rent = BytePool.Default.Rent(32);
            try
            {
                var nextRipCount = this.ripCount == int.MaxValue ? 1 : this.ripCount + 1;
                Utf8Formatter.TryFormat(nextRipCount, rent.AsSpan(), out var written);
                var result = await this.ripFiler.WriteAsync(0, rent.AsReadOnlyMemory(0, written)).ConfigureAwait(false);
                if (result.IsFailure())
                {// The file may still be written (e.g. after a timeout), but the next changes are only in the journal. The deletion is executed after the write.
                    this.ripFiler.DeleteAndForget();
                }

                CheckWrite(result);
                this.ripCount = nextRipCount;
            }
            finally
            {
                rent.Return();
            }
        }

        static async ValueTask<bool> IsStored(ISingleFiler? filer, ulong hash)
        {
            if (filer is null)
            {
                return true;
            }

            var result = await filer.ReadAsync(0, -1).ConfigureAwait(false);
            if (result.Result == CrystalResult.Aborted)
            {// The device does not respond, so the time of another attempt would only be added.
                CheckWrite(result.Result);
            }

            var isStored = result.IsSuccess && FarmHash.Hash64(result.Data.Span) == hash;
            result.Return();
            return isStored;
        }

        static void CheckWrite(CrystalResult result)
        {
            if (result.IsFailure())
            {
                throw new IOException($"Failed to store shutdown metadata: {result}.");
            }
        }
    }

    private static ulong GetIdentifier<TData>(FileConfiguration fileConfiguration)
        => XxHash3Slim.Hash64(typeof(TData).FullName ?? string.Empty) ^ XxHash3Slim.Hash64(fileConfiguration.Path);
}
