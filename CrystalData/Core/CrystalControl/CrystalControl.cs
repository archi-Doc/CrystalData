// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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
/// The main service of CrystalData. It loads, saves, and shuts down all crystals.
/// </summary>
/// <remarks>
/// Get the instance from the DI container, and use it in this order:<br/>
/// 1. Call <see cref="PrepareAndLoad(bool, bool)"/> once, before any data is accessed, and check the result.<br/>
/// 2. Use the data. It is saved in the background. <see cref="Store(CancellationToken)"/> saves everything now.<br/>
/// 3. Stop all changes, and call <see cref="StoreAndRip(CancellationToken)"/> at the end.<br/>
/// Use one instance for the whole application. Its methods can be called by several threads. Two instances or two processes must not use the same files.
/// </remarks>
/// <example>
/// <code>
/// var control = services.GetRequiredService&lt;CrystalControl&gt;();
/// var result = await control.PrepareAndLoad(useQuery: false);
/// if (result.IsFailure())
/// {
///     return; // The data is not available.
/// }
///
/// var data = services.GetRequiredData&lt;AppData&gt;();
/// data.Count++;
///
/// await control.StoreAndRip();
/// </code>
/// </example>
public partial class CrystalControl
{
    /// <summary>
    /// The extension of binary files, which is added to file names without an extension: <c>.th</c>.
    /// </summary>
    public const string BinaryExtension = ".th";

    /// <summary>
    /// The extension of text files (UTF-8), which is added to file names without an extension: <c>.tinyhand</c>.
    /// </summary>
    public const string Utf8Extension = ".tinyhand";
    internal const int MaximumDelaySeconds = int.MaxValue / 2; // Keeps SystemTimeInSeconds + delay from overflowing.
    private const int MaximumRangeLength = 1024 * 1024 * 4; // The maximum length of the journal that is indexed at once, unless a book is longer.

    private static readonly Dictionary<uint, ReplayTarget> EmptyReplayTargets = new();

    #region FieldAndProperty

    /// <summary>
    /// Gets the root of the background tasks.
    /// </summary>
    public ExecutionRoot Root { get; }

    /// <summary>
    /// Gets a value indicating whether the journal and the metadata have been prepared, so that data can be accessed.
    /// </summary>
    /// <remarks>This does not mean that all crystals have been loaded. Check the result of <see cref="PrepareAndLoad(bool, bool)"/>.</remarks>
    public bool IsPrepared { get; private set; }

    /// <summary>
    /// Gets the current time of a monotonic clock in seconds, which is used to schedule saves. It is not the time of day.
    /// </summary>
    public int SystemTimeInSeconds { get; private set; } // System time in seconds

    /// <summary>
    /// Gets or sets the time from a change to its automatic save in seconds. The initial value is <see cref="CrystalOptions.SaveDelay"/>.
    /// </summary>
    public int DefaultSaveDelaySeconds { get; set; }// Default save delay seconds

    /// <summary>
    /// Gets the options of this control. <see cref="CrystalOptions.DataDirectory"/> is always set here.
    /// </summary>
    public CrystalOptions Options { get; }

    /// <summary>
    /// Gets the metadata of the crystals, such as whether the previous shutdown was clean.
    /// </summary>
    public CrystalSupplement CrystalSupplement { get; }

    /// <summary>
    /// Gets the service that manages the data of storage points in memory, for example its <see cref="StorageControl.MemoryUsage"/>.
    /// </summary>
    public StorageControl StorageControl { get; }

    /// <summary>
    /// Gets the journal, or <see langword="null"/> if no journal is configured or <see cref="PrepareAndLoad(bool, bool)"/> has not been called.
    /// </summary>
    public IJournal? Journal { get; private set; }

    /// <summary>
    /// Gets the configuration of <see cref="Journal"/>, or <see langword="null"/> if there is no journal.
    /// </summary>
    public JournalConfiguration? JournalConfiguration { get; private set; }

    /// <summary>
    /// Gets the access keys for Amazon S3. Add the keys before <see cref="PrepareAndLoad(bool, bool)"/>.
    /// </summary>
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

    /// <summary>
    /// Gets a value indicating whether the journal could not be applied to some of the loaded crystals, because a file cannot be read.
    /// </summary>
    internal bool HasIncompleteReplay => this.incompleteReplays.Count > 0;

    /// <summary>
    /// Gets the journal position when the journal was prepared, or 0 if there is no journal. The records of this session follow it.
    /// </summary>
    internal ulong SessionPosition { get; private set; }

    /// <summary>
    /// Gets the time (UTC) when the first call of <see cref="PrepareAndLoad(bool, bool)"/> started.
    /// </summary>
    internal DateTime StartTime { get; private set; }

    private readonly CrystalControlConfiguration configuration;
    private readonly CrystalControlCore crystalControlCore;
    private readonly JournalLimiter journalLimiter;

    private readonly Lock registrationLock = new();
    private readonly SemaphoreLock prepareLock = new();
    private readonly SemaphoreLock storeLock = new(); // Acquire before replayLock when both are needed.

    // Journal replay after an unclean shutdown
    private readonly SemaphoreLock replayLock = new();
    private readonly ConcurrentQueue<(ICrystalInternal Crystal, IStructuralObject Data)> replayQueue = new(); // Loaded crystals
    private readonly Dictionary<uint, (ulong Start, ulong End)> unclaimedRecords = new(); // Lock:replayLock The range of the records of each plane whose crystal has not been loaded.
    private readonly HashSet<uint> claimedPlanes = new(); // Lock:replayLock The planes whose crystals have been loaded.
    private readonly Dictionary<uint, ulong> discardedPlanes = new(); // Lock:replayLock The position before which the records of a plane are not necessary, because its snapshots have been deleted.
    private readonly List<JournalReplay> incompleteReplays = new(); // Lock:replayLock The replays that are continued later, because a journal file cannot be read.
    private readonly ConcurrentQueue<SimpleStorage> storagesToClean = new(); // The storages that may contain files left by the previous session.
    private readonly ConcurrentDictionary<FileConfiguration, byte> unloadedFiles = new(); // The snapshots that could not be loaded after an unclean shutdown. Their latest changes may only be recorded in the journal.
    private readonly Queue<ICrystalInternal> releaseQueue = new(); // Lock:lockObject The crystals whose release has been suspended.
    private ulong indexedPosition; // Lock:replayLock The records from this position to the end of the replay are included in unclaimedRecords.
    private (ulong Start, ulong End) lostRecords; // Lock:replayLock The range that contains the records after indexedPosition that have been lost.
    private ulong replayEndPosition; // Lock:replayLock (write) The journal position when the replay started, or 0.

    private ThreadSafeTypeKeyHashtable<ICrystalInternal> typeToCrystal = new(); // Type to ICrystal
    private CrystalObjectBase.GoshujinClass crystals = new(); // Crystals

    private Lock lockObject = new();
    private bool preparationCompleted;
    private bool isTerminated; // Lock:storeLock
    private IFiler? localFiler;
    private Dictionary<string, IFiler> bucketToS3Filer = new();
    private Dictionary<StorageConfiguration, IStorage> configurationToStorage = new(StorageConfiguration.MainDirectoryComparer.Instance);
    private IStorage[] storages = []; // The values of configurationToStorage. The array is replaced when a storage is added.

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalControl"/> class. The DI container calls this constructor; do not call it directly.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    /// <param name="configuration">The registered crystals and the journal.</param>
    /// <param name="options">The options.</param>
    /// <param name="storageControl">The service for storage points. It must not be used by another control.</param>
    /// <param name="query">The query that is used with <c>useQuery: true</c>.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="logUnit">The log service.</param>
    /// <param name="storageKey">The access keys for Amazon S3.</param>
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
        this.journalLimiter = new(this);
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

