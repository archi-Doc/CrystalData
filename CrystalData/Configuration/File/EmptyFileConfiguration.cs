// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies that there is no file: data is not saved, and nothing is loaded.
/// </summary>
[TinyhandObject]
public partial record EmptyFileConfiguration : FileConfiguration
{
    /// <summary>
    /// Gets the shared instance with an empty path.
    /// </summary>
    public static readonly EmptyFileConfiguration Default = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyFileConfiguration"/> class. Use <see cref="Default"/> instead.
    /// </summary>
    public EmptyFileConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyFileConfiguration"/> class with a path that is not used.
    /// </summary>
    /// <param name="file">The path. It has no effect.</param>
    public EmptyFileConfiguration(string file)
        : base(file)
    {
    }

    /// <inheritdoc/>
    public override EmptyFileConfiguration AppendPath(string suffix)
        => new EmptyFileConfiguration(this.Path + suffix);

    /// <inheritdoc/>
    public override string ToString()
        => $"Empty file";
}
