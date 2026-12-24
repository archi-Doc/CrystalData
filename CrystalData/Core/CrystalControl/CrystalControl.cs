// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Arc;
using CrystalData.Filer;
using CrystalData.Internal;
using CrystalData.Journal;
using CrystalData.Storage;
using CrystalData.Supplement;
using CrystalData.Unload;
using CrystalData.UserInterface;
using Tinyhand.IO;

#pragma warning disable SA1204

namespace CrystalData;

/// <summary>
/// Coordinates crystal registration, loading, persistence, journaling, and storage services.
/// </summary>
public partial class CrystalControl
{
    public const string BinaryExtension = ".th";
    public const string Utf8Extension = ".tinyhand";
    internal const int MaximumDelaySeconds = int.MaxValue / 2; // Keeps SystemTimeInSeconds + delay from overflowing.
    private const int MaximumRangeLength = 1024 * 1024 * 4; // The journal is read by book if the range is longer than this.

    #region FieldAndProperty

    public ExecutionRoot Root { get; }

    /// <summary>
    /// Gets a value indicating whether persistence services are prepared; check the startup result for crystal-loading failures.
    /// </summary>
    public bool IsPrepared { get; private set; }

    public int SystemTimeInSeconds { get; private set; } // System time in seconds

    public int DefaultSaveDelaySeconds { get; set; }// Default save delay seconds

    public CrystalOptions Options { get; }

    public CrystalSupplement CrystalSupplement { get; }

    public StorageControl StorageControl { get; }

    public IJournal? Journal { get; private set; }

    public JournalConfiguration? JournalConfiguration { get; private set; }

    public IStorageKey StorageKey { get; }

    internal ICrystalDataQuery Query { get; }

    internal ICrystalDataQuery QueryContinue { get; }

    internal LogUnit LogUnit { get; }

    internal ILogger Logger { get; }

    internal IServiceProvider ServiceProvider { get; }

    /// <summary>
    /// Gets a value indicating whether the journal is replayed on the loaded crystals (the previous shutdown was not clean).
    /// </summary>
    internal bool RequiresReplay => this.Journal is not null && !this.CrystalSupplement.IsRip;

    private readonly CrystalControlConfiguration configuration;
    private readonly CrystalControlCore crystalControlCore;

    private readonly Lock registrationLock = new();
    private readonly SemaphoreLock prepareLock = new();
    private readonly SemaphoreLock storeLock = new();

    // Journal replay after an unclean shutdown
    private readonly SemaphoreLock replayLock = new();
    private readonly ConcurrentQueue<(ICrystalInternal Crystal, IStructuralObject Data)> replayQueue = new(); // Loaded crystals
    private readonly Dictionary<uint, (ulong Start, ulong End)> unclaimedRecords = new(); // Lock:replayLock The range of the records of each plane whose crystal has not been loaded.
    private ulong indexedPosition; // Lock:replayLock The records from this position to the end of the replay are included in unclaimedRecords.
    private ulong replayEndPosition; // Lock:replayLock (write) The journal position when the replay started, or 0.

    private ThreadSafeTypeKeyHashtable<ICrystalInternal> typeToCrystal = new(); // Type to ICrystal
    private CrystalObjectBase.GoshujinClass crystals = new(); // Crystals

    private Lock lockObject = new();
    private bool preparationCompleted;
    private IFiler? localFiler;
    private Dictionary<string, IFiler> bucketToS3Filer = new();
    private Dictionary<StorageConfiguration, IStorage> configurationToStorage = new(StorageConfiguration.MainDirectoryComparer.Instance);

    #endregion

    public CrystalControl(ExecutionRoot root, CrystalControlConfiguration configuration, CrystalOptions options, StorageControl storageControl, ICrystalDataQuery query, IServiceProvider serviceProvider, ILogger<CrystalControl> logger, LogUnit logUnit, IStorageKey storageKey)
    {
        this.UpdateTime();
        this.Root = root;
        this.configuration = configuration;
        this.LogUnit = logUnit;
        this.ServiceProvider = serviceProvider;

        // Options
        var dataDirectory = options.DataDirectory;
        if (string.IsNullOrEmpty(dataDirectory))
        {
            dataDirectory = Directory.GetCurrentDirectory();
        }

        var defaultSaveFormat = options.DefaultSaveFormat == SaveFormat.Default ? SaveFormat.Binary : options.DefaultSaveFormat;
        this.DefaultSaveDelaySeconds = (int)Math.Clamp(options.SaveDelay.TotalSeconds, 0, MaximumDelaySeconds);
        this.Options = options with
        {
            DataDirectory = dataDirectory,
            DefaultSaveFormat = defaultSaveFormat,
        };

        this.CrystalSupplement = new(this);
        this.StorageControl = storageControl;
        this.StorageControl.Initialize(this);
        this.Query = query;
        this.QueryContinue = new CrystalDataQueryNo();
        this.Logger = logger;
        this.crystalControlCore = new(this.Root, this);
        this.StorageKey = storageKey;

        foreach (var x in this.configuration.CrystalConfigurations)
        {
            // new CrystalImpl<TData>
            var crystal = (ICrystalInternal)Activator.CreateInstance(typeof(CrystalObject<>).MakeGenericType(x.Key), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [this,], null)!;
            var crystalObjectBase = (CrystalObjectBase)crystal;
            crystalObjectBase.IsRegistered = true;
            crystalObjectBase.Goshujin = this.crystals;
            this.typeToCrystal.TryAdd(x.Key, crystal);

            crystal.Configure(x.Value);
        }
    }

    #region Resolvers

