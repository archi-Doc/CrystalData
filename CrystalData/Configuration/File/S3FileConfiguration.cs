// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies an object in a bucket of Amazon S3.
/// </summary>
/// <remarks>
/// Register the access key of the bucket with <see cref="IStorageKey.AddKey(string, AccessKeyPair)"/> before <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.<br/>
/// The region and the endpoint come from the settings of the AWS SDK, such as the environment variables <c>AWS_REGION</c> and <c>AWS_ENDPOINT_URL_S3</c>.
/// </remarks>
[TinyhandObject]
public partial record S3FileConfiguration : FileConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="S3FileConfiguration"/> class with an empty bucket and an empty path.
    /// </summary>
    public S3FileConfiguration()
        : this(string.Empty, string.Empty)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="S3FileConfiguration"/> class.
    /// </summary>
    /// <param name="bucket">The name of the bucket, which must exist.</param>
    /// <param name="file">The key of the object, for example <c>app/App.th</c>.</param>
    public S3FileConfiguration(string bucket, string file)
        : base(file)
    {
        this.Bucket = bucket;
    }

    /// <summary>
    /// Gets or sets the name of the bucket.
    /// </summary>
    [Key("Bucket")]
    public string Bucket { get; protected set; }

    /// <inheritdoc/>
    public override S3FileConfiguration AppendPath(string suffix)
        => new S3FileConfiguration(this.Bucket, this.Path + suffix);

    /// <inheritdoc/>
    public override string ToString()
        => $"S3 file: {this.Bucket}/{this.Path}";
}
