// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The base class of the journal configurations: <see cref="SimpleJournalConfiguration"/>, and <see cref="EmptyJournalConfiguration"/> for no journal.
/// </summary>
/// <remarks>Set the journal with <see cref="ICrystalConfigurationContext.SetJournal(JournalConfiguration)"/>.</remarks>
[TinyhandUnion("EmptyJournal", typeof(EmptyJournalConfiguration))]
[TinyhandUnion("SimpleJournal", typeof(SimpleJournalConfiguration))]
public abstract partial record JournalConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="JournalConfiguration"/> class.
    /// </summary>
    public JournalConfiguration()
    {
    }
}
