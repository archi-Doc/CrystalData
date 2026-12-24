// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies a local file.
/// </summary>
/// <remarks>A relative path is combined with <see cref="CrystalOptions.DataDirectory"/>.</remarks>
/// <example>
/// <code>
/// new LocalFileConfiguration("Data/App.th")    // In DataDirectory.
/// new LocalFileConfiguration("C:/Data/App.th") // An absolute path.
/// </code>
/// </example>
[TinyhandObject]
public partial record LocalFileConfiguration : FileConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LocalFileConfiguration"/> class with an empty path. A crystal then uses the name of its data type as the file name.
    /// </summary>
    public LocalFileConfiguration()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalFileConfiguration"/> class.
    /// </summary>
    /// <param name="file">The path of the file, relative to <see cref="CrystalOptions.DataDirectory"/> or absolute.</param>
    public LocalFileConfiguration(string file)
        : base(file)
    {
    }

    /// <inheritdoc/>
    public override LocalFileConfiguration AppendPath(string suffix)
        => new LocalFileConfiguration(this.Path + suffix);

    /// <inheritdoc/>
    public override string ToString()
        => $"Local file: {this.Path}";
}
