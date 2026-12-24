// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a directory in <see cref="CrystalOptions.GlobalDirectory"/>.
/// </summary>
/// <remarks>Use it to change the location of all files with one option, for example from a local directory to Amazon S3.</remarks>
[TinyhandObject]
public partial record GlobalDirectoryConfiguration : DirectoryConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalDirectoryConfiguration"/> class with an empty path, which means <see cref="CrystalOptions.GlobalDirectory"/>.
    /// </summary>
    public GlobalDirectoryConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalDirectoryConfiguration"/> class.
    /// </summary>
    /// <param name="directory">The path of the directory, relative to <see cref="CrystalOptions.GlobalDirectory"/>.</param>
    public GlobalDirectoryConfiguration(string directory)
        : base(directory)
    {
    }

    /// <inheritdoc/>
    public override GlobalFileConfiguration CombineFile(string file)
        => new GlobalFileConfiguration(StorageHelper.CombineWithSlash(this.Path, StorageHelper.GetPathWithoutRoot(file)));

    /// <inheritdoc/>
    public override GlobalDirectoryConfiguration CombineDirectory(DirectoryConfiguration directory)
        => new GlobalDirectoryConfiguration(StorageHelper.CombineWithSlash(this.Path, StorageHelper.GetPathWithoutRoot(directory.Path)));

    /// <inheritdoc/>
    public override string ToString()
        => $"Global directory: {this.Path}";
}