    /// <summary>
    /// Gets the filer that reads and writes one file, without preparing it.
    /// </summary>
    /// <param name="configuration">The file.</param>
    /// <returns>The filer, and the configuration in which a global path is replaced with the actual path.</returns>
    /// <remarks>
    /// Call <see cref="ISingleFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/> before other methods.
    /// Applications should use <see cref="ResolveAndPrepareAndCheckSingleFiler{TData}(FileConfiguration)"/>, which does both.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The type of the configuration is not supported.</exception>
    public (ISingleFiler Filer, FileConfiguration FixedConfiguration) ResolveSingleFiler(FileConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        return (new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path), resolved.FixedConfiguration);
    }

    /// <summary>
    /// Gets the filer for a directory, without preparing it.
    /// </summary>
    /// <param name="configuration">The directory.</param>
    /// <returns>The filer, and the configuration in which a global path is replaced with the actual path.</returns>
    /// <remarks>
    /// Call <see cref="ISingleFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/> before other methods.
    /// Applications should use <see cref="ResolveAndPrepareAndCheckSingleFiler{TData}(DirectoryConfiguration)"/>, which does both.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The type of the configuration is not supported.</exception>
    public (ISingleFiler Filer, DirectoryConfiguration FixedConfiguration) ResolveSingleFiler(DirectoryConfiguration configuration)
    {
        var resolved = this.ResolveFiler(configuration);
        return (new RawFilerToFiler(this, resolved.RawFiler, resolved.FixedConfiguration.Path), resolved.FixedConfiguration);
    }

    /// <summary>
    /// Gets a filer that is ready to read and write one file.
    /// </summary>
    /// <typeparam name="TData">The type that is named in the log if the directory or the bucket cannot be used. It has no other effect.</typeparam>
    /// <param name="configuration">The file: local, global, or Amazon S3.</param>
    /// <returns>The filer and the configuration with the actual path, or <see langword="null"/> for both if the directory or the bucket cannot be used.</returns>
    /// <remarks>The file does not have to exist. The filer can be used until <see cref="StoreAndRip(CancellationToken)"/>.</remarks>
    /// <example>
    /// <code>
    /// var (filer, _) = await control.ResolveAndPrepareAndCheckSingleFiler&lt;MyService&gt;(new LocalFileConfiguration("Data/Note.txt"));
    /// if (filer is not null)
    /// {
    ///     var result = await filer.ReadAsync(0, -1); // The whole file.
    /// }
    /// </code>
    /// </example>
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

    /// <summary>
    /// Gets a filer for a directory, after checking that the directory can be used.
    /// </summary>
    /// <typeparam name="TData">The type that is named in the log if the directory or the bucket cannot be used. It has no other effect.</typeparam>
    /// <param name="configuration">The directory: local, global, or Amazon S3.</param>
    /// <returns>The filer and the configuration with the actual path, or <see langword="null"/> for both if the directory or the bucket cannot be used.</returns>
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

    /// <summary>
    /// Gets the filer that accesses the location of a file: one shared filer for all local files, and one for each bucket.
    /// </summary>
    /// <param name="configuration">The file.</param>
    /// <returns>The filer, and the configuration in which a global path is replaced with the actual path.</returns>
    /// <remarks>Call <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/> before other methods.</remarks>
    /// <exception cref="InvalidOperationException">The type of the configuration is not supported.</exception>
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

    /// <summary>
    /// Gets the filer that accesses the location of a directory: one shared filer for all local files, and one for each bucket.
    /// </summary>
    /// <param name="configuration">The directory.</param>
    /// <returns>The filer, and the configuration in which a global path is replaced with the actual path.</returns>
    /// <remarks>Call <see cref="IFiler.PrepareAndCheck(PrepareParam, PathConfiguration)"/> before other methods.</remarks>
    /// <exception cref="InvalidOperationException">The type of the configuration is not supported.</exception>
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

    /// <summary>
    /// Gets the storage of a configuration. Configurations with the same primary directory get the same storage. This method is used by crystals.
    /// </summary>
    /// <param name="configuration">The configuration. It is replaced with a configuration that contains the actual directories.</param>
    /// <returns>The storage, which may not have been prepared.</returns>
    /// <exception cref="InvalidOperationException">The type of the configuration is not supported.</exception>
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

                var key = configuration with { DirectoryConfiguration = this.NormalizeDirectory(configuration.DirectoryConfiguration), };
                if (!this.configurationToStorage.TryGetValue(key, out storage))
                {
                    storage = new SimpleStorage(this);
                    this.configurationToStorage.TryAdd(key, storage);
                    this.storages = [.. this.storages, storage,];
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

    /// <summary>
    /// Restores the configurations of all crystals that were registered with <see cref="ICrystalConfigurationContext.AddCrystal{TData}(CrystalConfiguration)"/>.
    /// </summary>
    /// <remarks>It undoes <see cref="LoadConfigurations(FileConfiguration)"/> and <see cref="ICrystal.Configure(CrystalConfiguration)"/>. As with <see cref="ICrystal.Configure(CrystalConfiguration)"/>, crystals that have been loaded must be prepared again.</remarks>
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

    /// <summary>
    /// Writes the configurations of the crystals that were registered with <see cref="ICrystalConfigurationContext.AddCrystal{TData}(CrystalConfiguration)"/> to a text file, which can be edited.
    /// </summary>
    /// <param name="configuration">The file to write.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason why the file could not be written.</returns>
    /// <remarks>The file contains the full name of each data type and its configuration. The options and the journal are not included.</remarks>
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
    /// Loads all crystals that have not been loaded, for example after <c>PrepareAndLoad(loadCrystals: false)</c>.
    /// </summary>
    /// <param name="useQuery"><see langword="true"/> to ask <see cref="ICrystalDataQuery"/> if data cannot be loaded; <see langword="false"/> to never wait for input.</param>
    /// <returns>A task that completes when all crystals have been loaded.</returns>
    /// <exception cref="IOException">A crystal cannot be loaded.</exception>
    /// <exception cref="InvalidOperationException"><see cref="PrepareAndLoad(bool, bool)"/> has not been called.</exception>
    public async Task LoadAllCrystals(bool useQuery = false)
    {
        var result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
        if (result.IsFailure())
        {
            throw new IOException($"Failed to load crystals: {result}.");
        }
    }

    /// <summary>
    /// Applies the configurations in a file that was written by <see cref="SaveConfigurations(FileConfiguration)"/>.
    /// </summary>
    /// <param name="configuration">The file to read.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/>, <see cref="CrystalResult.NotFound"/> if there is no file, <see cref="CrystalResult.DeserializationFailed"/> if the file is not valid, or another reason why it could not be read.
    /// </returns>
    /// <remarks>
    /// Call this method before <see cref="PrepareAndLoad(bool, bool)"/>, so that the data is loaded from the new files.
    /// Types that are not registered are ignored, and registered types that are not in the file are not changed.
    /// </remarks>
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
    /// Loads all crystals, and starts the automatic saves. Call it once at the start, before any data is accessed, and <b>check the result</b>.
    /// </summary>
    /// <param name="useQuery">
    /// <see langword="true"/> (default) to ask the registered <see cref="ICrystalDataQuery"/> if data cannot be loaded. The default implementation <b>waits for input on the console</b>.<br/>
    /// <see langword="false"/> to never wait: new data is created if there is no valid data, and a newer backup is loaded. Use it in services and tests.
    /// </param>
    /// <param name="loadCrystals">
    /// <see langword="false"/> to load each crystal at its first access, or by <see cref="LoadAllCrystals(bool)"/>.
    /// After an unclean shutdown, all crystals are always loaded.
    /// </param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/>, or the reason of the first failure, such as <see cref="CrystalResult.FileOperationError"/> if a file is locked, or <see cref="CrystalResult.NoAccess"/> if a directory or a bucket cannot be used.
    /// </returns>
    /// <remarks>
    /// If the previous shutdown was not clean, the changes in the journal are applied to the data.
    /// Data that cannot be read is not replaced: after a failure, correct the cause, and call this method again.
    /// After a success, further calls have no effect.
    /// </remarks>
    public async Task<CrystalResult> PrepareAndLoad(bool useQuery = true, bool loadCrystals = true)
    {
        using var prepareScope = await this.prepareLock.EnterScopeAsync().ConfigureAwait(false);
        if (this.preparationCompleted)
        {
            return CrystalResult.Success;
        }
        else if (this.StartTime == default)
        {
            this.StartTime = DateTime.UtcNow;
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
            this.SessionPosition = this.SessionPosition == 0 ? journal.GetCurrentPosition() : this.SessionPosition;
            result = await this.CrystalSupplement.LimitLeadingJournalPosition(journal.GetCurrentPosition()).ConfigureAwait(false);
            if (result.IsFailure())
            {
                return result;
            }

            if (this.IsPrepared)
            {// The data may have been changed since the first call.
            }
            else if (this.CrystalSupplement.IsRip)
            {// All changes were saved by the previous shutdown.
                this.CrystalSupplement.SetObsoleteJournalPosition(journal.GetCurrentPosition());
            }
            else if (!this.CrystalSupplement.IsSupplementLoaded && journal is SimpleJournal { HasLostBooks: false, })
            {// The supplement has been lost, but journal files are deleted only if their records are obsolete.
                this.CrystalSupplement.SetObsoleteJournalPosition(journal.GetStartingPosition());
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

            if (this.HasIncompleteReplay)
            {// The previous call could not read the journal.
                result = await this.ReadJournal().ConfigureAwait(false);
                if (result.IsFailure())
                {
                    return result;
                }
            }

            // Load all crystals
            CrystalResult replayResult;
            try
            {
                result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
            }
            finally
            {// Read journal. This is necessary even if some crystals could not be loaded: otherwise, the changes of the others would be lost when they are saved.
                replayResult = await this.ReadJournal().ConfigureAwait(false);
                if (replayResult.IsFailure())
                {// The data does not include all changes, so it must not be used or saved until the journal can be read.
                    foreach (var x in this.crystals.GetCrystals(true))
                    {
                        await x.SuspendLoading().ConfigureAwait(false);
                    }
                }
            }

            result = result.IsFailure() ? result : replayResult;
            if (result.IsFailure())
            {
                return result;
            }
        }

        this.preparationCompleted = true;
        this.crystalControlCore.SendSignal(ExecutionSignal.Start);
        return CrystalResult.Success;
    }

    /// <summary>
    /// Saves all crystals, the data of all storage points, the journal, and the metadata. The data stays in memory.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation, including the wait for a locked storage point. Data that has already been saved stays saved.</param>
    /// <returns>A task that completes when everything has been written.</returns>
    /// <remarks>
    /// Data that has not changed is not written. Do not hold a lock or a <see cref="DataScope{TData}"/> of the data while you await this method, because it waits for them.<br/>
    /// Locked storage points are saved last. To limit the wait, use a token that is canceled after some time: the locked data is then saved in the background later.
    /// </remarks>
    /// <exception cref="IOException">Some data could not be saved. The other data has been saved, and the automatic saves try it again.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public Task Store(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.StoreOnly, cancellationToken);

    /// <summary>
    /// Saves everything, and removes the data from memory. It is loaded again at the next access.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation. Data that has already been saved stays saved.</param>
    /// <returns>A task that completes when everything has been written.</returns>
    /// <remarks>
    /// Data that is changed while it is saved is saved again before it is removed. A change that is in progress at the moment of the removal can be lost, except in storage points and <c>RepeatableRead</c> collections, so stop other changes before.<br/>
    /// Do not use references to the old data afterwards, because their changes are not saved. Get the data again from <see cref="ICrystal{TData}.Data"/>, also after a cancellation or a failure. Data that is registered as a singleton is saved, but stays in memory.<br/>
    /// The method waits for locked storage points, and up to <see cref="CrystalOptions.TimeoutUntilForcedRelease"/> for the writers of <c>RepeatableRead</c> collections, which do not accept new writers in the meantime. Pinned storage points, and storage points that other threads load in the meantime, stay in memory.<br/>
    /// After a cancellation or a failure, the collections accept new writers again. If a collection is a member of the data, this is only possible after its writers have finished: the background task then releases the data, and it is loaded again.
    /// </remarks>
    /// <exception cref="IOException">Some data could not be saved, and stays in memory. The other data has been saved.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public Task StoreAndRelease(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.TryRelease, cancellationToken);

    /// <summary>
    /// Saves everything, marks the shutdown as clean, and stops the services. It must be the last operation on the data.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation. After a cancellation, the shutdown is not clean.</param>
    /// <returns>A task that completes when the shutdown is finished.</returns>
    /// <remarks>
    /// Stop all changes before you call this method. As soon as it starts, storage points in a storage can no longer be locked (<see cref="DataScopeResult.Shutdown"/>), also after a failure or a cancellation. It waits until the existing scopes are disposed, but not for storage points that other threads load in the meantime.<br/>
    /// After a clean shutdown, the next start does not need the journal. If this method is not called, the changes after the last saves are lost, or restored from the journal.<br/>
    /// Crystals created with <c>isUnmanaged: true</c> are not saved. If they have changes that are only in the journal, or if a crystal could not be loaded after a crash, the shutdown is not marked as clean.<br/>
    /// Do not use the data, the crystals, or this control afterwards.
    /// </remarks>
    /// <exception cref="IOException">Some data could not be saved. The other data has been saved. Correct the cause, and call this method again.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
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
    /// Deletes the files, the backups, and the storages of all crystals, see <see cref="ICrystal.Delete"/>. <b>This cannot be undone.</b>
    /// </summary>
    /// <returns>A task that completes when the files have been deleted.</returns>
    /// <remarks>Failures are only logged. Journal files, the supplement file, and crystals created with <c>isUnmanaged: true</c> are not deleted.</remarks>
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

        await this.StoreJournal().ConfigureAwait(false); // The deletions have been recorded. The application may delete the directory of the journal now, so the background task must not write a file later.
    }

    /// <summary>
    /// Deletes a local directory and everything in it, for example the data of a test. <b>This cannot be undone.</b>
    /// </summary>
    /// <param name="directoryConfiguration">The directory: local, or global in a local directory. Other types have no effect.</param>
    /// <remarks>Errors are ignored. <see cref="CrystalOptions.DataDirectory"/>, the directories that contain it, and root directories are never deleted.</remarks>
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
                if (!this.ContainsOtherFiles(path))
                {
                    Directory.Delete(path, true);
                    (this.localFiler as LocalFiler)?.ForgetDirectory(path); // Deleted on purpose, so the directory is created again when a file is written.
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Creates a new crystal at each call. Use it to save several files of the same type.
    /// </summary>
    /// <typeparam name="TData">The data type: a class with <c>[TinyhandObject]</c>, or a <c>GoshujinClass</c>.</typeparam>
    /// <param name="configuration">The settings, or <see langword="null"/> to call <see cref="ICrystal.Configure(CrystalConfiguration)"/> later. Use a different file for each crystal.</param>
    /// <param name="isUnmanaged"><see langword="true"/> to exclude the crystal from <see cref="Store(CancellationToken)"/>, <see cref="StoreAndRelease(CancellationToken)"/>, <see cref="StoreAndRip(CancellationToken)"/>, and <see cref="DeleteAll"/>. The automatic saves still include it. Save it before <see cref="StoreAndRip(CancellationToken)"/>: otherwise, its latest changes can only be restored from the journal, and the shutdown is not marked as clean.</param>
    /// <returns>The new crystal. Keep it, because it cannot be found by its type.</returns>
    /// <remarks>The data is loaded at the first access to <see cref="ICrystal{TData}.Data"/>, which blocks the thread. To avoid this, call <see cref="ICrystal.PrepareAndLoad(bool)"/> first.</remarks>
    /// <example>
    /// <code>
    /// var crystal = control.CreateCrystal&lt;AppData&gt;(new CrystalConfiguration(new LocalFileConfiguration("Data/User1.th")));
    /// await crystal.PrepareAndLoad(useQuery: false);
    /// crystal.Data.Count++;
    /// </code>
    /// </example>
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
    /// Gets the registered crystal of a type, or creates and registers it. Use it to register types at run time.
    /// </summary>
    /// <typeparam name="TData">The data type: a class with <c>[TinyhandObject]</c>, or a <c>GoshujinClass</c>.</typeparam>
    /// <param name="configuration">The settings of a new crystal. They are ignored if the type is already registered.</param>
    /// <returns>The only registered crystal of the type.</returns>
    /// <remarks>The data of a new crystal is loaded at the first access to <see cref="ICrystal{TData}.Data"/>, which blocks the thread. To avoid this, call <see cref="ICrystal.PrepareAndLoad(bool)"/> first.</remarks>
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

    /// <summary>
    /// Gets the registered crystal of a type.
    /// </summary>
    /// <typeparam name="TData">The data type.</typeparam>
    /// <returns>The crystal.</returns>
    /// <exception cref="InvalidOperationException">The type is not registered.</exception>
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

    /// <summary>
    /// Merges the journal files immediately. This method is for tests of CrystalData.
    /// </summary>
    /// <returns>A task that completes when the files have been merged.</returns>
    public async Task MergeJournalForTest()
    {
        if (this.Journal is SimpleJournal simpleJournal)
        {
            await simpleJournal.MergeForTest().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks the journal: applies it to older history files, and compares the results with the newer files.
    /// </summary>
    /// <returns><see langword="true"/> if all results are equal, or there is nothing to compare; otherwise, <see langword="false"/>.</returns>
    /// <remarks>This method is for tests. It needs a journal and at least two history files. The details are logged.</remarks>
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

    /// <summary>
    /// Writes the number and the total size of the files of each storage to the console, for debugging.
    /// </summary>
    public void Dump()
    {
        var storages = this.GetStorageArray();
        foreach (var x in storages)
        {
            x.Dump();
        }
    }

    /// <summary>
    /// Writes the changes in the journal to its files now, instead of at the next interval. It has no effect without a journal.
    /// </summary>
    /// <returns>A task that completes when the journal has been written.</returns>
    /// <remarks>Failures are not reported. Use <see cref="Store(CancellationToken)"/> if the result is important.</remarks>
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
            crystal.ReplayResult = CrystalResult.NotStarted; // The data is not saved until the journal has been applied.
            this.replayQueue.Enqueue((crystal, structuralObject));
        }
    }

    /// <summary>
    /// Applies the journal to a crystal loaded after <see cref="PrepareAndLoad(bool, bool)"/> started to replay the journal (e.g. a crystal created dynamically).
    /// </summary>
    /// <param name="crystal">The crystal that was added by <see cref="AddReplayTarget(ICrystalInternal, object)"/>.</param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the data is up-to-date, or if <see cref="PrepareAndLoad(bool, bool)"/> is going to apply the journal; otherwise, the reason why the journal cannot be read.
    /// The next call continues the replay.
    /// </returns>
    internal async Task<CrystalResult> ReplayLoadedCrystal(ICrystalInternal crystal)
    {
        if (crystal.ReplayResult.IsSuccess() || Volatile.Read(ref this.replayEndPosition) == 0)
        {
            return CrystalResult.Success;
        }

        await this.ReadJournal(crystal).ConfigureAwait(false);
        return crystal.ReplayResult;
    }

    /// <summary>
    /// Determines whether a snapshot was saved by a previous session after the last record that the journal contains. The process ended before the following records were saved, or they have been lost.
    /// </summary>
    /// <param name="waypoint">The waypoint of the loaded snapshot.</param>
    /// <returns><see langword="true"/> if there was no record at the position of the snapshot when the journal was prepared. The new records can begin at any other position, so it must not be used.</returns>
    internal bool IsAheadOfJournal(Waypoint waypoint)
    {
        if (this.Journal is null || waypoint.JournalPosition.CircularCompareTo(this.SessionPosition) <= 0)
        {
            return false;
        }

        using (this.crystals.LockObject.EnterScope())
        {// Otherwise, the data has been loaded or created in this session, and has been saved since then.
            return !this.crystals.PlaneChain.ContainsKey(waypoint.Plane);
        }
    }

    /// <summary>
    /// Remembers the crystals that cannot be loaded after an unclean shutdown. The next shutdown is not marked as clean while there are any, so that the journal can still be applied to them.
    /// </summary>
    /// <param name="fileConfiguration">The file of the crystal. The application may load it with another crystal later.</param>
    /// <param name="result">The result of the attempt.</param>
    internal void ReportLoadResult(FileConfiguration fileConfiguration, CrystalResult result)
    {
        if (!this.RequiresReplay)
        {
            return;
        }
        else if (result.IsSuccess())
        {
            this.unloadedFiles.TryRemove(fileConfiguration, out _);
        }
        else
        {
            this.unloadedFiles[fileConfiguration] = 0;
        }
    }

    /// <summary>
    /// Records that the snapshots of a plane have been deleted or replaced with new data. Its earlier records are not necessary any more, and must not prevent the deletion of journal files.
    /// </summary>
    /// <param name="plane">The plane, or 0 if there is none.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task DiscardRecords(uint plane)
    {
        if (plane == 0 || this.Journal is not { } journal)
        {
            return;
        }

        var position = journal.GetCurrentPosition();
        AddDiscardedRecord(journal, plane, 0);
        if (this.RequiresReplay)
        {
            using var lockScope = await this.replayLock.EnterScopeAsync().ConfigureAwait(false);
            this.discardedPlanes[plane] = position;
            this.unclaimedRecords.Remove(plane);
        }
    }

    /// <summary>
    /// Determines whether a directory must not be deleted as a whole, since it is a root directory, <see cref="CrystalOptions.DataDirectory"/>, or a directory that contains it.
    /// </summary>
    /// <param name="directory">The path of the directory. A relative path is combined with <see cref="CrystalOptions.DataDirectory"/>.</param>
    /// <returns><see langword="true"/> if the directory can contain any files; otherwise, <see langword="false"/>.</returns>
    internal bool ContainsOtherFiles(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetRootedFile(this, directory)));
        var dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.Options.DataDirectory));
        return Path.GetDirectoryName(path) is null ||
            dataDirectory.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            dataDirectory.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Records that the changes of a crystal since a missing one have been discarded while the journal was applied, so that new changes can be restored. See <see cref="JournalGap"/>.
    /// </summary>
    /// <param name="dataType">The data type of the crystal.</param>
    /// <param name="plane">The plane of the crystal.</param>
    /// <param name="gapPosition">The journal position of the missing change.</param>
    internal void DiscardChanges(Type dataType, uint plane, ulong gapPosition)
    {
        this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Discarded, dataType.FullName ?? string.Empty);
        AddDiscardedRecord(this.Journal!, plane, gapPosition);
    }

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

    /// <summary>
    /// Determines whether crystals that are not being deleted use a storage.
    /// </summary>
    /// <param name="storage">The storage.</param>
    /// <returns><see langword="true"/> if there is such a crystal, which has been prepared.</returns>
    internal bool IsStorageUsed(IStorage storage)
    {
        foreach (var x in this.crystals.GetCrystals(true))
        {
            if (x.UsesStorage(storage))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Examines a storage after an unclean shutdown.
    /// </summary>
    /// <param name="storage">The storage.</param>
    internal void AddStorageToClean(SimpleStorage storage)
        => this.storagesToClean.Enqueue(storage);

    /// <summary>
    /// Deletes a part of the files that the previous session has left in the storages. This method is called every second.
    /// </summary>
    /// <param name="duration">The time after which the method returns, so that it does not delay the saves.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task CleanStorages(TimeSpan duration)
    {
        if (!this.storagesToClean.TryDequeue(out var storage))
        {
            return;
        }

        try
        {
            if (!await storage.DeleteUnlistedFiles(duration).ConfigureAwait(false))
            {
                this.storagesToClean.Enqueue(storage);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {// Keep the background task running (it would stop saving and releasing everything).
            this.Logger.GetWriter(LogLevel.Error)?.Write($"Failed to examine the storage files: {ex.Message}");
        }
    }

    /// <summary>
    /// Requests the background task to complete or cancel the release of a crystal.
    /// </summary>
    /// <param name="crystal">The crystal whose collections have been closed, although the data could not be released.</param>
    internal void AddToReleaseQueue(ICrystalInternal crystal)
    {
        using (this.lockObject.EnterScope())
        {
            if (!this.releaseQueue.Contains(crystal))
            {
                this.releaseQueue.Enqueue(crystal);
            }
        }
    }

    /// <summary>
    /// Completes the releases that have been suspended, because a collection in the data had a writer. This method is called every second.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the operation.</returns>
    internal async Task CompleteReleases(CancellationToken cancellationToken)
    {
        for (var i = this.releaseQueue.Count; i > 0; i--)
        {
            ICrystalInternal? crystal;
            using (this.lockObject.EnterScope())
            {
                if (!this.releaseQueue.TryDequeue(out crystal))
                {
                    return;
                }
            }

            if (!crystal.IsReleaseSuspended)
            {// The crystal was being saved by another thread when the release was canceled.
                crystal.CancelRelease();
                continue;
            }

            try
            {
                await crystal.StoreData(StoreMode.TryRelease, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// Keep the background task running (it would stop saving and releasing everything).
                this.Logger.GetWriter(LogLevel.Error)?.Write($"Suspended release failed: {ex.Message}");
            }

            if (crystal.IsReleaseSuspended)
            {// There is still a writer, the data could not be saved, or the crystal is being saved by another thread.
                this.AddToReleaseQueue(crystal);
            }
        }
    }

    internal bool UpdateTime()
    {
        var previous = this.SystemTimeInSeconds;
        this.SystemTimeInSeconds = (int)(Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        return previous != this.SystemTimeInSeconds;
    }

    /// <summary>
    /// Saves the crystals that are due, for a limited time.
    /// </summary>
    /// <param name="tempArray">The array that receives the crystals of a batch.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the time was not sufficient, and there may be more crystals to be saved now.</returns>
    internal async Task<bool> ProcessSaveQueue(ICrystalInternal[] tempArray, CancellationToken cancellationToken)
    {
        var startTime = Stopwatch.GetTimestamp();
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
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                try
                {
                    var saveResult = await tempArray[i].StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
                    if (saveResult is not (CrystalResult.Success or CrystalResult.NotStarted or CrystalResult.DataIsLocked or CrystalResult.NotPrepared or CrystalResult.Deleted))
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
                return false;
            }
            else if (Stopwatch.GetElapsedTime(startTime) >= StorageControl.ProcessingTime)
            {
                return true;
            }
        }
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
    /// Applies the journal records added before the unclean shutdown to the crystals loaded since the last call, and continues the replays that were interrupted.
    /// </summary>
    /// <param name="crystal">The crystal whose replay is continued, or <see langword="null"/> to continue all replays.</param>
    /// <returns><see cref="CrystalResult.Success"/>, or the reason why a journal file cannot be read. No record is skipped: the next call continues with the same file.</returns>
    private async Task<CrystalResult> ReadJournal(ICrystalInternal? crystal = default)
    {
        if (this.Journal is not SimpleJournal journal)
        {
            return CrystalResult.Success;
        }

        using var lockScope = await this.replayLock.EnterScopeAsync().ConfigureAwait(false);
        if (this.replayEndPosition == 0)
        {// The records added from now on are already reflected in the crystals.
            this.indexedPosition = ((IJournal)journal).GetCurrentPosition();
            Interlocked.Exchange(ref this.replayEndPosition, this.indexedPosition); // Crystals added to the queue after this are processed by ReplayLoadedCrystal().
        }

        var result = CrystalResult.Success;
        foreach (var x in this.incompleteReplays.ToArray())
        {
            if (crystal is null || x.Contains(crystal))
            {
                await Continue(x).ConfigureAwait(false);
            }
        }

        // Crystals that are loaded at the start share one replay. The others are replayed separately, since each of them can fail.
        while (this.GetReplayTargets(((IJournal)journal).GetStartingPosition(), crystal is not null) is { } targets)
        {
            var (startPosition, endPosition) = this.GetReplayRange(targets);
            var replay = new JournalReplay(targets, startPosition, endPosition);
            this.incompleteReplays.Add(replay);
            await Continue(replay).ConfigureAwait(false);
        }

        return result;

        async Task Continue(JournalReplay replay)
        {
            var replayResult = await this.Replay(journal, replay).ConfigureAwait(false);
            if (replayResult.IsSuccess())
            {
                this.incompleteReplays.Remove(replay);
            }
            else
            {
                result = replayResult;
            }
        }
    }

    private async Task<CrystalResult> Replay(SimpleJournal journal, JournalReplay replay)
    {// Lock:replayLock
        var failure = false;
        var endPosition = replay.EndPosition;
        if (replay.Position == replay.StartPosition)
        {
            replay.Position = journal.GetRecordPosition(replay.StartPosition);
        }

        while (replay.Position.CircularCompareTo(endPosition) < 0)
        {
            var journalResult = await journal.ReadBooks(replay.Position, endPosition).ConfigureAwait(false);
            if (journalResult.Result.IsUnreadable())
            {// The file may be readable later.
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Unreadable, journalResult.Result.ToString());
                replay.Interrupt(journalResult.Result);
                return journalResult.Result;
            }
            else if (journalResult.Result.IsFailure())
            {
                if (journalResult.Position.CircularCompareTo(replay.Position) > 0)
                {// The records before the lost ones are applied first.
                    endPosition = journalResult.Position;
                }
                else
                {
                    this.SkipLostRecords(replay, journal.GetNextBookPosition(replay.Position));
                    endPosition = replay.EndPosition;
                }

                continue;
            }

            try
            {
                var offset = replay.Position.CircularCompareTo(replay.StartPosition) < 0 ? SkipRecords(replay, journalResult.Data.Span) : 0;
                if (offset < 0 || !this.ProcessJournal(replay.Targets, replay.Position + (uint)offset, endPosition, journalResult.Data.Memory[offset..], ref failure))
                {
                    this.SkipLostRecords(replay, replay.EndPosition);
                    break;
                }
            }
            finally
            {
                journalResult.Data.Return();
                journal.LimitMemoryUsage(); // The books stay in memory after they are read.
            }

            replay.Position = journalResult.Position;
            if (replay.Position == endPosition)
            {
                endPosition = replay.EndPosition;
            }
        }

        if (!replay.HasLostRecords)
        {
            this.indexedPosition = Arc.BaseHelper.CircularMin(this.indexedPosition, replay.StartPosition);
        }

        this.Logger.GetWriter(LogLevel.Debug)?.Write($"Journal read {replay.StartPosition} - {replay.EndPosition}");
        StringBuilder? restored = default;
        foreach (var x in replay.Targets)
        {
            if (!await x.Value.Complete().ConfigureAwait(false))
            {
                failure = true;
            }

            this.unclaimedRecords.Remove(x.Key);
            if (x.Value.HasLostRecords)
            {
                await x.Value.Crystal.ReportDataLoss().ConfigureAwait(false);
            }

            x.Value.Crystal.ReplayResult = CrystalResult.Success;
            if (x.Value.HasLostRecords)
            {// New changes can be restored only if they follow a snapshot that does not require the lost records.
                failure = true;
                x.Value.RequestSave(this.replayEndPosition);
            }

            if (x.Value.GapPosition != 0)
            {
                this.DiscardChanges(x.Value.Crystal.DataType, x.Key, x.Value.GapPosition);
            }

            if (x.Value.IsRestored)
            {
                restored ??= new();
                restored.Append($"{x.Value.Crystal.DataType.FullName}, ");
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

        return CrystalResult.Success;
    }

    /// <summary>
    /// Finds the first record that is necessary for the replay. If a crash has lost the latest records, the journal continues from an earlier position,
    /// so the position of a snapshot that was saved before the crash, and is loaded later, can be in the middle of another record.
    /// </summary>
    /// <param name="replay">The replay. Its starting position is moved to the record.</param>
    /// <param name="data">The journal from the current position of the replay.</param>
    /// <returns>The offset of the record in the data, or -1 if the data is corrupted.</returns>
    private static int SkipRecords(JournalReplay replay, ReadOnlySpan<byte> data)
    {
        var reader = new TinyhandReader(data);
        while ((replay.Position + (uint)reader.Consumed).CircularCompareTo(replay.StartPosition) < 0)
        {
            if (!reader.TryReadJournalHeader(out var length, out _) || !reader.TryAdvance(length))
            {
                return -1;
            }
        }

        replay.StartPosition = replay.Position + (uint)reader.Consumed;
        return reader.Consumed;
    }

    /// <summary>
    /// Continues the replay after the records that have been lost.
    /// </summary>
    private void SkipLostRecords(JournalReplay replay, ulong position)
    {
        replay.HasLostRecords = true;
        replay.Position = position == 0 ? replay.EndPosition : Arc.BaseHelper.CircularMin(position, replay.EndPosition);
        foreach (var x in replay.Targets.Values)
        {
            if (x.SkipLostRecords(replay.Position))
            {
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Lost, x.Crystal.DataType.FullName ?? string.Empty);
            }
        }
    }

    /// <summary>
    /// Reads a part of the journal that was not necessary for the replay, and finds the records of the crystals that have not been loaded.<br/>
    /// The caller must hold <see cref="replayLock"/>, and call this method until <see cref="indexedPosition"/> reaches the starting position.
    /// </summary>
    /// <param name="journal">The journal.</param>
    /// <param name="startingPosition">The position of the first record to be read.</param>
    /// <returns><see langword="true"/> if <see cref="indexedPosition"/> was updated; <see langword="false"/> if the journal cannot be read.</returns>
    private async Task<bool> IndexJournal(SimpleJournal journal, ulong startingPosition)
    {
        // The journal is read backwards, since the records from the indexed position must be complete.
        var length = Math.Min(this.indexedPosition - startingPosition, MaximumRangeLength);
        var start = Arc.BaseHelper.CircularMax(journal.GetBookPosition(this.indexedPosition - length), startingPosition);
        var result = await journal.ReadRange(start, this.indexedPosition).ConfigureAwait(false);
        while (result.Result.IsFailure())
        {
            if (result.Result.IsUnreadable())
            {// The file may be readable later.
                return false;
            }

            // The records of a damaged or missing file cannot be applied to any crystal, so only the records after it are read.
            var nextPosition = journal.GetNextBookPosition(result.Position);
            if (nextPosition == 0 || nextPosition.CircularCompareTo(this.indexedPosition) >= 0)
            {// They have already been read.
                this.AddLostRecords(result.Position, this.indexedPosition);
                this.indexedPosition = result.Position;
                return true;
            }

            start = nextPosition;
            result = await journal.ReadRange(start, this.indexedPosition).ConfigureAwait(false);
        }

        var failure = false;
        var success = this.ProcessJournal(EmptyReplayTargets, start, this.indexedPosition, result.Data.Memory, ref failure);
        result.Data.Return();
        journal.LimitMemoryUsage(); // The books stay in memory after they are read.
        if (success)
        {
            this.indexedPosition = start;
        }

        return success;
    }

    /// <summary>
    /// Extends the range of the lost records, so that they are found when a crystal is loaded later. The journal is read backwards, so the end does not change.
    /// </summary>
    private void AddLostRecords(ulong start, ulong end)
        => this.lostRecords = (start, this.lostRecords.End == 0 ? end : this.lostRecords.End);

    /// <summary>
    /// Gets the position of the first record of the crystals that have not been loaded. The caller must hold <see cref="replayLock"/>.
    /// </summary>
    /// <param name="position">The upper limit.</param>
    /// <returns>The position of the first record, or the upper limit if there are no such records before it.</returns>
    private ulong GetUnclaimedPosition(ulong position)
    {
        foreach (var x in this.unclaimedRecords.Values)
        {
            position = Arc.BaseHelper.CircularMin(position, x.Start);
            if (this.lostRecords.End != 0 && x.End.CircularCompareTo(this.lostRecords.Start) > 0)
            {// The records may depend on lost ones, which must be found when the crystal is loaded.
                position = Arc.BaseHelper.CircularMin(position, this.lostRecords.Start);
            }
        }

        foreach (var x in this.incompleteReplays)
        {
            position = Arc.BaseHelper.CircularMin(position, x.StartPosition);
        }

        return position;
    }

    private Dictionary<uint, ReplayTarget>? GetReplayTargets(ulong firstPosition, bool isSingle)
    {
        if (firstPosition == 0)
        {// No journal books
            firstPosition = this.replayEndPosition;
        }

        Dictionary<uint, ReplayTarget>? targets = default;
        while (this.replayQueue.TryPeek(out var x))
        {// Lock:replayLock
            var plane = x.Crystal.Waypoint.Plane;
            if (targets?.ContainsKey(plane) == true)
            {// Another object uses the same file.
                break;
            }

            this.replayQueue.TryDequeue(out _);
            this.claimedPlanes.Add(plane);
            foreach (var y in this.incompleteReplays)
            {// The application may discard a crystal that could not be loaded, and create another one for the same file.
                y.Remove(plane);
            }

            this.incompleteReplays.RemoveAll(y => y.Targets.Count == 0);
            var target = new ReplayTarget(x.Crystal, x.Data);
            target.SkipObsoleteRecords(firstPosition, this.CrystalSupplement.ObsoleteJournalPosition);
            if (target.StartingPosition.CircularCompareTo(this.replayEndPosition) >= 0)
            {// Up-to-date
                this.unclaimedRecords.Remove(plane);
                x.Crystal.ReplayResult = CrystalResult.Success;
                continue;
            }

            if (target.StartingPosition.CircularCompareTo(firstPosition) < 0)
            {// The records following the saved data were lost.
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Lost, x.Crystal.DataType.FullName ?? string.Empty);
                if (!target.TryStartFrom(firstPosition))
                {// Later changes are not applied to the data, since they depend on the lost ones. New changes require a snapshot that follows them.
                    x.Crystal.RequestSave(true);
                    this.unclaimedRecords.Remove(plane);
                    x.Crystal.ReplayResult = CrystalResult.Success;
                    continue;
                }
            }

            targets ??= new();
            targets.Add(plane, target);
            if (isSingle)
            {
                break;
            }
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
            if (isIndexed && position.CircularCompareTo(this.lostRecords.End) < 0)
            {// The lost records can include changes of the crystal.
                start = Arc.BaseHelper.CircularMin(start, Arc.BaseHelper.CircularMax(position, this.lostRecords.Start));
                end = Arc.BaseHelper.CircularMax(end, this.lostRecords.End);
            }

            if (this.unclaimedRecords.TryGetValue(x.Key, out var range))
            {// It is removed when the records have been applied.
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
                    else if (plane != 0 && !this.claimedPlanes.Contains(plane) && !this.IsDiscarded(plane, recordPosition, ref recordReader))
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
        }

        return true;
    }

    private static void AddDiscardedRecord(IJournal journal, uint plane, ulong gapPosition)
    {
        journal.GetWriter(JournalType.Record, out var writer);
        writer.WriteLocatorRecord();
        writer.Write(plane);
        JournalGap.WriteDiscarded(ref writer, gapPosition);
        journal.Add(ref writer);
    }

    /// <summary>
    /// Determines whether a record of a crystal that has not been loaded is unnecessary, because the snapshots were deleted later, and excludes the earlier records when the deletion is found. The caller must hold <see cref="replayLock"/>.
    /// </summary>
    private bool IsDiscarded(uint plane, ulong recordPosition, ref TinyhandReader reader)
    {
        if (!JournalGap.IsDeletion(ref reader))
        {// The journal can be read backwards, so the deletion may already be known.
            return this.discardedPlanes.TryGetValue(plane, out var position) && recordPosition.CircularCompareTo(position) < 0;
        }

        // See DiscardRecords().
        ref var discardedPosition = ref CollectionsMarshal.GetValueRefOrAddDefault(this.discardedPlanes, plane, out var exists);
        discardedPosition = exists ? Arc.BaseHelper.CircularMax(discardedPosition, recordPosition) : recordPosition;
        if (this.unclaimedRecords.TryGetValue(plane, out var range))
        {
            this.unclaimedRecords.Remove(plane);
            if (range.End.CircularCompareTo(recordPosition) > 0)
            {
                this.unclaimedRecords.Add(plane, (Arc.BaseHelper.CircularMax(range.Start, recordPosition), range.End));
            }
        }

        return true;
    }

    private async Task Store(bool terminate, StoreMode storeMode, CancellationToken cancellationToken)
    {
        if (!await this.storeLock.EnterAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new OperationCanceledException(cancellationToken);
        }

        try
        {
            StoreContext.Current = new() { IncludesStorageObjects = true, CancellationToken = cancellationToken, };
            await this.StoreAll(terminate, storeMode, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.storeLock.Exit();
        }
    }

    private async Task StoreAll(bool terminate, StoreMode storeMode, CancellationToken cancellationToken)
    {// Lock:storeLock
        cancellationToken.ThrowIfCancellationRequested();
        var goshujin = new ReleaseTask.GoshujinClass();
        var crystals = this.crystals.GetCrystals(false);
        foreach (var x in crystals)
        {// Crystals
            goshujin.Add(new(x));
        }

        goshujin.Add(new(this.StorageControl)); // StorageControl

        // First, persist Crystals and StorageControl.
        this.StorageControl.BeginStoring();
        var concurrentUnload = Math.Clamp(this.Options.MaxConcurrentUnloads, 1, crystals.Length + 1);
        var releaseTasks = new Task[concurrentUnload];
        for (var i = 0; i < concurrentUnload; i++)
        {
            releaseTasks[i] = StoreTaskExtension.StoreTask(this, goshujin, storeMode, cancellationToken);
        }

        try
        {
            ExceptionDispatchInfo? exception = default;
            try
            {
                await Task.WhenAll(releaseTasks).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {// The moved objects are saved even if other data could not be saved.
                exception = ExceptionDispatchInfo.Capture(ex);
            }

            var movedObjects = this.StorageControl.EndStoring();
            if (movedObjects.Count > 0)
            {// The data was stored in the crystals, and may have been moved after the other storage objects were saved.
                await (storeMode == StoreMode.StoreOnly
                    ? this.StorageControl.StoreObjects(movedObjects, cancellationToken)
                    : this.StorageControl.ReleaseObjects(storeMode, cancellationToken)).ConfigureAwait(false);
            }

            exception?.Throw();
        }
        catch
        {// The storage files that have already been written can only be found with the metadata, so it is saved even if the operation was canceled.
            this.StorageControl.EndStoring();
            if (storeMode != StoreMode.StoreOnly)
            {// The collections that have been closed must accept writers again.
                foreach (var x in crystals)
                {
                    x.CancelRelease();
                }
            }

            try
            {
                StoreContext.Current = default;
                await this.StoreMetadata(this.GetStorageArray(), concurrentUnload, StoreMode.StoreOnly, default).ConfigureAwait(false);
            }
            catch (Exception ex)
            {// The first failure is reported.
                this.Logger.GetWriter(LogLevel.Error)?.Write($"Failed to save the metadata: {ex.Message}");
            }

            throw;
        }

        // The marker of a clean shutdown is omitted if a crystal has not been saved, or could not be loaded.
        var hasUnsavedChanges = terminate && (!this.unloadedFiles.IsEmpty || Array.Exists(this.crystals.GetCrystals(true), x => !x.IsMetadata && x.HasUnsavedChanges()));

        // Since storages are modified in the preceding step, persist storages here.
        var storages = this.GetStorageArray();
        await this.StoreMetadata(storages, concurrentUnload, storeMode, cancellationToken).ConfigureAwait(false);

        if (this.IsPrepared)
        {// Otherwise, the supplement may not have been loaded.
            // The marker of a clean shutdown is omitted if some changes exist only in the journal (e.g. a crystal or the storage file could not be read), so that they are restored at the next startup.
            var isClean = (this.preparationCompleted || !this.RequiresReplay) && !this.HasIncompleteReplay && !hasUnsavedChanges &&
                !Array.Exists(storages, x => x.StorageMap.UnsavedPosition != 0);
            await this.journalLimiter.StoreSupplement(terminate && isClean, cancellationToken).ConfigureAwait(false);
        }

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
                this.isTerminated = true;
            }
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Saves the metadata of the storages, and the journal.
    /// </summary>
    private async Task StoreMetadata(IStorage[] storages, int numberOfTasks, StoreMode storeMode, CancellationToken cancellationToken)
    {
        var goshujin = new ReleaseTask.GoshujinClass();
        foreach (var x in storages)
        {
            goshujin.Add(new(x));
        }

        var tasks = new Task[Math.Min(storages.Length, numberOfTasks)];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = StoreTaskExtension.StoreTask(this, goshujin, storeMode, cancellationToken);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            if (this.Journal is { } journal)
            {// Journal (it is saved even if the metadata could not be saved)
                var result = await journal.StoreData(StoreMode.StoreOnly, cancellationToken).ConfigureAwait(false);
                if (result.IsFailure())
                {
                    throw new IOException($"Failed to store the journal: {result}.");
                }
            }
        }
    }

    #endregion

    private async Task<CrystalResult> LoadAllCrystalsCore(bool useQuery)
    {
        var crystals = this.crystals.GetCrystals(true);
        foreach (var x in crystals)
        {
            var result = await x.PrepareAndLoad(useQuery).ConfigureAwait(false);
            if (result.IsFailure() && result != CrystalResult.Deleted)
            {
                return result;
            }
        }

        return CrystalResult.Success;
    }

    /// <summary>
    /// Converts the different texts of a storage directory to the same configuration: two storages in one directory would overwrite the metadata of each other.
    /// </summary>
    /// <param name="configuration">The directory, which is not global.</param>
    /// <returns>The configuration to be compared. It is not used to access files.</returns>
    private DirectoryConfiguration NormalizeDirectory(DirectoryConfiguration configuration)
    {
        var path = configuration.Path;
        if (configuration is LocalDirectoryConfiguration)
        {// LocalFiler compares the paths in the same way.
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetRootedFile(this, path)));
            if (OperatingSystem.IsWindows())
            {
                path = path.ToUpperInvariant();
            }
        }
        else if (path.Length > 0 && !path.EndsWith(StorageHelper.Slash))
        {// SimpleStorage adds the slash.
            path += StorageHelper.Slash;
        }

        return configuration with { Path = path, };
    }

    private IStorage[] GetStorageArray()
    {
        using (this.lockObject.EnterScope())
        {
            return this.storages;
        }
    }

    /// <summary>
    /// Applies a part of the journal to the crystals that were loaded at the same time. If a file cannot be read, the replay is interrupted, and continued later.
    /// </summary>
    private sealed class JournalReplay(Dictionary<uint, ReplayTarget> targets, ulong startPosition, ulong endPosition)
    {
        public Dictionary<uint, ReplayTarget> Targets { get; } = targets;

        public ulong StartPosition { get; set; } = startPosition;

        public ulong EndPosition { get; } = endPosition;

        /// <summary>
        /// Gets or sets the position of the next record.
        /// </summary>
        public ulong Position { get; set; } = startPosition;

        public bool HasLostRecords { get; set; }

        public bool Contains(ICrystalInternal crystal)
        {
            foreach (var x in this.Targets.Values)
            {
                if (x.Crystal == crystal)
                {
                    return true;
                }
            }

            return false;
        }

        public void Interrupt(CrystalResult result)
        {
            foreach (var x in this.Targets.Values)
            {
                x.Crystal.ReplayResult = result;
            }
        }

        public void Remove(uint plane)
        {
            if (this.Targets.Remove(plane, out var target))
            {
                target.Crystal.ReplayResult = CrystalResult.Aborted;
            }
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

        /// <summary>
        /// Gets a value indicating whether some changes cannot be applied to the data, because they have been lost, or depend on lost ones.
        /// </summary>
        public bool HasLostRecords { get; private set; }

        /// <summary>
        /// Gets the position of the change that was too large for the journal, so that the later ones have not been applied, or 0 if there is none.
        /// </summary>
        public ulong GapPosition => this.gapPosition;

        private readonly IStructuralObject data;
        private readonly StorageMap? storageMap;
        private ulong leadingPosition;
        private ulong gapPosition;
        private bool isStopped;

        #endregion

        /// <summary>
        /// Excludes the records before the obsolete position, since their changes are included in the saved data. Their files may have been deleted because of the capacity of the journal.<br/>
        /// Changes that were not applied before a clean shutdown, because the crystal had not been loaded, are also excluded: new changes are based on the data without them.
        /// </summary>
        /// <param name="firstPosition">The position of the first record in the journal.</param>
        /// <param name="obsoletePosition">The position before which all changes are included in the latest snapshots and storage files.</param>
        public void SkipObsoleteRecords(ulong firstPosition, ulong obsoletePosition)
        {
            if (obsoletePosition.CircularCompareTo(firstPosition) < 0 || this.StartingPosition.CircularCompareTo(obsoletePosition) >= 0)
            {// Some of the necessary records have been lost, or no record is obsolete.
                return;
            }

            if (this.leadingPosition.CircularCompareTo(obsoletePosition) < 0)
            {
                if (this.Crystal.IsOutdated)
                {// The changes are included only in the lost snapshot.
                    return;
                }

                this.leadingPosition = obsoletePosition;
            }
            else if (this.StartingPosition.CircularCompareTo(firstPosition) >= 0 && this.Crystal.Waypoint.JournalPosition.CircularCompareTo(obsoletePosition) > 0)
            {// The map was saved while a storage object referred to an older file, because the later one had been lost. This file requires the earlier records.
                return;
            }

            // The changes of storage objects are included in the storage files, even if the map is older.
            this.StartingPosition = obsoletePosition;
        }

        public bool TryStartFrom(ulong position)
        {
            if (this.storageMap is null && this.data is not SimpleStorageData)
            {
                return false;
            }

            // The locations of the storage files must reflect as many saved files as possible.
            this.StartingPosition = position;
            this.HasLostRecords = true;
            this.storageMap?.SkipLostRecords(position);
            return true;
        }

        /// <summary>
        /// Excludes the changes that may depend on lost records.
        /// </summary>
        /// <param name="position">The position after the lost records.</param>
        /// <returns><see langword="true"/> if this crystal requires them.</returns>
        public bool SkipLostRecords(ulong position)
        {
            if (this.isStopped || this.StartingPosition.CircularCompareTo(position) >= 0)
            {
                return false;
            }

            this.HasLostRecords = true;
            this.isStopped = !this.TryStartFrom(position);
            return true;
        }

        public bool ProcessJournalRecord(ref TinyhandReader reader, ulong recordPosition)
        {
            if (this.isStopped || recordPosition.CircularCompareTo(this.StartingPosition) < 0)
            {// Not applicable, or already reflected in the snapshot
                return true;
            }

            bool result;
            if (this.storageMap is null)
            {
                if (JournalGap.Skip(ref reader, recordPosition, ref this.gapPosition))
                {// The data lacks an earlier change.
                    return true;
                }

                result = this.data.ProcessJournalRecord(ref reader);
            }
            else
            {
                var includeMap = recordPosition.CircularCompareTo(this.leadingPosition) >= 0;
                result = this.storageMap.ProcessJournalRecord(ref reader, recordPosition, includeMap);
            }

            if (result)
            {
                this.IsRestored = true;
            }

            return result;
        }

        public Task<bool> Complete()
            => this.storageMap is null ? Task.FromResult(true) : this.storageMap.CompleteReplay(this.HasLostRecords);

        /// <summary>
        /// Requests the background task to save the data, so that the records before a position are not necessary any more.
        /// </summary>
        /// <param name="journalPosition">The journal position.</param>
        public void RequestSave(ulong journalPosition)
        {
            if (this.storageMap is not null)
            {// The storage objects are saved before the map.
                List<StorageObject>? unloadedObjects = default;
                this.storageMap.StorageControl.RequestSave(this.storageMap, journalPosition, ref unloadedObjects);
            }

            this.Crystal.RequestSave(true);
        }
    }
}
