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
/// The main service of CrystalData. It loads, saves, and shuts down all crystals.
/// </summary>
/// <remarks>
/// Get the instance from the DI container, and use it in this order:<br/>
/// 1. Call <see cref="PrepareAndLoad(bool, bool)"/> once, before any data is accessed, and check the result.<br/>
/// 2. Use the data. It is saved in the background. <see cref="Store(CancellationToken)"/> saves everything now.<br/>
/// 3. Stop all changes, and call <see cref="StoreAndRip(CancellationToken)"/> at the end.<br/>
/// Use one instance for the whole application. Two instances or two processes must not use the same files.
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
    private const int MaximumRangeLength = 1024 * 1024 * 4; // The journal is read by book if the range is longer than this.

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
    private ulong indexedPosition; // Lock:replayLock The records from this position to the end of the replay are included in unclaimedRecords.
    private ulong replayEndPosition; // Lock:replayLock (write) The journal position when the replay started, or 0.

    private ThreadSafeTypeKeyHashtable<ICrystalInternal> typeToCrystal = new(); // Type to ICrystal
    private CrystalObjectBase.GoshujinClass crystals = new(); // Crystals

    private Lock lockObject = new();
    private bool preparationCompleted;
    private bool isTerminated; // Lock:storeLock
    private IFiler? localFiler;
    private Dictionary<string, IFiler> bucketToS3Filer = new();
    private Dictionary<StorageConfiguration, IStorage> configurationToStorage = new(StorageConfiguration.MainDirectoryComparer.Instance);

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
    /// <typeparam name="TData">The type that is named in log messages. It has no other effect.</typeparam>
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
    /// <typeparam name="TData">The type that is named in log messages. It has no other effect.</typeparam>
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
    /// This does not apply to journal files: if one cannot be read, an error is logged, and the changes in it are lost.
    /// After a success, further calls have no effect.
    /// </remarks>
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

            // Load all crystals
            try
            {
                result = await this.LoadAllCrystalsCore(useQuery).ConfigureAwait(false);
            }
            finally
            {// Read journal. This is necessary even if some crystals could not be loaded: otherwise, the changes of the others would be lost when they are saved.
                await this.ReadJournal().ConfigureAwait(false);
            }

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
    /// <param name="cancellationToken">A token to cancel the operation. Data that has already been saved stays saved. The wait for a locked storage point is not canceled.</param>
    /// <returns>A task that completes when everything has been written.</returns>
    /// <remarks>Data that has not changed is not written. Do not hold a lock or a <see cref="DataScope{TData}"/> of the data while you await this method, because it waits for them.</remarks>
    /// <exception cref="IOException">Some data could not be saved. The automatic saves try it again.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public Task Store(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.StoreOnly, cancellationToken);

    /// <summary>
    /// Saves everything, and removes the data from memory. It is loaded again at the next access.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation. Data that has already been saved stays saved.</param>
    /// <returns>A task that completes when everything has been written.</returns>
    /// <remarks>
    /// Do not use references to the old data afterwards, because their changes are not saved. Get the data again from <see cref="ICrystal{TData}.Data"/>.<br/>
    /// The method waits for locked storage points, and up to <see cref="CrystalOptions.TimeoutUntilForcedRelease"/> for the writers of <c>RepeatableRead</c> collections. Pinned storage points stay in memory.
    /// </remarks>
    /// <exception cref="IOException">Some data could not be saved.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public Task StoreAndRelease(CancellationToken cancellationToken = default)
        => this.Store(false, StoreMode.TryRelease, cancellationToken);

    /// <summary>
    /// Saves everything, marks the shutdown as clean, and stops the services. It must be the last operation on the data.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation. After a cancellation, the shutdown is not clean.</param>
    /// <returns>A task that completes when the shutdown is finished.</returns>
    /// <remarks>
    /// Stop all changes before you call this method. As soon as it starts, storage points in a storage can no longer be locked (<see cref="DataScopeResult.Shutdown"/>), and it waits until the existing scopes are disposed.<br/>
    /// After a clean shutdown, the next start does not need the journal. If this method is not called, the changes after the last saves are lost, or restored from the journal.<br/>
    /// Do not use the data, the crystals, or this control afterwards.
    /// </remarks>
    /// <exception cref="IOException">Some data could not be saved. Correct the cause, and call this method again.</exception>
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
    /// Creates a new crystal at each call. Use it to save several files of the same type.
    /// </summary>
    /// <typeparam name="TData">The data type: a class with <c>[TinyhandObject]</c>, or a <c>GoshujinClass</c>.</typeparam>
    /// <param name="configuration">The settings, or <see langword="null"/> to call <see cref="ICrystal.Configure(CrystalConfiguration)"/> later. Use a different file for each crystal.</param>
    /// <param name="isUnmanaged"><see langword="true"/> to exclude the crystal from <see cref="Store(CancellationToken)"/>, <see cref="StoreAndRelease(CancellationToken)"/>, <see cref="StoreAndRip(CancellationToken)"/>, and <see cref="DeleteAll"/>. The automatic saves still include it.</param>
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
            this.replayQueue.Enqueue((crystal, structuralObject));
        }
    }

    /// <summary>
    /// Restores the crystals loaded after <see cref="PrepareAndLoad(bool, bool)"/> started to replay the journal (e.g. crystals created dynamically).
    /// </summary>
    /// <returns>A task that completes when the loaded data is up-to-date.</returns>
    internal Task ReplayLoadedCrystals()
        => Volatile.Read(ref this.replayEndPosition) == 0 ? Task.CompletedTask : this.ReadJournal();

    /// <summary>
    /// Gets the journal position from which the records are applied to the latest storage file of a storage point.
    /// </summary>
    /// <param name="position">The journal position of the storage file.</param>
    /// <returns>The specified position, or a later one if the following records have been deleted because their changes are included in the file.</returns>
    internal ulong GetReplayPosition(ulong position)
        => this.Journal is SimpleJournal journal && journal.IsDeleted(position) ? this.CrystalSupplement.ObsoleteJournalPosition : position;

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
            var journalResult = await ReadRecords(journal, position, endPosition).ConfigureAwait(false);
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
    }

    private static Task<(ulong NextPosition, BytePool.RentedMemory Data)> ReadRecords(IJournal journal, ulong start, ulong end)
    {
        if (journal is SimpleJournal simpleJournal && end - start <= MaximumRangeLength)
        {
            return ReadRange(simpleJournal, start, end);
        }

        return journal.ReadJournalAsync(start); // Read by book
    }

    private static async Task<(ulong NextPosition, BytePool.RentedMemory Data)> ReadRange(SimpleJournal journal, ulong start, ulong end)
    {
        var length = (int)(end - start);
        var rentMemory = BytePool.Default.Rent(length).AsMemory(0, length);
        if (await journal.ReadJournalAsync(start, end, rentMemory.Memory).ConfigureAwait(false))
        {
            return (end, rentMemory);
        }

        rentMemory.Return();
        return default;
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
        var result = await ReadRange(journal, start, this.indexedPosition).ConfigureAwait(false);
        if (result.NextPosition == 0)
        {
            return false;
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
    /// Gets the position of the first record of the crystals that have not been loaded. The caller must hold <see cref="replayLock"/>.
    /// </summary>
    /// <param name="position">The upper limit.</param>
    /// <returns>The position of the first record, or the upper limit if there are no such records before it.</returns>
    private ulong GetUnclaimedPosition(ulong position)
    {
        foreach (var x in this.unclaimedRecords.Values)
        {
            position = Arc.BaseHelper.CircularMin(position, x.Start);
        }

        return position;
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
            var plane = x.Crystal.Waypoint.Plane;
            this.claimedPlanes.Add(plane);
            var target = new ReplayTarget(x.Crystal, x.Data);
            if (target.StartingPosition.CircularCompareTo(firstPosition) < 0)
            {// The records have been deleted because of the capacity, or lost.
                target.SkipObsoleteRecords(firstPosition, this.CrystalSupplement.ObsoleteJournalPosition);
            }

            if (target.StartingPosition.CircularCompareTo(this.replayEndPosition) >= 0)
            {// Up-to-date
                this.unclaimedRecords.Remove(plane);
                continue;
            }

            if (target.StartingPosition.CircularCompareTo(firstPosition) < 0)
            {// The records following the saved data were lost.
                this.Logger.GetWriter(LogLevel.Error)?.Write(CrystalDataHashed.Journal.Lost, x.Crystal.DataType.FullName ?? string.Empty);
                if (!target.TryStartFrom(firstPosition))
                {// Later changes are not applied to the data, since they depend on the lost ones. New changes require a snapshot that follows them.
                    x.Crystal.RequestSave(true);
                    this.unclaimedRecords.Remove(plane);
                    continue;
                }
            }

            targets ??= new();
            targets.TryAdd(plane, target);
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
                    else if (!this.claimedPlanes.Contains(plane))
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

        if (this.IsPrepared)
        {// Otherwise, the supplement may not have been loaded.
            // The marker of a clean shutdown is omitted if some changes exist only in the journal (e.g. a crystal or the storage file could not be read), so that they are restored at the next startup.
            var isClean = (this.preparationCompleted || !this.RequiresReplay) &&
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
        private ulong leadingPosition;
        private bool isMetadataOnly;

        #endregion

        /// <summary>
        /// Excludes the records that have been deleted because of the capacity of the journal, since their changes are included in the saved data.
        /// </summary>
        /// <param name="firstPosition">The position of the first record in the journal.</param>
        /// <param name="obsoletePosition">The position before which all changes are included in the latest snapshots and storage files.</param>
        public void SkipObsoleteRecords(ulong firstPosition, ulong obsoletePosition)
        {
            if (obsoletePosition.CircularCompareTo(firstPosition) < 0)
            {// Some of the necessary records have been lost.
                return;
            }

            if (this.leadingPosition.CircularCompareTo(firstPosition) < 0)
            {
                if (this.Crystal.IsOutdated)
                {// The changes are included only in the lost snapshot.
                    return;
                }

                this.leadingPosition = obsoletePosition;
            }

            // The changes of storage objects are included in the storage files, even if the map is older.
            this.StartingPosition = Arc.BaseHelper.CircularMin(this.leadingPosition, obsoletePosition);
        }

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
