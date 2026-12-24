// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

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
    private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-Recovery-").FullName;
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
    /// Gets or sets the action that is called before the data is loaded.
    /// </summary>
    public Action<CrystalControl>? Preparing { get; set; }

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
                context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration(this.JournalDirectory), saveIntervalInMilliseconds: this.JournalSaveInterval)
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

    internal sealed class Registration(ICrystalConfigurationContext context, RecoveryScope scope)
    {
        public ICrystalConfigurationContext Context => context;

        public void Add<TData>()
            where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
            => context.AddCrystal<TData>(scope.GetConfiguration<TData>());
    }
}
