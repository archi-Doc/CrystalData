// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Supplement;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Runs consecutive sessions on one data directory, and terminates them normally or abnormally.
/// </summary>
internal sealed class RecoveryScope : IAsyncDisposable
{
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-Recovery-").FullName;
    private readonly HashSet<string> copies = new();
    private CrystalControl? control;

    public bool HasJournal { get; init; } = true;

    public bool HasBackup { get; init; }

    public bool HasStorage { get; init; } = true;

    public int NumberOfHistoryFiles { get; set; } = 1;

    public int StorageHistoryFiles { get; init; } = 1;

    public SaveFormat SaveFormat { get; set; } = SaveFormat.Utf8;

    /// <summary>
    /// Gets or sets a value indicating whether the crystals are loaded at the start after a normal termination.
    /// </summary>
    public bool LoadCrystals { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the user decides how to recover the data.
    /// </summary>
    public bool UseQuery { get; set; }

    /// <summary>
    /// Gets the interval at which the journal is saved in the background (milliseconds).
    /// </summary>
    public int JournalSaveInterval { get; init; } = int.MaxValue;

    /// <summary>
    /// Gets or sets the capacity of the journal (megabytes), or <see langword="null"/> to use the default. Unlike the public settings, it can be less than the minimum.
    /// </summary>
    public int? JournalCapacity { get; set; }

    /// <summary>
    /// Gets the size of a complete journal file (bytes), or <see langword="null"/> to use the default.
    /// </summary>
    public int? JournalFileLength { get; init; }

    /// <summary>
    /// Gets or sets the action that is called before the data is loaded.
    /// </summary>
    public Action<CrystalControl>? Preparing { get; set; }

    /// <summary>
    /// Gets the control of the current session, even if the start has failed.
    /// </summary>
    public CrystalControl Control => this.control!;

    /// <summary>
    /// Gets a value indicating whether there is a session that has not been terminated.
    /// </summary>
    public bool HasStarted => this.control is not null;

    public CrystalOptions Options { get; init; } = new();

    public IServiceProvider ServiceProvider { get; private set; } = default!;

    public string RootDirectory => this.directory;

    public string DataDirectory => Path.Combine(this.directory, "data");

    public string JournalDirectory => Path.Combine(this.directory, "journal");

    public string StorageDirectory => Path.Combine(this.directory, "storage");

    public string BackupDirectory => Path.Combine(this.directory, "backup");

    public string JournalBackupDirectory => Path.Combine(this.BackupDirectory, "journal");

    public CrystalConfiguration GetConfiguration<TData>(string? name = null)
    {
        name ??= typeof(TData).Name;
        StorageConfiguration storageConfiguration = EmptyStorageConfiguration.Default;
        if (this.HasStorage)
        {
            storageConfiguration = new SimpleStorageConfiguration(
                new LocalDirectoryConfiguration(this.StorageDirectory),
                this.HasBackup ? new LocalDirectoryConfiguration(Path.Combine(this.BackupDirectory, "storage")) : null)
            {
                NumberOfHistoryFiles = this.StorageHistoryFiles,
            };
        }

        return new(new LocalFileConfiguration(Path.Combine(this.DataDirectory, $"{name}.tinyhand")))
        {
            SaveFormat = this.SaveFormat,
            NumberOfHistoryFiles = this.NumberOfHistoryFiles,
            BackupFileConfiguration = this.HasBackup ? new LocalFileConfiguration(Path.Combine(this.BackupDirectory, $"{name}.tinyhand")) : null,
            StorageConfiguration = storageConfiguration,
        };
    }

    public async Task<CrystalControl> Start(Action<Registration> register)
    {
        Assert.Equal(CrystalResult.Success, await this.TryStart(register));
        return this.control!;
    }

    public async Task<CrystalResult> TryStart(Action<Registration> register)
    {
        var product = new CrystalUnit.Builder().ConfigureCrystal(context =>
        {
            context.SetCrystalOptions(this.Options with { DataDirectory = this.directory, });
            if (this.HasJournal)
            {
                context.SetJournal(new TestJournalConfiguration(this)
                {
                    BackupDirectoryConfiguration = this.HasBackup ? new LocalDirectoryConfiguration(this.JournalBackupDirectory) : null,
                });
            }

            register(new(context, this));
        }).Build();
        this.ServiceProvider = product.Context.ServiceProvider;
        this.control = this.ServiceProvider.GetRequiredService<CrystalControl>();
        this.Preparing?.Invoke(this.control);
        return await this.control.PrepareAndLoad(this.UseQuery, this.LoadCrystals);
    }

    /// <summary>
    /// Terminates the session normally.
    /// </summary>
    /// <param name="isClean">Whether all changes are saved, so that the next session starts without replaying the journal.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task Stop(bool isClean = true)
    {
        await this.control!.StoreAndRip(TestContext.Current.CancellationToken);
        this.control = null;
        if (this.Options.SupplementFile is null)
        {
            Assert.Equal(isClean, File.Exists(Path.Combine(this.directory, CrystalSupplement.DefaultSupplementFileName + CrystalSupplement.RipSuffix)));
        }
    }

    /// <summary>
    /// Terminates the session without saving the data.
    /// </summary>
    /// <param name="storeJournal">Whether the journal is saved before the termination.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task Crash(bool storeJournal = true)
    {
        // The directory cannot be copied at once, so the data must not be saved in the background in the meantime.
        var core = (ExecutionCore)typeof(CrystalControl).GetField("crystalControlCore", PrivateFlags)!.GetValue(this.control)!;
        core.RequestTermination();
        Assert.True(await core.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));

        if (storeJournal)
        {
            await this.control!.StoreJournal();
        }

        // The files are restored after the termination, since the journal is saved while it is being terminated.
        await this.WaitForFiler();
        var copy = this.directory + "-copy";
        CopyDirectory(this.directory, copy);
        Assert.True(await this.control!.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        this.control = null;
        Directory.Delete(this.directory, true);
        Directory.Move(copy, this.directory);
    }

    /// <summary>
    /// Copies the files of the current session.
    /// </summary>
    /// <param name="name">The name of the copy.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task CopyTo(string name)
    {
        await this.WaitForFiler();
        CopyDirectory(this.directory, this.GetCopy(name));
    }

    /// <summary>
    /// Replaces the files with a copy after the session has been terminated.
    /// </summary>
    /// <param name="name">The name of the copy.</param>
    public void RestoreFrom(string name)
    {
        Assert.Null(this.control);
        Directory.Delete(this.directory, true);
        Directory.Move(this.GetCopy(name), this.directory);
    }

    /// <summary>
    /// Limits the size of the journal immediately, as the background task does every second.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task LimitJournal()
    {
        var limiter = typeof(CrystalControl).GetField("journalLimiter", PrivateFlags)!.GetValue(this.control)!;
        for (var i = 0; i < 4; i++)
        {// After an unclean shutdown, each call reads a part of the journal.
            limiter.GetType().GetField("nextTime", PrivateFlags)!.SetValue(limiter, 0);
            await (Task)limiter.GetType().GetMethod("Process")!.Invoke(limiter, null)!;
        }
    }

    /// <summary>
    /// Changes the write time of all files, as if the previous session had ended long ago.
    /// </summary>
    public void AgeFiles()
    {
        var time = DateTime.UtcNow - TimeSpan.FromDays(100);
        foreach (var x in Directory.GetFiles(this.directory, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(x, time);
        }
    }

    /// <summary>
    /// Deletes the files left by the previous session immediately, as the background task does step by step.
    /// </summary>
    /// <param name="duration">The maximum duration of a step, or <see langword="null"/> for no limit. In this case, the method also waits for the deletions, so other files must not be written all the time.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task CleanStorages(TimeSpan? duration = null)
    {
        var method = typeof(CrystalControl).GetMethod("CleanStorages", PrivateFlags)!;
        for (var i = 0; i < 3; i++)
        {// The background task may process a storage at the same time.
            while (this.IsCleaning())
            {
                await (Task)method.Invoke(this.control, [duration ?? TimeSpan.MaxValue])!;
                i = 0;
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        if (duration is null)
        {
            await this.WaitForFiler();
        }
    }

    /// <summary>
    /// Gets the total size of the journal files.
    /// </summary>
    /// <param name="directory">The directory of the journal.</param>
    /// <returns>The size in bytes.</returns>
    public long GetJournalSize(string? directory = null)
        => new DirectoryInfo(directory ?? this.JournalDirectory).EnumerateFiles().Sum(x => x.Length);

    /// <summary>
    /// Waits for the queued file operations (e.g. deletions).
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public Task WaitForFiler()
        => this.control!.ResolveFiler(new LocalDirectoryConfiguration(this.directory)).RawFiler.FlushAsync(false);

    /// <summary>
    /// Gets the files that contain the data of storage points.
    /// </summary>
    /// <param name="directory">The storage directory.</param>
    /// <returns>The file paths.</returns>
    public string[] GetStorageFiles(string? directory = null)
        => Directory.GetDirectories(directory ?? this.StorageDirectory).SelectMany(Directory.GetFiles).ToArray();

    /// <summary>
    /// Gets the snapshots of the specified data, ordered by position.
    /// </summary>
    /// <param name="directory">The directory that contains the snapshots.</param>
    /// <param name="name">The file name without waypoint and extension.</param>
    /// <returns>The file paths.</returns>
    public string[] GetSnapshots(string directory, string name)
        => Directory.GetFiles(directory, $"{name}.*").Order(StringComparer.Ordinal).ToArray();

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (this.control is not null)
            {
                await this.control.StoreAndRip(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            TestHelper.TryDeleteDirectory(this.directory);
            foreach (var x in this.copies)
            {
                TestHelper.TryDeleteDirectory(x);
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var x in Directory.GetFiles(source))
        {
            File.Copy(x, Path.Combine(destination, Path.GetFileName(x)));
        }

        foreach (var x in Directory.GetDirectories(source))
        {
            CopyDirectory(x, Path.Combine(destination, Path.GetFileName(x)));
        }
    }

    private bool IsCleaning()
    {
        var queue = (System.Collections.ICollection)typeof(CrystalControl).GetField("storagesToClean", PrivateFlags)!.GetValue(this.control)!;
        var storages = (System.Collections.IDictionary)typeof(CrystalControl).GetField("configurationToStorage", PrivateFlags)!.GetValue(this.control)!;
        return queue.Count > 0 || storages.Values.Cast<object>().Any(x => x.GetType().GetField("cleaner", PrivateFlags)!.GetValue(x) is not null);
    }

    private string GetCopy(string name)
    {
        var copy = $"{this.directory}-{name}";
        this.copies.Add(copy);
        return copy;
    }

    private sealed record TestJournalConfiguration : SimpleJournalConfiguration
    {
        public TestJournalConfiguration(RecoveryScope scope)
            : base(new LocalDirectoryConfiguration(scope.JournalDirectory), saveIntervalInMilliseconds: scope.JournalSaveInterval)
        {
            this.JournalCapacityInMBs = scope.JournalCapacity ?? this.JournalCapacityInMBs;
            this.CompleteBookLength = scope.JournalFileLength ?? this.CompleteBookLength;
        }
    }

    internal sealed class Registration(ICrystalConfigurationContext context, RecoveryScope scope)
    {
        public ICrystalConfigurationContext Context => context;

        public void Add<TData>()
            where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
            => context.AddCrystal<TData>(scope.GetConfiguration<TData>());
    }
}
