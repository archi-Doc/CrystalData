// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.IO;

namespace CrystalData;

/// <summary>
/// Specifies a directory (the prefix of the object keys) in a bucket of Amazon S3.
/// </summary>
/// <remarks>
/// Register the access key of the bucket with <see cref="IStorageKey.AddKey(string, AccessKeyPair)"/> before <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.
/// </remarks>
[TinyhandObject]
public partial record S3DirectoryConfiguration : DirectoryConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="S3DirectoryConfiguration"/> class with an empty bucket.
    /// </summary>
    public S3DirectoryConfiguration()
        : this(string.Empty, string.Empty)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="S3DirectoryConfiguration"/> class.
    /// </summary>
    /// <param name="bucket">The name of the bucket, which must exist.</param>
    /// <param name="directory">The prefix of the object keys, for example <c>app/storage</c>. A '/' is added at the end if it is missing. An empty string means "/", so the keys start with '/'.</param>
    public S3DirectoryConfiguration(string bucket, string directory)
        : base(directory.Length == 0 ? StorageHelper.SlashString : directory) // An empty directory has been "/" (object keys "/..."), which is kept for compatibility.
    {
        this.Bucket = bucket;
    }

    /// <summary>
    /// Gets or sets the name of the bucket.
    /// </summary>
    [Key("Bucket")]
    public string Bucket { get; protected set; }

    /// <inheritdoc/>
    public override S3FileConfiguration CombineFile(string file)
    {
        var newPath = StorageHelper.CombineWithSlash(this.Path, StorageHelper.GetPathWithoutRoot(file));
        return new S3FileConfiguration(this.Bucket, newPath);
    }

    /// <inheritdoc/>
    public override S3DirectoryConfiguration CombineDirectory(DirectoryConfiguration directory)
    {
        var newPath = StorageHelper.CombineWithSlash(this.Path, StorageHelper.GetPathWithoutRoot(directory.Path));
        return new S3DirectoryConfiguration(this.Bucket, newPath);
    }

    /// <inheritdoc/>
    public override string ToString()
        => $"S3 directory: {this.Bucket}/{this.Path}";
}
