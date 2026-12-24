// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies that there is no directory: nothing is saved or loaded.
/// </summary>
[TinyhandObject]
public partial record EmptyDirectoryConfiguration : DirectoryConfiguration
{
    /// <summary>
    /// Gets the shared instance with an empty path.
    /// </summary>
    public static readonly EmptyDirectoryConfiguration Default = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyDirectoryConfiguration"/> class. Use <see cref="Default"/> instead.
    /// </summary>
    public EmptyDirectoryConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyDirectoryConfiguration"/> class with a path that is not used.
    /// </summary>
    /// <param name="directory">The path. It has no effect.</param>
    public EmptyDirectoryConfiguration(string directory)
        : base(directory)
    {
    }

    /// <inheritdoc/>
    public override EmptyFileConfiguration CombineFile(string file)
        => new EmptyFileConfiguration(System.IO.Path.Combine(this.Path, StorageHelper.GetPathWithoutRoot(file)));

    /// <inheritdoc/>
    public override EmptyDirectoryConfiguration CombineDirectory(DirectoryConfiguration directory)
        => new EmptyDirectoryConfiguration(System.IO.Path.Combine(this.Path, StorageHelper.GetPathWithoutRoot(directory.Path)));

    /// <inheritdoc/>
    public override string ToString()
        => $"Empty directory";
}
