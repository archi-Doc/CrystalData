// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.IO;

namespace CrystalData;

/// <summary>
/// The base class of the configurations that specify a directory.
/// </summary>
/// <remarks>
/// <see cref="LocalDirectoryConfiguration"/>: a local directory.<br/>
/// <see cref="GlobalDirectoryConfiguration"/>: a directory in <see cref="CrystalOptions.GlobalDirectory"/>.<br/>
/// <see cref="S3DirectoryConfiguration"/>: a prefix in Amazon S3.<br/>
/// <see cref="EmptyDirectoryConfiguration"/>: no directory.
/// </remarks>
[TinyhandUnion("EmptyDirectory", typeof(EmptyDirectoryConfiguration))]
[TinyhandUnion("LocalDirectory", typeof(LocalDirectoryConfiguration))]
[TinyhandUnion("S3Directory", typeof(S3DirectoryConfiguration))]
[TinyhandUnion("GlobalDirectory", typeof(GlobalDirectoryConfiguration))]
public abstract partial record DirectoryConfiguration : PathConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DirectoryConfiguration"/> class with an empty path.
    /// </summary>
    public DirectoryConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DirectoryConfiguration"/> class.
    /// </summary>
    /// <param name="directory">The path of the directory. A separator is added at the end if it is missing and the path is not empty.</param>
    public DirectoryConfiguration(string directory)
        : base(directory.Length == 0 || StorageHelper.EndsWithSlashOrBackslash(directory) ? directory : directory + StorageHelper.Slash)
    {// An empty directory stays relative ("/" would be the root directory).
    }

    /// <inheritdoc/>
    public override PathKind Kind => PathKind.Directory;

    /// <summary>
    /// Creates the configuration of a file in this directory.
    /// </summary>
    /// <param name="file">The relative path of the file. The root of an absolute path is removed.</param>
    /// <returns>The file configuration for the same location, for example <see cref="S3FileConfiguration"/> for <see cref="S3DirectoryConfiguration"/>.</returns>
    public abstract FileConfiguration CombineFile(string file);

    /// <summary>
    /// Creates the configuration of a directory in this directory.
    /// </summary>
    /// <param name="directory">The configuration whose path is combined. Its type is ignored, and the root of an absolute path is removed.</param>
    /// <returns>The combined configuration, which has the type of this configuration.</returns>
    public abstract DirectoryConfiguration CombineDirectory(DirectoryConfiguration directory);

    /// <inheritdoc/>
    public override string ToString()
        => $"Directory: {this.Path}";
}
