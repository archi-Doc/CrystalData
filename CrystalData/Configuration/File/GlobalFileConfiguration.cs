// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a file in <see cref="CrystalOptions.GlobalDirectory"/>.
/// </summary>
/// <remarks>Use it to change the location of all files with one option, for example from a local directory to Amazon S3.</remarks>
[TinyhandObject]
public partial record GlobalFileConfiguration : FileConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalFileConfiguration"/> class with an empty path. A crystal then uses the name of its data type as the file name.
    /// </summary>
    public GlobalFileConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalFileConfiguration"/> class.
    /// </summary>
    /// <param name="file">The path of the file, relative to <see cref="CrystalOptions.GlobalDirectory"/>.</param>
    public GlobalFileConfiguration(string file)
        : base(file)
    {
    }

    /// <inheritdoc/>
    public override GlobalFileConfiguration AppendPath(string suffix)
        => new GlobalFileConfiguration(this.Path + suffix);

    /// <inheritdoc/>
    public override string ToString()
        => $"Global file: {this.Path}";
}
