// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The access key of an Amazon S3 bucket: an ID and a secret.
/// </summary>
/// <remarks>
/// Register it with <see cref="IStorageKey.AddKey(string, AccessKeyPair)"/>.<br/>
/// <b>Do not log this value</b>: <see cref="ToString"/> contains the secret. Do not write the secret in source code.
/// </remarks>
public readonly struct AccessKeyPair : IEquatable<AccessKeyPair>
{
    /// <summary>
    /// The character between the parts of the text form: <c>=</c>.
    /// </summary>
    public const char Separator = '=';

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessKeyPair"/> struct with empty strings.
    /// </summary>
    public AccessKeyPair()
    {
        this.AccessKeyId = string.Empty;
        this.SecretAccessKey = string.Empty;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessKeyPair"/> struct.
    /// </summary>
    /// <param name="accessKeyId">The access key ID.</param>
    /// <param name="secretAccessKey">The secret access key.</param>
    public AccessKeyPair(string accessKeyId, string secretAccessKey)
    {
        this.AccessKeyId = accessKeyId;
        this.SecretAccessKey = secretAccessKey;
    }

    /// <summary>
    /// Parses a text in the form <c>AccessKeyId=SecretAccessKey</c>, for example from an environment variable.
    /// </summary>
    /// <param name="text">The text. It is split at the first '=', so the secret can contain more of them.</param>
    /// <param name="accessKeyPair">When this method returns <see langword="true"/>, the access key.</param>
    /// <returns><see langword="true"/> if the text contains a '='; otherwise, <see langword="false"/>, also for <see langword="null"/>.</returns>
    public static bool TryParse(string text, out AccessKeyPair accessKeyPair)
    {// AccessKeyId=SecretAccessKey
        if (text is null)
        {
            accessKeyPair = default;
            return false;
        }

        var separatorIndex = text.IndexOf(Separator, StringComparison.Ordinal);
        if (separatorIndex < 0)
        {
            accessKeyPair = default;
            return false;
        }

        accessKeyPair = new(text[..separatorIndex], text[(separatorIndex + 1)..]);
        return true;
    }

    /// <summary>
    /// Parses a text in the form <c>Bucket=AccessKeyId=SecretAccessKey</c>.
    /// </summary>
    /// <param name="text">The text. It is split at the first two '='.</param>
    /// <param name="bucket">When this method returns <see langword="true"/>, the name of the bucket; otherwise, an empty string.</param>
    /// <param name="accessKeyPair">When this method returns <see langword="true"/>, the access key.</param>
    /// <returns><see langword="true"/> if the text contains two '='; otherwise, <see langword="false"/>, also for <see langword="null"/>.</returns>
    public static bool TryParse(string text, out string bucket, out AccessKeyPair accessKeyPair)
    {// Bucket=AccessKeyId=SecretAccessKey
        if (text is null)
        {
            bucket = string.Empty;
            accessKeyPair = default;
            return false;
        }

        var firstSeparator = text.IndexOf(Separator, StringComparison.Ordinal);
        var secondSeparator = -1;
        if (firstSeparator >= 0)
        {
            var relativeIndex = text.AsSpan(firstSeparator + 1).IndexOf(Separator);
            if (relativeIndex >= 0)
            {
                secondSeparator = firstSeparator + relativeIndex + 1;
            }
        }

        if (secondSeparator < 0)
        {
            bucket = string.Empty;
            accessKeyPair = default;
            return false;
        }

        bucket = text[..firstSeparator];
        accessKeyPair = new(text[(firstSeparator + 1)..secondSeparator], text[(secondSeparator + 1)..]);
        return true;
    }

    /// <summary>
    /// The access key ID.
    /// </summary>
    public readonly string AccessKeyId;

    /// <summary>
    /// The secret access key. Do not log it.
    /// </summary>
    public readonly string SecretAccessKey;

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.AccessKeyId, this.SecretAccessKey);

    /// <summary>
    /// Returns <c>AccessKeyId=SecretAccessKey</c>, <b>including the secret</b>. Do not log it.
    /// </summary>
    /// <returns>The text, which can be parsed by <see cref="TryParse(string, out AccessKeyPair)"/>.</returns>
    public override string ToString()
        => $"{this.AccessKeyId}{Separator}{this.SecretAccessKey}";

    /// <inheritdoc/>
    public bool Equals(AccessKeyPair other)
        => this.AccessKeyId == other.AccessKeyId &&
        this.SecretAccessKey == other.SecretAccessKey;
}
