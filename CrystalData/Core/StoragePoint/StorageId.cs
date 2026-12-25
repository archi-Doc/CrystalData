// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Arc;

namespace CrystalData;

/// <summary>
/// Identifies one version of the data of a storage point in a storage.
/// </summary>
[TinyhandObject]
public readonly partial struct StorageId : IEquatable<StorageId>, IComparable<StorageId>
{
    // StorageId: JournalPosition 8 bytes, File id 8 bytes, Hash 8 bytes

    /// <summary>
    /// The length of the binary form in bytes.
    /// </summary>
    public const int Length = 24; // 8 + 8 + 8

    /// <summary>
    /// An invalid identifier. It is used if the data has not been saved.
    /// </summary>
    public static readonly StorageId Invalid = default;

    /// <summary>
    /// The length of the text form in characters.
    /// </summary>
    public static readonly int LengthInBase32;

    #region FieldAndProperty

    /// <summary>
    /// The position in the journal. The file contains all changes before it.
    /// </summary>
    [Key(0)]
    public readonly ulong JournalPosition;

    /// <summary>
    /// The identifier of the file in the storage.
    /// </summary>
    [Key(1)]
    public readonly ulong FileId;

    /// <summary>
    /// The hash of the file content.
    /// </summary>
    [Key(2)]
    public readonly ulong Hash;

    /// <summary>
    /// Gets a value indicating whether the identifier is valid.
    /// </summary>
    public bool IsValid => this.JournalPosition != 0;

    #endregion

    static StorageId()
    {
        LengthInBase32 = Base32Sort.GetEncodedLength(Length);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageId"/> struct that is invalid.
    /// </summary>
    public StorageId()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageId"/> struct.
    /// </summary>
    /// <param name="journalPosition">The position in the journal.</param>
    /// <param name="fileId">The identifier of the file in the storage.</param>
    /// <param name="hash">The hash of the file content.</param>
    public StorageId(ulong journalPosition, ulong fileId, ulong hash)
    {
        this.JournalPosition = journalPosition;
        this.FileId = fileId;
        this.Hash = hash;
    }

    /// <summary>
    /// Reads the text form.
    /// </summary>
    /// <param name="base32">The text from <see cref="ToBase32"/>.</param>
    /// <param name="storageId">When this method returns <see langword="true"/>, the identifier.</param>
    /// <returns><see langword="true"/> if the text is valid; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse(string base32, out StorageId storageId)
    {
        Span<byte> bytes = stackalloc byte[Length];
        if (base32 is not null && base32.Length == LengthInBase32 &&
            Base32Sort.Default.FromStringToSpan(base32, bytes, out var written) && written == Length)
        {
            return TryRead(bytes, out storageId);
        }

        storageId = default;
        return false;
    }

    /// <summary>
    /// Reads the binary form.
    /// </summary>
    /// <param name="span">The bytes from <see cref="ToByteArray"/>.</param>
    /// <param name="storageId">When this method returns <see langword="true"/>, the identifier.</param>
    /// <returns><see langword="true"/> if there are at least <see cref="Length"/> bytes; otherwise, <see langword="false"/>.</returns>
    public static bool TryRead(ReadOnlySpan<byte> span, out StorageId storageId)
    {
        if (span.Length < Length)
        {
            storageId = default;
            return false;
        }

        var journalPosition = BinaryPrimitives.ReadUInt64BigEndian(span);
        var fileId = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(sizeof(ulong)));
        var hash = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(sizeof(ulong) * 2));
        storageId = new(journalPosition, fileId, hash);
        return true;
    }

    /// <summary>
    /// Converts the identifier to the binary form.
    /// </summary>
    /// <returns>An array with <see cref="Length"/> bytes.</returns>
    public byte[] ToByteArray()
    {
        var byteArray = new byte[Length];
        this.WriteSpan(byteArray.AsSpan());

        return byteArray;
    }

    /// <summary>
    /// Converts the identifier to the text form. The order of the texts is the order of the journal positions.
    /// </summary>
    /// <returns>A text with <see cref="LengthInBase32"/> characters.</returns>
    public string ToBase32()
    {
        Span<byte> span = stackalloc byte[Length];
        this.WriteSpan(span);

        return Base32Sort.Default.FromBytesToString(span);
    }

    /// <summary>
    /// Returns the journal position and the file identifier as text. Use <see cref="ToBase32"/> for a text that can be parsed.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"Position: {this.JournalPosition}, File id: {this.FileId}";

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is StorageId other && this.Equals(other);

    /// <inheritdoc/>
    public bool Equals(StorageId other)
        => this.JournalPosition == other.JournalPosition &&
        this.FileId == other.FileId &&
        this.Hash == other.Hash;

    /// <summary>
    /// Determines whether two identifiers are equal, without copying them.
    /// </summary>
    /// <param name="other">The other identifier.</param>
    /// <returns><see langword="true"/> if the identifiers are equal; otherwise, <see langword="false"/>.</returns>
    public bool Equals(ref StorageId other)
        => this.JournalPosition == other.JournalPosition &&
        this.FileId == other.FileId &&
        this.Hash == other.Hash;

    /// <summary>
    /// Determines whether an identifier is newer than another one, see <see cref="CompareTo(StorageId)"/>.
    /// </summary>
    /// <param name="left">The first identifier.</param>
    /// <param name="right">The second identifier.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is newer; otherwise, <see langword="false"/>.</returns>
    public static bool operator >(StorageId left, StorageId right)
        => left.CompareTo(right) > 0;

    /// <summary>
    /// Determines whether an identifier is older than another one, see <see cref="CompareTo(StorageId)"/>.
    /// </summary>
    /// <param name="left">The first identifier.</param>
    /// <param name="right">The second identifier.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is older; otherwise, <see langword="false"/>.</returns>
    public static bool operator <(StorageId left, StorageId right)
        => left.CompareTo(right) < 0;

    /// <summary>
    /// Compares two identifiers by their journal positions, and by the other values if the positions are equal.
    /// </summary>
    /// <param name="other">The other identifier.</param>
    /// <returns>A negative value if this identifier is older, 0 if both are equal, or a positive value if it is newer.</returns>
    public int CompareTo(StorageId other)
    {
        var cmp = this.JournalPosition.CircularCompareTo(other.JournalPosition);
        if (cmp != 0)
        {
            return cmp;
        }

        if (this.FileId < other.FileId)
        {
            return -1;
        }
        else if (this.FileId > other.FileId)
        {
            return 1;
        }

        if (this.Hash < other.Hash)
        {
            return -1;
        }
        else if (this.Hash > other.Hash)
        {
            return 1;
        }

        return 0;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.JournalPosition, this.FileId, this.Hash);

    /// <summary>
    /// Determines whether two identifiers refer to the same file. The journal position of an older version is set when the first later change is known, so it can differ after a replay.
    /// </summary>
    /// <param name="other">The other identifier.</param>
    /// <returns><see langword="true"/> if the files are the same.</returns>
    internal bool IsSameFile(ref StorageId other)
        => this.FileId == other.FileId && this.Hash == other.Hash;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSpan(Span<byte> span)
    {// The journal position is big-endian so that encoded names sort by position.
        BinaryPrimitives.WriteUInt64BigEndian(span, this.JournalPosition);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(sizeof(ulong)), this.FileId);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(sizeof(ulong) * 2), this.Hash);
    }
}
