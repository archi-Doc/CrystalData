// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a local directory.
/// </summary>
/// <remarks>A relative path is combined with <see cref="CrystalOptions.DataDirectory"/>.</remarks>
[TinyhandObject]
public partial record LocalDirectoryConfiguration : DirectoryConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LocalDirectoryConfiguration"/> class with an empty path, which means <see cref="CrystalOptions.DataDirectory"/>.
    /// </summary>
    public LocalDirectoryConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalDirectoryConfiguration"/> class.
    /// </summary>
    /// <param name="directory">The path of the directory, relative to <see cref="CrystalOptions.DataDirectory"/> or absolute.</param>
    public LocalDirectoryConfiguration(string directory)
        : base(directory)
    {
    }

    /// <inheritdoc/>
    public override LocalFileConfiguration CombineFile(string file)
        => new LocalFileConfiguration(System.IO.Path.Combine(this.Path, StorageHelper.GetPathWithoutRoot(file)));

    /// <inheritdoc/>
    public override LocalDirectoryConfiguration CombineDirectory(DirectoryConfiguration directory)
        => new LocalDirectoryConfiguration(System.IO.Path.Combine(this.Path, StorageHelper.GetPathWithoutRoot(directory.Path)));

    /// <inheritdoc/>
    public override string ToString()
        => $"Local directory: {this.Path}";
}
