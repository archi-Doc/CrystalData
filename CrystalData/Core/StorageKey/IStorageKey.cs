// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Contains the access keys for the buckets of Amazon S3. Get it from the DI container.
/// </summary>
/// <remarks>Add the key of each bucket before <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>. Without a key, the result is <see cref="CrystalResult.NoAccess"/>.</remarks>
/// <example>
/// <code>
/// var storageKey = services.GetRequiredService&lt;IStorageKey&gt;();
/// if (AccessKeyPair.TryParse(Environment.GetEnvironmentVariable("APP_S3_KEY") ?? string.Empty, out var accessKeyPair))
/// {
///     storageKey.AddKey("my-bucket", accessKeyPair);
/// }
/// </code>
/// </example>
public interface IStorageKey
{
    /// <summary>
    /// Adds the access key of a bucket, or replaces it.
    /// </summary>
    /// <param name="bucket">The name of the bucket.</param>
    /// <param name="accessKeyPair">The access key.</param>
    /// <returns><see langword="true"/> if the key was added. The default implementation always returns <see langword="true"/>, and does not check the key.</returns>
    /// <remarks>A key that is replaced after the bucket was accessed is not used until the next start.</remarks>
    bool AddKey(string bucket, AccessKeyPair accessKeyPair);

    /// <summary>
    /// Gets the access key of a bucket.
    /// </summary>
    /// <param name="bucket">The name of the bucket.</param>
    /// <param name="accessKeyPair">When this method returns <see langword="true"/>, the access key.</param>
    /// <returns><see langword="true"/> if there is a key for the bucket; otherwise, <see langword="false"/>.</returns>
    bool TryGetKey(string bucket, out AccessKeyPair accessKeyPair);
}
