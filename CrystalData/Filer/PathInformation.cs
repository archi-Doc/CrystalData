// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Filer;

/// <summary>
/// A file or a directory in the result of <see cref="IFiler.ListAsync(string, TimeSpan)"/>.
/// </summary>
public readonly struct PathInformation
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PathInformation"/> struct for a file.
    /// </summary>
    /// <param name="file">The path of the file.</param>
    /// <param name="length">The size of the file in bytes.</param>
    /// <param name="lastWriteTime">The time (UTC) when the file was written, or the default value if it is unknown.</param>
    public PathInformation(string file, long length, DateTime lastWriteTime = default)
    {// File
        this.Path = file;
        this.Length = length;
        this.LastWriteTime = lastWriteTime;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PathInformation"/> struct for a directory.
    /// </summary>
    /// <param name="directory">The path of the directory.</param>
    public PathInformation(string directory)
    {// Directory
        this.Path = directory;
        this.Length = -1;
    }

    /// <summary>
    /// The path: a full path for a local file or directory, or the key or prefix in Amazon S3.
    /// </summary>
    public readonly string Path;

    /// <summary>
    /// The size of the file in bytes, or -1 for a directory.
    /// </summary>
    public readonly long Length;

    /// <summary>
    /// The time (UTC) when the file was written, or the default value for a directory.
    /// </summary>
    public readonly DateTime LastWriteTime;

    /// <summary>
    /// Gets a value indicating whether this is a file.
    /// </summary>
    public bool IsFile => this.Length >= 0;

    /// <summary>
    /// Gets a value indicating whether this is a directory.
    /// </summary>
    public bool IsDirectory => this.Length < 0;

    /// <summary>
    /// Returns the path and the size as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"{this.Path} ({this.Length})";
}
