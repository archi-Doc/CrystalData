// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The base class of the configurations that specify a file.
/// </summary>
/// <remarks>
/// <see cref="LocalFileConfiguration"/>: a local file.<br/>
/// <see cref="GlobalFileConfiguration"/>: a file in <see cref="CrystalOptions.GlobalDirectory"/>.<br/>
/// <see cref="S3FileConfiguration"/>: an object in Amazon S3.<br/>
/// <see cref="EmptyFileConfiguration"/>: no file.
/// </remarks>
[TinyhandUnion("EmptyFile", typeof(EmptyFileConfiguration))]
[TinyhandUnion("LocalFile", typeof(LocalFileConfiguration))]
[TinyhandUnion("S3File", typeof(S3FileConfiguration))]
[TinyhandUnion("GlobalFile", typeof(GlobalFileConfiguration))]
public abstract partial record FileConfiguration : PathConfiguration, IEquatable<FileConfiguration>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FileConfiguration"/> class with an empty path.
    /// </summary>
    public FileConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileConfiguration"/> class.
    /// </summary>
    /// <param name="file">The path of the file.</param>
    public FileConfiguration(string file)
        : base(file)
    {
    }

    /// <summary>
    /// Gets the directory part of the path, or an empty string if there is none.
    /// </summary>
    public string DirectoryName
    {
        get
        {
            try
            {
                return System.IO.Path.GetDirectoryName(this.Path) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// Gets the file name part of the path, or an empty string if the path ends with a separator.
    /// </summary>
    public string FileName
    {
        get
        {
            try
            {
                return System.IO.Path.GetFileName(this.Path) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <inheritdoc/>
    public override PathKind Kind => PathKind.File;

    /// <summary>
    /// Creates a configuration of the same type whose path is the current path followed by a text.
    /// </summary>
    /// <param name="suffix">The text to append, for example <c>.bak</c>. No separator is inserted.</param>
    /// <returns>The new configuration.</returns>
    public abstract FileConfiguration AppendPath(string suffix);

    /// <inheritdoc/>
    public override string ToString()
        => $"File: {this.Path}";
}
