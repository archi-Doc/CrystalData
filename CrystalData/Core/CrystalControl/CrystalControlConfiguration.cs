// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Contains the registered crystals and the journal. It is created by <see cref="CrystalUnit.Builder"/>; use <see cref="ICrystalConfigurationContext"/> to register them.
/// </summary>
public record class CrystalControlConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalControlConfiguration"/> class without crystals and without a journal.
    /// </summary>
    public CrystalControlConfiguration()
    {
    }

    /// <summary>
    /// Gets the registered data types and their configurations.
    /// </summary>
    public Dictionary<Type, CrystalConfiguration> CrystalConfigurations { get; init; } = new();

    /// <summary>
    /// Gets the configuration of the journal. The default is <see cref="EmptyJournalConfiguration"/>: no journal.
    /// </summary>
    public JournalConfiguration JournalConfiguration { get; init; } = EmptyJournalConfiguration.Default;
}