    /*public (ISingleFiler Filer, PathConfiguration FixedConfiguration) ResolveFiler(PathConfiguration configuration)
    {
        var resolved = this.ResolveRawFiler(configuration);
        return (new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path), resolved.FixedConfiguration);
    }*/

    public (ISingleFiler Filer, FileConfiguration FixedConfiguration) ResolveSingleFiler(FileConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        return (new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path), resolved.FixedConfiguration);
    }

    public (ISingleFiler Filer, DirectoryConfiguration FixedConfiguration) ResolveSingleFiler(DirectoryConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        return (new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path), resolved.FixedConfiguration);
    }

    public async Task<(ISingleFiler? Filer, FileConfiguration? FixedConfiguration)> ResolveAndPrepareAndCheckSingleFiler<TData>(FileConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        var filer = (ISingleFiler)new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path);
        if (await filer.PrepareAndCheck(PrepareParam.NoQuery<TData>(this), resolved.FixedConfiguration).ConfigureAwait(false) != CrystalResult.Success)
        {
            return default;
        }

        return (filer, resolved.FixedConfiguration);
    }

    public async Task<(ISingleFiler? Filer, DirectoryConfiguration? FixedConfiguration)> ResolveAndPrepareAndCheckSingleFiler<TData>(DirectoryConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        var filer = (ISingleFiler)new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path);
        if (await filer.PrepareAndCheck(PrepareParam.NoQuery<TData>(this), resolved.FixedConfiguration).ConfigureAwait(false) != CrystalResult.Success)
        {
            return default;
        }

        return (filer, resolved.FixedConfiguration);
    }

    /*public (IRawFiler RawFiler, PathConfiguration FixedConfiguration) ResolveRawFiler(PathConfiguration configuration)
    {
        lock (this.syncFiler)
        {
            if (configuration is GlobalFileConfiguration)
            {// Global file
                configuration = this.GlobalMain.CombineFile(configuration.Path);
            }
            else if (configuration is GlobalDirectoryConfiguration directoryConfiguration)
            {// Global directory
                configuration = this.GlobalMain.CombineDirectory(directoryConfiguration);
            }

            if (configuration is EmptyFileConfiguration ||
                configuration is EmptyDirectoryConfiguration)
            {// Empty file or directory
                return (EmptyFiler.Default, configuration);
            }
            else if (configuration is LocalFileConfiguration ||
                configuration is LocalDirectoryConfiguration)
            {// Local file or directory
                if (this.localFiler == null)
                {
                    this.localFiler ??= new LocalFiler();
                }

                return (this.localFiler, configuration);
            }
            else if (configuration is S3FileConfiguration s3FilerConfiguration)
            {// S3 file
                return (ResolveS3Filer(s3FilerConfiguration.Bucket), configuration);
            }
            else if (configuration is S3DirectoryConfiguration s3DirectoryConfiguration)
            {// S3 directory
                return (ResolveS3Filer(s3DirectoryConfiguration.Bucket), configuration);
            }
            else
            {
                ThrowConfigurationNotRegistered(configuration.GetType());
                return default!;
            }
        }

        IRawFiler ResolveS3Filer(string bucket)
        {
            if (!this.bucketToS3Filer.TryGetValue(bucket, out var filer))
            {
                filer = new S3Filer(bucket);
                this.bucketToS3Filer.TryAdd(bucket, filer);
            }

            return filer;
        }
    }*/

    public (IFiler RawFiler, FileConfiguration FixedConfiguration) ResolveFiler(FileConfiguration configuration)
    {
        using (this.lockObject.EnterScope())
        {
            if (configuration is GlobalFileConfiguration)
            {// Global file
                configuration = this.Options.GlobalDirectory.CombineFile(configuration.Path);
            }

            if (configuration is EmptyFileConfiguration)
            {// Empty file
                return (EmptyFiler.Default, configuration);
            }
            else if (configuration is LocalFileConfiguration)
            {// Local file
                this.localFiler ??= new LocalFiler(this.Root);

                return (this.localFiler, configuration);
            }
            else if (configuration is S3FileConfiguration s3Configuration)
            {// S3 file
                if (!this.bucketToS3Filer.TryGetValue(s3Configuration.Bucket, out var filer))
                {
                    filer = new S3Filer(this.Root, s3Configuration.Bucket);
                    this.bucketToS3Filer.TryAdd(s3Configuration.Bucket, filer);
                }

                return (filer, configuration);
            }
            else
            {
                ThrowConfigurationNotRegistered(configuration.GetType());
                return default!;
            }
        }
    }

    public (IFiler RawFiler, DirectoryConfiguration FixedConfiguration) ResolveFiler(DirectoryConfiguration configuration)
    {
        using (this.lockObject.EnterScope())
        {
            if (configuration is GlobalDirectoryConfiguration)
            {// Global directory
                configuration = this.Options.GlobalDirectory.CombineDirectory(configuration);
            }

            if (configuration is EmptyDirectoryConfiguration)
            {// Empty directory
                return (EmptyFiler.Default, configuration);
            }
            else if (configuration is LocalDirectoryConfiguration)
            {// Local directory
                this.localFiler ??= new LocalFiler(this.Root);

                return (this.localFiler, configuration);
            }
            else if (configuration is S3DirectoryConfiguration s3Configuration)
            {// S3 directory
                if (!this.bucketToS3Filer.TryGetValue(s3Configuration.Bucket, out var filer))
                {
                    filer = new S3Filer(this.Root, s3Configuration.Bucket);
                    this.bucketToS3Filer.TryAdd(s3Configuration.Bucket, filer);
                }

                return (filer, configuration);
            }
            else
            {
                ThrowConfigurationNotRegistered(configuration.GetType());
                return default!;
            }
        }
    }

    public IStorage ResolveStorage(ref StorageConfiguration configuration)
    {
        using (this.lockObject.EnterScope())
        {
            IStorage? storage;
            if (configuration is GlobalStorageConfiguration globalStorageConfiguration)
            {// Default storage
                if (this.Options.GlobalStorage is GlobalStorageConfiguration)
                {// Recursive
                    configuration = EmptyStorageConfiguration.Default;
                }
                else
                {
                    configuration = this.Options.GlobalStorage;
                    if (configuration.BackupDirectoryConfiguration is null &&
                        this.Options.DefaultBackupDirectory is { } defaultBackupDirectory)
                    {
                        configuration = configuration with { BackupDirectoryConfiguration = defaultBackupDirectory.CombineDirectory(configuration.DirectoryConfiguration), };
                    }
                }
            }

            if (configuration is EmptyStorageConfiguration emptyStorageConfiguration)
            {// Empty storage
                storage = EmptyStorage.Default;
            }
            else if (configuration is SimpleStorageConfiguration simpleStorageConfiguration)
            {
                if (simpleStorageConfiguration.DirectoryConfiguration is GlobalDirectoryConfiguration globalDirectoryConfiguration)
                {
                    configuration = configuration with { DirectoryConfiguration = this.Options.GlobalDirectory.CombineDirectory(globalDirectoryConfiguration), };
                }

                if (simpleStorageConfiguration.BackupDirectoryConfiguration is GlobalDirectoryConfiguration backupDirectoryConfiguration)
                {
                    configuration = configuration with { BackupDirectoryConfiguration = this.Options.GlobalDirectory.CombineDirectory(backupDirectoryConfiguration), };
                }

                if (!this.configurationToStorage.TryGetValue(configuration, out storage))
                {
                    storage = new SimpleStorage(this);
                    this.configurationToStorage.TryAdd(configuration, storage);
                }
            }
            else
            {
                ThrowConfigurationNotRegistered(configuration.GetType());
                return default!;
            }

            storage.SetTimeout(this.Options.FilerTimeout);
            return storage;
        }
    }

    #endregion

    #region Main

    public void ResetConfigurations()
    {
        foreach (var x in this.configuration.CrystalConfigurations)
        {
            if (this.typeToCrystal.TryGetValue(x.Key, out var crystal))
            {
                crystal.Configure(x.Value);
            }
        }
    }

    public async Task<CrystalResult> SaveConfigurations(FileConfiguration configuration)
    {
        var data = new Dictionary<string, CrystalConfiguration>();
        foreach (var x in this.configuration.CrystalConfigurations)
        {
            if (this.typeToCrystal.TryGetValue(x.Key, out var crystal) &&
                x.Key.FullName is { } name)
            {
                data[name] = crystal.OriginalCrystalConfiguration;
            }
        }

        var resolved = this.ResolveSingleFiler(configuration);
        var result = await resolved.Filer.PrepareAndCheck(PrepareParam.NoQuery<CrystalControl>(this), resolved.FixedConfiguration).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        var bytes = TinyhandSerializer.SerializeToUtf8(data);
        result = await resolved.Filer.WriteAsync(0, BytePool.RentedReadOnlyMemory.CreateFrom(bytes)).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Loads all tracked crystals, including internal storage metadata.
    /// </summary>
    /// <param name="useQuery">Whether to consult the recovery query.</param>
    /// <returns>A task that completes when loading finishes.</returns>
    /// <exception cref="IOException">A crystal cannot be prepared or loaded.</exception>
    public async Task LoadAllCrystals(bool useQuery = false)
    {
        var result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
        if (result.IsFailure())
        {
            throw new IOException($"Failed to load crystals: {result}.");
        }
    }

    public async Task<CrystalResult> LoadConfigurations(FileConfiguration configuration)
    {
        var resolved = this.ResolveSingleFiler(configuration);
        var result = await resolved.Filer.PrepareAndCheck(PrepareParam.NoQuery<CrystalControl>(this), resolved.FixedConfiguration).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        var readResult = await resolved.Filer.ReadAsync(0, -1).ConfigureAwait(false);
        if (readResult.IsFailure)
        {
            return readResult.Result;
        }

        try
        {
            var data = TinyhandSerializer.DeserializeFromUtf8<Dictionary<string, CrystalConfiguration>>(readResult.Data.Memory);
            if (data == null)
            {
                return CrystalResult.DeserializationFailed;
            }

            var nameToCrystal = new Dictionary<string, ICrystal>();
            foreach (var x in this.typeToCrystal.ToArray())
            {
                if (x.Key.FullName is { } name)
                {
                    nameToCrystal[name] = x.Value;
                }
            }

            foreach (var x in data)
            {
                if (nameToCrystal.TryGetValue(x.Key, out var crystal))
                {
                    crystal.Configure(x.Value);
                }
            }

            return CrystalResult.Success;
        }
        catch
        {
            return CrystalResult.DeserializationFailed;
        }
        finally
        {
            readResult.Return();
        }
    }

    /// <summary>
    /// Prepares persistence services and optionally loads every registered crystal.
    /// </summary>
    /// <param name="useQuery">Whether to consult <see cref="ICrystalDataQuery"/> when recovery requires a decision.</param>
    /// <param name="loadCrystals">Whether to load crystals after a clean shutdown. Recovery always loads them.</param>
    /// <returns>The first preparation or crystal-loading failure, or success.</returns>
    public async Task<CrystalResult> PrepareAndLoad(bool useQuery = true, bool loadCrystals = true)
    {
        using var prepareScope = await this.prepareLock.EnterScopeAsync().ConfigureAwait(false);
        if (this.preparationCompleted)
        {
            return CrystalResult.Success;
        }

        if (!this.IsPrepared)
        {
            var supplementResult = await this.CrystalSupplement.PrepareAndLoad().ConfigureAwait(false);
            if (supplementResult.IsFailure())
            {
                return supplementResult;
            }
        }

        // Journal
        var result = await this.PrepareJournal(useQuery).ConfigureAwait(false);
        if (result.IsFailure())
        {
            return result;
        }

        if (this.Journal is { } journal)
        {
            result = await this.CrystalSupplement.LimitLeadingJournalPosition(journal.GetCurrentPosition()).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        this.IsPrepared = true;
        if (this.CrystalSupplement.IsRip)
        {// Rip success
            this.Logger.GetWriter()?.Write(CrystalDataHashed.CrystalSupplement.RipSuccess);

            if (loadCrystals)
            {// Load all crystals
                result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    return result;
                }
            }
        }
        else
        {// Rip failure -> Read journal
            this.Logger.GetWriter(LogLevel.Warning)?.Write(CrystalDataHashed.CrystalSupplement.RipFailure);

            // Load all crystals
            result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }

            // Read journal
            await this.ReadJournal().ConfigureAwait(false);
        }

        this.preparationCompleted = true;
        this.crystalControlCore.SendSignal(ExecutionSignal.Start);
        return CrystalResult.Success;
    }

    /// <summary>
    /// Stores all managed crystals and storage asynchronously.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous store operation.</returns>
    /// <exception cref="IOException">A reported persistence failure prevents completion.</exception>
    public Task Store(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.StoreOnly, cancellationToken);

    /// <summary>
    /// Stores all managed crystals and storage, then attempts to release their resources.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous store and release operation.</returns>
    /// <exception cref="IOException">A reported persistence failure prevents completion.</exception>
    public Task StoreAndRelease(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.TryRelease, cancellationToken);

    /// <summary>
    /// Persists all managed data and terminates the journal and control services.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task representing the terminal shutdown operation.</returns>
    /// <remarks>Stops new storage-point locks immediately. Stop application mutations first; on failure, fix the storage error and retry shutdown.</remarks>
    /// <exception cref="IOException">A reported persistence failure prevents clean shutdown.</exception>
    public async Task StoreAndRip(CancellationToken cancellationToken = default)
    {
        this.StorageControl.Rip();

        await this.Store(true, StoreMode.TryRelease, cancellationToken).ConfigureAwait(false);

        // Terminate journal
        if (this.Journal is { } journal)
        {
            await journal.Terminate().ConfigureAwait(false);
        }

        // Terminate CrystalControl
        this.crystalControlCore.Dispose();

        this.Logger.GetWriter()?.Write($"Terminated - {this.StorageControl.MemoryUsage}");
    }

    /// <summary>
    /// Deletes all crystals asynchronously.
    /// </summary>
    /// <returns>
    /// A <see cref="Task"/> that represents the asynchronous delete operation.
    /// </returns>
    public async Task DeleteAll()
    {
        var crystals = this.crystals.GetCrystals(false);
        var tasks = new Task<CrystalResult>[crystals.Length];
        for (var i = 0; i < crystals.Length; i++)
        {
            tasks[i] = crystals[i].Delete();
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (var i = 0; i < crystals.Length; i++)
        {
            if (results[i].IsFailure())
            {
                this.Logger.GetWriter(LogLevel.Error)?.Write($"Failed to delete {crystals[i].DataType.FullName}: {results[i]}");
            }
        }
    }

    public void DeleteDirectory(DirectoryConfiguration directoryConfiguration)
    {
        if (directoryConfiguration is GlobalDirectoryConfiguration globalDirectoryConfiguration)
        {
            directoryConfiguration = this.Options.GlobalDirectory.CombineDirectory(globalDirectoryConfiguration);
        }

        if (directoryConfiguration is LocalDirectoryConfiguration localDirectoryConfiguration)
        {// Relative paths are resolved against DataDirectory (as LocalFiler does). Root directories, DataDirectory itself (e.g. an empty path) and its ancestors are not deleted.
            try
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetRootedFile(this, localDirectoryConfiguration.Path)));
                var dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.Options.DataDirectory));
                if (Path.GetDirectoryName(path) is not null &&
                    !dataDirectory.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                    !dataDirectory.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Creates an independent crystal without registering it for lookup by type.
    /// </summary>
    /// <typeparam name="TData">The Tinyhand-serializable data type.</typeparam>
    /// <param name="configuration">The optional crystal configuration.</param>
    /// <param name="isUnmanaged">Whether to exclude the crystal from bulk saves and deletion.</param>
    /// <returns>A newly created crystal.</returns>
    public ICrystal<TData> CreateCrystal<TData>(CrystalConfiguration? configuration = null, bool isUnmanaged = false)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var crystal = new CrystalObject<TData>(this);
        using (this.crystals.LockObject.EnterScope())
        {
            crystal.IsUnmanaged = isUnmanaged;
            crystal.Goshujin = this.crystals;
        }

        if (configuration is not null)
        {
            ((ICrystal)crystal).Configure(configuration);
        }

        return crystal;
    }

    /// <summary>
    /// Gets the registered crystal for a type, or atomically creates and registers one.
    /// </summary>
    /// <typeparam name="TData">The Tinyhand-serializable data type.</typeparam>
    /// <param name="configuration">The configuration used only when creating a new registration.</param>
    /// <returns>The single registered crystal for the type.</returns>
    public ICrystal<TData> GetOrCreateCrystal<TData>(CrystalConfiguration configuration)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        if (this.typeToCrystal.TryGetValue(typeof(TData), out var crystal) &&
            crystal is ICrystal<TData> crystalData)
        {
            return crystalData;
        }

        using (this.registrationLock.EnterScope())
        {
            if (this.typeToCrystal.TryGetValue(typeof(TData), out crystal))
            {
                return (ICrystal<TData>)crystal;
            }

            var crystalObject = new CrystalObject<TData>(this);
            using (this.crystals.LockObject.EnterScope())
            {
                crystalObject.IsRegistered = true;
                crystalObject.Goshujin = this.crystals;
            }

            ((ICrystal)crystalObject).Configure(configuration);
            this.typeToCrystal.TryAdd(typeof(TData), crystalObject);
            return crystalObject;
        }
    }

    public ICrystal<TData> GetCrystal<TData>()
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        if (!this.typeToCrystal.TryGetValue(typeof(TData), out var c) ||
            c is not ICrystal<TData> crystal)
        {
            ThrowTypeNotRegistered(typeof(TData));
            return default!;
        }

        return crystal;
    }

    public async Task MergeJournalForTest()
    {
        if (this.Journal is SimpleJournal simpleJournal)
        {
            await simpleJournal.MergeForTest().ConfigureAwait(false);
        }
    }

    public async Task<bool> TestAllJournals()
    {
        var crystals = this.crystals.GetCrystals(false);
        var result = true;
        foreach (var x in crystals)
        {
            if (await x.TestJournal().ConfigureAwait(false) == false)
            {
                result = false;
            }
        }

        var storages = this.GetStorageArray();
        foreach (var x in storages)
        {
            if (await x.TestJournal().ConfigureAwait(false) == false)
            {
                result = false;
            }
        }

        return result;
    }

    public void Dump()
    {
        var storages = this.GetStorageArray();
        foreach (var x in storages)
        {
            x.Dump();
        }
    }

    public async Task StoreJournal()
    {
        // Save journal
        if (this.Journal is { } journal)
        {
            await journal.StoreData().ConfigureAwait(false);
        }
    }

    #endregion

    #region Waypoint/Plane

    /// <summary>
    /// Creates the waypoint of serialized data. Changes recorded at or after its journal position are replayed on the data.
    /// </summary>
    /// <param name="crystalObjectBase">The crystal to be saved.</param>
    /// <param name="waypoint">The latest waypoint, which is replaced with a later one.</param>
    /// <param name="startingPosition">The journal position obtained before the data was serialized.</param>
    /// <param name="hash">The hash of the serialized data.</param>
    /// <returns><see langword="false"/> if the journal has advanced since <paramref name="startingPosition"/> and the data must be serialized again.</returns>
    internal bool TryUpdateWaypoint(CrystalObjectBase crystalObjectBase, ref Waypoint waypoint, ulong startingPosition, ulong hash)
    {
        // Add journal
        ulong journalPosition;
        if (this.Journal is null)
        {
            journalPosition = waypoint.JournalPosition + 1; // The journal position is incremented to differentiate new data from old.
        }
        else if (startingPosition.CircularCompareTo(waypoint.JournalPosition) > 0)
        {// Changes made during or after the serialization are recorded after the starting position.
            journalPosition = startingPosition;
        }
        else
        {// Add a waypoint record to differentiate new data from old.
            journalPosition = this.Journal.AddWaypoint(); // this.Journal.GetCurrentPosition();

            /*this.Journal.GetWriter(JournalType.Waypoint, out var writer);
            writer.Write(plane);
            writer.Write(hash);
            journalPosition = this.Journal.Add(ref writer);*/

            if (journalPosition != startingPosition + SimpleJournal.WaypointRecordLength)
            {// Another record was added after the starting position.
                return false;
            }
        }

        var plane = waypoint.Plane;
        if (plane == 0)
        {
            using (this.crystals.LockObject.EnterScope())
            {
                while (true)
                {
                    plane = RandomVault.Default.NextUInt32();
                    if (plane != 0 && !this.crystals.PlaneChain.ContainsKey(plane))
                    {// Success
                        crystalObjectBase.PlaneValue = plane;
                        break;
                    }
                }
            }
        }

        waypoint = new(journalPosition, hash, plane);
        return true;
    }

    /*[MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong AddStartingPoint(uint plane)
    {
        if (this.Journal is { } journal)
        {
            journal.GetWriter(JournalType.Startingpoint, out var writer);
            return journal.Add(writer);
        }
        else
        {
            return 0;
        }
    }*/

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong GetJournalPosition()
    {
        if (this.Journal is { } journal)
        {
            return journal.GetCurrentPosition();
        }
        else
        {
            return 0;
        }
    }

    #endregion

    #region Misc

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowNotPrepared()
        => throw new InvalidOperationException("CrystalControl is not prepared. Call PrepareAndLoad() first.");

    /// <summary>
    /// Adds the loaded data to the queue to be restored by the journal if the previous shutdown was not clean.
    /// </summary>
    /// <param name="crystal">The crystal that has a waypoint.</param>
    /// <param name="data">The data loaded from the snapshot.</param>
    internal void AddReplayTarget(ICrystalInternal crystal, object data)
    {
        if (this.RequiresReplay && data is IStructuralObject structuralObject)
        {
            this.replayQueue.Enqueue((crystal, structuralObject));
        }
    }

    /// <summary>
    /// Restores the crystals loaded after <see cref="PrepareAndLoad(bool, bool)"/> started to replay the journal (e.g. crystals created dynamically).
    /// </summary>
    /// <returns>A task that completes when the loaded data is up-to-date.</returns>
    internal Task ReplayLoadedCrystals()
        => Volatile.Read(ref this.replayEndPosition) == 0 ? Task.CompletedTask : this.ReadJournal();

    internal static string GetRootedFile(CrystalControl? crystalControl, string file)
        => crystalControl == null ? file : PathHelper.GetRootedFile(crystalControl.Options.DataDirectory, file);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowTypeNotRegistered(Type type)
    {
        throw new InvalidOperationException($"The specified data type '{type.Name}' is not registered. Register the data type within ConfigureCrystal().");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowConfigurationNotRegistered(Type type)
    {
        throw new InvalidOperationException($"The specified configuration type '{type.Name}' is not registered.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ICrystal GetCrystal(Type type)
    {
        if (!this.typeToCrystal.TryGetValue(type, out var crystal))
        {
            ThrowTypeNotRegistered(type);
        }

        return crystal!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal object GetData(Type type)
    {
        if (!this.typeToCrystal.TryGetValue(type, out var crystal))
        {
            ThrowTypeNotRegistered(type);
        }

        return crystal!.Data;
    }

    /// <summary>
    /// Deletes the storage files that are not referenced by the persisted metadata.
    /// </summary>
    /// <param name="journalPosition">The journal records before this position have been saved.</param>
    internal void DeleteObsoleteFiles(ulong journalPosition)
    {
        foreach (var x in this.GetStorageArray())
        {
            x.DeleteObsoleteFiles(journalPosition);
        }
    }

    internal bool UpdateTime()
    {
        var previous = this.SystemTimeInSeconds;
        this.SystemTimeInSeconds = (int)(Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        return previous != this.SystemTimeInSeconds;
    }

    internal async Task<bool> ProcessSaveQueue(ICrystalInternal[] tempArray, CancellationToken cancellationToken)
    {
        var result = false;
        while (true)
        {
            var count = 0;
            using (this.crystals.LockObject.EnterScope())
            {
                while (this.crystals.TimeForDataSavingChain.First is { } first && count < tempArray.Length)
                {
                    if (first.TimeForDataSaving > this.SystemTimeInSeconds)
                    {// Not yet time to save.
                        break;
                    }

                    this.crystals.TimeForDataSavingChain.Remove(first);
                    first.TimeForDataSaving = 0;

                    tempArray[count++] = (ICrystalInternal)first;
                }
            }

            if (count == 0)
            {
                break;
            }
            else
            {
                result = true;
            }

            for (var i = 0; i < count; i++)
            {
                try
                {
                    var saveResult = await tempArray[i].StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
                    if (saveResult.IsFailure() && saveResult != CrystalResult.NotPrepared && saveResult != CrystalResult.Deleted)
                    {
                        this.Logger.GetWriter(LogLevel.Error)?.Write($"Queued crystal save failed: {saveResult}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {// Keep the background task running (it would stop saving and releasing everything). The crystal is queued again by StoreData().
                    this.Logger.GetWriter(LogLevel.Error)?.Write($"Queued crystal save failed: {ex.Message}");
                }
            }

            Array.Clear(tempArray, 0, count);
            if (count < tempArray.Length)
            {
                break;
            }
        }

        return result;
    }

    #endregion

    #region Journal

    private async Task<CrystalResult> PrepareJournal(bool useQuery = true)
    {
        if (this.Journal == null)
        {// New journal
            var configuration = this.configuration.JournalConfiguration;
            if (configuration is EmptyJournalConfiguration)
            {
                return CrystalResult.Success;
            }
            else if (configuration is SimpleJournalConfiguration simpleJournalConfiguration)
            {
                if (this.Options.DefaultBackupDirectory is { } globalBackup)
                {
                    if (simpleJournalConfiguration.BackupDirectoryConfiguration == null)
                    {
                        simpleJournalConfiguration = simpleJournalConfiguration with
                        {
                            BackupDirectoryConfiguration = globalBackup.CombineDirectory(simpleJournalConfiguration.DirectoryConfiguration),
                        };
                    }
                }

                var simpleJournal = new SimpleJournal(this, simpleJournalConfiguration, this.LogUnit.RootLogService.GetLogger<SimpleJournal>());
                this.Journal = simpleJournal;
                this.JournalConfiguration = simpleJournalConfiguration;
            }
            else
            {
                return CrystalResult.NotFound;
            }
        }

        return await this.Journal.Prepare(PrepareParam.New<CrystalControl>(this, useQuery)).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the journal records added before the unclean shutdown to the crystals loaded since the last call.
    /// </summary>
    private async Task ReadJournal()
    {
        if (this.Journal is not { } journal)
        {
            return;
        }

        using var lockScope = await this.replayLock.EnterScopeAsync().ConfigureAwait(false);
        if (this.replayEndPosition == 0)
        {// The records added from now on are already reflected in the crystals.
            this.indexedPosition = journal.GetCurrentPosition();
            Interlocked.Exchange(ref this.replayEndPosition, this.indexedPosition); // Crystals added to the queue after this are processed by ReplayLoadedCrystals().
        }

        var targets = this.GetReplayTargets(journal.GetStartingPosition());
        if (targets is null)
        {
            return;
        }

        // Load journal
        var (startPosition, endPosition) = this.GetReplayRange(targets);
        var position = startPosition;
        var failure = false;
        while (position.CircularCompareTo(endPosition) < 0)
        {
            var journalResult = await ReadRecords(position, endPosition).ConfigureAwait(false);
            if (journalResult.NextPosition == 0)
            {
                failure = true;
                break;
            }

            try
            {
                if (!this.ProcessJournal(targets, position, endPosition, journalResult.Data.Memory, ref failure))
                {
                    break;
                }
            }
            finally
            {
                journalResult.Data.Return();
            }

            position = journalResult.NextPosition;
        }

        if (position.CircularCompareTo(endPosition) >= 0)
        {
            this.indexedPosition = Arc.BaseHelper.CircularMin(this.indexedPosition, startPosition);
        }

        this.Logger.GetWriter(LogLevel.Debug)?.Write($"Journal read {startPosition} - {endPosition}");
        StringBuilder? restored = default;
        foreach (var x in targets.Values)
        {
            if (!await x.Complete().ConfigureAwait(false))
            {
                failure = true;
            }

            if (x.IsRestored)
            {
                restored ??= new();
                restored.Append($"{x.Crystal.DataType.FullName}, ");
            }
        }

        if (failure)
        {
            this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.ReadFailure);
        }

        if (restored is not null)
        {
            this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Restored, restored.ToString());
        }

        async Task<(ulong NextPosition, BytePool.RentedMemory Data)> ReadRecords(ulong start, ulong end)
        {
            if (journal is not SimpleJournal simpleJournal || end - start > MaximumRangeLength)
            {// Read by book
                return await journal.ReadJournalAsync(start).ConfigureAwait(false);
            }

            var length = (int)(end - start);
            var rentMemory = BytePool.Default.Rent(length).AsMemory(0, length);
            if (await simpleJournal.ReadJournalAsync(start, end, rentMemory.Memory).ConfigureAwait(false))
            {
                return (end, rentMemory);
            }

            rentMemory.Return();
            return default;
        }
    }

    private Dictionary<uint, ReplayTarget>? GetReplayTargets(ulong firstPosition)
    {
        if (firstPosition == 0)
        {// No journal books
            firstPosition = this.replayEndPosition;
        }

        Dictionary<uint, ReplayTarget>? targets = default;
        while (this.replayQueue.TryDequeue(out var x))
        {
            var target = new ReplayTarget(x.Crystal, x.Data);
            if (target.StartingPosition.CircularCompareTo(this.replayEndPosition) >= 0)
            {// Up-to-date
                continue;
            }

            if (target.StartingPosition.CircularCompareTo(firstPosition) < 0)
            {// The records following the saved data were lost.
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Lost, x.Crystal.DataType.FullName ?? string.Empty);
                if (!target.TryStartFrom(firstPosition))
                {// Later changes are not applied to the data, since they depend on the lost ones.
                    continue;
                }
            }

            targets ??= new();
            targets.TryAdd(x.Crystal.Waypoint.Plane, target);
        }

        return targets;
    }

    private (ulong Start, ulong End) GetReplayRange(Dictionary<uint, ReplayTarget> targets)
    {
        var start = this.replayEndPosition;
        var end = this.indexedPosition;
        foreach (var x in targets)
        {
            var position = x.Value.StartingPosition;
            var isIndexed = position.CircularCompareTo(this.indexedPosition) >= 0;
            if (this.unclaimedRecords.Remove(x.Key, out var range))
            {
                end = Arc.BaseHelper.CircularMax(end, range.End);
                if (isIndexed)
                {
                    position = Arc.BaseHelper.CircularMax(position, range.Start);
                }
            }
            else if (isIndexed)
            {// No records
                continue;
            }

            start = Arc.BaseHelper.CircularMin(start, position);
        }

        return (start, end);
    }

    private bool ProcessJournal(Dictionary<uint, ReplayTarget> targets, ulong position, ulong endPosition, ReadOnlyMemory<byte> data, ref bool failure)
    {
        using var replayScope = ReplayScope.Enter();
        var reader = new TinyhandReader(data.Span);
        while (reader.Consumed < data.Length)
        {
            var recordPosition = position + (ulong)reader.Consumed;
            if (recordPosition.CircularCompareTo(endPosition) >= 0)
            {// Records added after the replay has started
                break;
            }

            if (!reader.TryReadJournalHeader(out var length, out var journalType))
            {
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Corrupted);
                failure = true;
                return false;
            }

            var fork = reader.Fork();
            if (length > reader.Remaining)
            {
                failure = true;
                return false;
            }

            var recordReader = reader.CreateSubReader(reader.ReadRaw(length));
            try
            {
                if (journalType == JournalType.Record)
                {
                    recordReader.ReadLocatorRecord();
                    var plane = recordReader.ReadUInt32();
                    if (targets.TryGetValue(plane, out var target))
                    {
                        if (target.ProcessJournalRecord(ref recordReader, recordPosition))
                        {// Success
                            // this.logger.GetWriter(LogLevel.Debug)?.Write($"Journal read, Plane: {plane}, Length: {length} => {crystal.GetType().FullName}");
                        }
                        else
                        {// Failure
                            failure = true;
                        }
                    }
                    else
                    {// The crystal may be loaded later.
                        var recordEnd = position + (ulong)reader.Consumed;
                        ref var range = ref CollectionsMarshal.GetValueRefOrAddDefault(this.unclaimedRecords, plane, out var exists);
                        range = exists
                            ? (Arc.BaseHelper.CircularMin(range.Start, recordPosition), Arc.BaseHelper.CircularMax(range.End, recordEnd))
                            : (recordPosition, recordEnd);
                    }
                }
            }
            catch
            {
                failure = true;
            }
            finally
            {
                reader = fork;
                if (!reader.TryAdvance(length))
                {
                    failure = true;
                    reader.TryAdvance(reader.Remaining);
                }
            }
        }

        return true;
    }

    private async Task Store(bool terminate, StoreMode storeMode, CancellationToken cancellationToken)
    {
        using var storeScope = await this.storeLock.EnterScopeAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var goshujin = new ReleaseTask.GoshujinClass();
        var crystals = this.crystals.GetCrystals(false);
        foreach (var x in crystals)
        {// Crystals
            goshujin.Add(new(x));
        }

        goshujin.Add(new(this.StorageControl)); // StorageControl

        // First, persist Crystals and StorageControl.
        var concurrentUnload = Math.Clamp(this.Options.MaxConcurrentUnloads, 1, crystals.Length + 1);
        var releaseTasks = new Task[concurrentUnload];
        for (var i = 0; i < concurrentUnload; i++)
        {
            releaseTasks[i] = StoreTaskExtension.StoreTask(this, goshujin, storeMode, cancellationToken);
        }

        await Task.WhenAll(releaseTasks).ConfigureAwait(false);

        // Since storages are modified in the preceding step, persist storages here.
        goshujin.ClearAll();
        var storages = this.GetStorageArray();
        foreach (var x in storages)
        {
            goshujin.Add(new(x));
        }

        var storageTaskCount = Math.Min(storages.Length, concurrentUnload);
        for (var i = 0; i < storageTaskCount; i++)
        {
            releaseTasks[i] = StoreTaskExtension.StoreTask(this, goshujin, storeMode, cancellationToken);
        }

        await Task.WhenAll(releaseTasks).ConfigureAwait(false);

        if (this.Journal is { } journal)
        {// Journal
            var result = await journal.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure())
            {
                throw new IOException($"Failed to store the journal: {result}.");
            }
        }

        // The marker of a clean shutdown is omitted if some changes exist only in the journal (e.g. the storage file could not be read), so that they are restored at the next startup.
        var isClean = !Array.Exists(storages, x => x.StorageMap.UnsavedPosition != 0);
        await this.CrystalSupplement.Store(terminate && isClean).ConfigureAwait(false);

        // Flush filers
        var tasks = new List<Task>();
        using (this.lockObject.EnterScope())
        {
            if (this.localFiler is not null)
            {
                tasks.Add(this.localFiler.FlushAsync(terminate));
                if (terminate)
                {
                    this.localFiler = null;
                }
            }

            foreach (var x in this.bucketToS3Filer.Values)
            {
                tasks.Add(x.FlushAsync(terminate));
            }

            if (terminate)
            {
                this.bucketToS3Filer.Clear();
            }
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    #endregion

    private async Task<CrystalResult> LoadAllCrystalsCore(bool useQuery)
    {
        var crystals = this.crystals.GetCrystals(true);
        foreach (var x in crystals)
        {
            var result = await x.PrepareAndLoad(useQuery).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }
        }

        return CrystalResult.Success;
    }

    private IStorage[] GetStorageArray()
    {
        using (this.lockObject.EnterScope())
        {
            return this.configurationToStorage.Values.ToArray();
        }
    }

    /// <summary>
    /// Applies the journal records of one crystal that were added after its snapshot.
    /// </summary>
    private sealed class ReplayTarget
    {
        public ReplayTarget(ICrystalInternal crystal, IStructuralObject data)
        {
            this.Crystal = crystal;
            this.data = data;
            this.storageMap = data as StorageMap;
            this.leadingPosition = crystal.LeadingJournalPosition;
            this.StartingPosition = this.leadingPosition;

            var unsavedPosition = this.storageMap is null ? 0 : this.storageMap.UnsavedPosition;
            if (unsavedPosition != 0 &&
                unsavedPosition.CircularCompareTo(this.leadingPosition) < 0)
            {// Some storage objects were not saved when the map was saved.
                this.StartingPosition = unsavedPosition;
            }
        }

        #region FieldAndProperty

        public ICrystalInternal Crystal { get; }

        public ulong StartingPosition { get; private set; }

        public bool IsRestored { get; private set; }

        private readonly IStructuralObject data;
        private readonly StorageMap? storageMap;
        private readonly ulong leadingPosition;
        private bool isMetadataOnly;

        #endregion

        public bool TryStartFrom(ulong position)
        {
            if (this.storageMap is null && this.data is not SimpleStorageData)
            {
                return false;
            }

            // The locations of the storage files must reflect as many saved files as possible.
            this.StartingPosition = position;
            this.isMetadataOnly = true;
            return true;
        }

        public bool ProcessJournalRecord(ref TinyhandReader reader, ulong recordPosition)
        {
            if (recordPosition.CircularCompareTo(this.StartingPosition) < 0)
            {// Already reflected in the snapshot
                return true;
            }

            bool result;
            if (this.storageMap is null)
            {
                result = this.data.ProcessJournalRecord(ref reader);
            }
            else
            {
                var includeMap = recordPosition.CircularCompareTo(this.leadingPosition) >= 0;
                result = this.storageMap.ProcessJournalRecord(ref reader, this.isMetadataOnly ? 0 : recordPosition, includeMap);
            }

            if (result)
            {
                this.IsRestored = true;
            }

            return result;
        }

        public Task<bool> Complete()
            => this.storageMap is null ? Task.FromResult(true) : this.storageMap.CompleteReplay();
    }
}
