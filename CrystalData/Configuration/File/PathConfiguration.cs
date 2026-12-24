// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The base class of all file and directory configurations.
/// </summary>
/// <remarks>
/// Use <see cref="LocalFileConfiguration"/>, <see cref="GlobalFileConfiguration"/>, or <see cref="S3FileConfiguration"/> for files, and
/// <see cref="LocalDirectoryConfiguration"/>, <see cref="GlobalDirectoryConfiguration"/>, or <see cref="S3DirectoryConfiguration"/> for directories.<br/>
/// Use '/' as the separator on all systems. Directories are created automatically.
/// </remarks>
[TinyhandUnion("EmptyFile", typeof(EmptyFileConfiguration))]
[TinyhandUnion("EmptyDirectory", typeof(EmptyDirectoryConfiguration))]
[TinyhandUnion("LocalFile", typeof(LocalFileConfiguration))]
[TinyhandUnion("LocalDirectory", typeof(LocalDirectoryConfiguration))]
[TinyhandUnion("S3File", typeof(S3FileConfiguration))]
[TinyhandUnion("S3Directory", typeof(S3DirectoryConfiguration))]
[TinyhandUnion("GlobalFile", typeof(GlobalFileConfiguration))]
[TinyhandUnion("GlobalDirectory", typeof(GlobalDirectoryConfiguration))]
public abstract partial record PathConfiguration
{
    /// <summary>
    /// Specifies whether a path is a file or a directory.
    /// </summary>
    public enum PathKind
    {
        /// <summary>
        /// The kind is not known.
        /// </summary>
        Unknown,

        /// <summary>
        /// The path is a file, see <see cref="FileConfiguration"/>.
        /// </summary>
        File,

        /// <summary>
        /// The path is a directory, see <see cref="DirectoryConfiguration"/>.
        /// </summary>
        Directory,
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PathConfiguration"/> class with an empty path.
    /// </summary>
    public PathConfiguration()
        : this(string.Empty)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PathConfiguration"/> class.
    /// </summary>
    /// <param name="path">The path.</param>
    public PathConfiguration(string path)
    {
        this.Path = path;
    }

    /// <summary>
    /// Gets a value indicating whether the path is a file or a directory.
    /// </summary>
    public virtual PathKind Kind => PathKind.Unknown;

    /// <summary>
    /// Gets the path as it was specified. Relative paths are not resolved here.
    /// </summary>
    [Key("Path")]
    public string Path { get; init; }

    /// <summary>
    /// Gets a value indicating whether the path has a root, such as <c>C:/Data</c> or <c>/data</c>.
    /// </summary>
    public bool IsPathRooted
        => System.IO.Path.IsPathRooted(this.Path);

    /// <summary>
    /// Returns the kind and the path as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"Path: {this.Path}";
}
