// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;

namespace CrashTest;

/// <summary>
/// The settings of the library, and of the operations that a session executes.
/// </summary>
public sealed record Configuration
{
    /// <summary>
    /// Gets the combinations that are tested by default.
    /// </summary>
    public static IReadOnlyList<Configuration> Defaults { get; } =
    [
        new(),
        new() { Histories = 3, StorageHistories = 2, HasLowMemory = true, SwapsFormats = true, },
        new() { IsLimited = true, HasLowMemory = true, Threads = 4, },
        new() { IsLimited = true, Histories = 2, StorageHistories = 3, SaveDelay = 0, SwapsFormats = true, },
        new() { HasBackup = true, StorageHistories = 2, },
        new() { IsLimited = true, HasBackup = true, Histories = 3, HasLowMemory = true, SwapsFormats = true, },
        new() { HasJournal = false, },
        new() { HasJournal = false, HasBackup = true, Histories = 2, StorageHistories = 2, SaveDelay = 0, HasLowMemory = true, SwapsFormats = true, },
        new() { SaveDelay = 60, HasLargeChanges = false, }, // Large changes are saved immediately, and the journal with them. Without them, the interval of the journal is verified.
        new() { SaveDelay = 0, HasLowMemory = true, Threads = 6, },
        new() { IsLimited = true, Histories = 3, SaveDelay = 60, HasLowMemory = true, },
        new() { HasJournal = false, Histories = 3, SaveDelay = 0, HasLowMemory = true, },
        new() { IsLimited = true, HasBackup = true, SaveDelay = 0, },
        new() { HasBackup = true, Histories = 2, SaveDelay = 60, HasLowMemory = true, SwapsFormats = true, },
    ];

    /// <summary>
    /// Gets a value indicating whether there is a journal.
    /// </summary>
    public bool HasJournal { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether journal files are small, and are deleted as soon as possible.
    /// </summary>
    public bool IsLimited { get; init; }

    /// <summary>
    /// Gets a value indicating whether everything has a backup.
    /// </summary>
    public bool HasBackup { get; init; }

    /// <summary>
    /// Gets the number of snapshots of each crystal.
    /// </summary>
    public int Histories { get; init; } = 1;

    /// <summary>
    /// Gets the number of files of each storage point.
    /// </summary>
    public int StorageHistories { get; init; } = 1;

    /// <summary>
    /// Gets the delay of the automatic saves in seconds.
    /// </summary>
    public int SaveDelay { get; init; } = 1;

    /// <summary>
    /// Gets a value indicating whether storage points are released from memory all the time.
    /// </summary>
    public bool HasLowMemory { get; init; }

    /// <summary>
    /// Gets a value indicating whether the crystals that use the text format by default use the binary format, and vice versa.
    /// </summary>
    public bool SwapsFormats { get; init; }

    /// <summary>
    /// Gets the number of threads that change data.
    /// </summary>
    public int Threads { get; init; } = 3;

    /// <summary>
    /// Gets a value indicating whether some changes are too large for the journal.
    /// </summary>
    public bool HasLargeChanges { get; init; } = true;

    /// <summary>
    /// Converts the text of <see cref="ToString"/> to a configuration.
    /// </summary>
    /// <param name="text">The settings that differ from the default.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="FormatException">The text is invalid.</exception>
    public static Configuration Parse(string text)
    {
        var configuration = new Configuration();
        foreach (var x in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = x.IndexOf('=');
            if (index < 0 || !int.TryParse(x.AsSpan(index + 1), out var value) || value < 0)
            {
                throw new FormatException($"Invalid setting: {x}");
            }

            configuration = x[..index] switch
            {
                "journal" => configuration with { HasJournal = value != 0, },
                "limited" => configuration with { IsLimited = value != 0, },
                "backup" => configuration with { HasBackup = value != 0, },
                "histories" => configuration with { Histories = Math.Max(value, 1), },
                "storage-histories" => configuration with { StorageHistories = Math.Max(value, 1), },
                "delay" => configuration with { SaveDelay = value, },
                "low-memory" => configuration with { HasLowMemory = value != 0, },
                "swap-formats" => configuration with { SwapsFormats = value != 0, },
                "threads" => configuration with { Threads = Math.Max(value, 1), },
                "large" => configuration with { HasLargeChanges = value != 0, },
                _ => throw new FormatException($"Unknown setting: {x}"),
            };
        }

        return configuration;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        var original = new Configuration();
        List<string> settings = new();
        Add("journal", this.HasJournal ? 1 : 0, 1);
        Add("limited", this.IsLimited ? 1 : 0, 0);
        Add("backup", this.HasBackup ? 1 : 0, 0);
        Add("histories", this.Histories, original.Histories);
        Add("storage-histories", this.StorageHistories, original.StorageHistories);
        Add("delay", this.SaveDelay, original.SaveDelay);
        Add("low-memory", this.HasLowMemory ? 1 : 0, 0);
        Add("swap-formats", this.SwapsFormats ? 1 : 0, 0);
        Add("threads", this.Threads, original.Threads);
        Add("large", this.HasLargeChanges ? 1 : 0, 1);
        return string.Join(',', settings);

        void Add(string name, int value, int defaultValue)
        {
            if (value != defaultValue)
            {
                settings.Add($"{name}={value}");
            }
        }
    }
}

/// <summary>
/// The settings of the journal, with a capacity that is less than the minimum of the public settings if the journal is limited.
/// </summary>
public record JournalSettings : SimpleJournalConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="JournalSettings"/> class.
    /// </summary>
    /// <param name="configuration">The configuration.</param>
    public JournalSettings(Configuration configuration)
        : base(new LocalDirectoryConfiguration("journal"))
    {
        if (configuration.IsLimited)
        {
            this.JournalCapacityInMBs = 0;
            this.CompleteBookLength = 65_536;
        }
    }
}
