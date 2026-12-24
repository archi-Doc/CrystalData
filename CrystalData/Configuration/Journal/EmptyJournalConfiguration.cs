// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies that no journal is used. This is the default.
/// </summary>
[TinyhandObject]
public partial record EmptyJournalConfiguration : JournalConfiguration
{
    /// <summary>
    /// Gets the shared instance.
    /// </summary>
    public static readonly EmptyJournalConfiguration Default = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyJournalConfiguration"/> class. Use <see cref="Default"/> instead.
    /// </summary>
    public EmptyJournalConfiguration()
        : base()
    {
    }
}
