// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Arc;

namespace CrystalData;

/// <summary>
/// Identifies a snapshot by its journal position and its hash. It is a part of the names of history files.
/// </summary>
[TinyhandObject]
public readonly partial struct Waypoint : IEquatable<Waypoint>, IComparable<Waypoint>
{
    // JournalPosition, Plane, Hash

    /// <summary>
    /// The length of the binary form in bytes.
    /// </summary>
    public const int Length = 24; // 8 + 8 + 4 + 4

    /// <summary>
    /// The journal position of an invalid waypoint.
    /// </summary>
    public const ulong InvalidJournalPosition = 0;

    /// <summary>
    /// The first valid journal position.
    /// </summary>
    public const ulong ValidJournalPosition = 1;

    /// <summary>
    /// An invalid waypoint. It is used if there is no snapshot.
    /// </summary>
    public static readonly Waypoint Invalid = default;
    // public static readonly Waypoint Empty = new(1, 0, 0);

    /// <summary>
    /// The length of the text form in characters.
    /// </summary>
    public static readonly int LengthInBase32;

    static Waypoint()
    {
        LengthInBase32 = Base32Sort.GetEncodedLength(Length);
    }

    #region FieldAndProperty

    /// <summary>
    /// The position in the journal. The snapshot contains all changes before it.
    /// </summary>
    [Key(0)]
    public readonly ulong JournalPosition;

    /// <summary>
    /// The hash of the file content.
    /// </summary>
    [Key(1)]
    public readonly ulong Hash;

    /// <summary>
    /// The number that identifies the crystal in the journal.
    /// </summary>
    [Key(2)]
    public readonly uint Plane; // Où allons-nous

    /// <summary>
    /// Not used. The value is 0.
    /// </summary>
    [Key(3)]
    public readonly uint Reserved;

    /// <summary>
    /// Gets a value indicating whether the waypoint identifies a snapshot.
    /// </summary>
    public bool IsValid => this.JournalPosition != 0;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="Waypoint"/> struct that is invalid.
    /// </summary>
    public Waypoint()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Waypoint"/> struct.
    /// </summary>
    /// <param name="journalPosition">The position in the journal.</param>
    /// <param name="hash">The hash of the file content.</param>
    /// <param name="plane">The number that identifies the crystal in the journal.</param>
    public Waypoint(ulong journalPosition, ulong hash, uint plane)
    {
        this.JournalPosition = journalPosition;
        this.Hash = hash;
        this.Plane = plane;
        this.Reserved = 0;
    }

    /// <summary>
    /// Reads the text form, which is used in file names.
    /// </summary>
    /// <param name="base32">The text from <see cref="ToBase32"/>.</param>
    /// <param name="waypoint">When this method returns <see langword="true"/>, the waypoint.</param>
    /// <returns><see langword="true"/> if the text is valid; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse(string base32, out Waypoint waypoint)
    {
        Span<byte> bytes = stackalloc byte[Length];
        if (base32 is not null && base32.Length == LengthInBase32 &&
            Base32Sort.Default.FromStringToSpan(base32, bytes, out var written) && written == Length)
        {
            return TryRead(bytes, out waypoint);
        }

        waypoint = default;
        return false;
    }

    /// <summary>
    /// Reads the binary form.
    /// </summary>
    /// <param name="span">The bytes from <see cref="ToByteArray"/>.</param>
    /// <param name="waypoint">When this method returns <see langword="true"/>, the waypoint.</param>
    /// <returns><see langword="true"/> if there are at least <see cref="Length"/> bytes; otherwise, <see langword="false"/>.</returns>
    public static bool TryRead(ReadOnlySpan<byte> span, out Waypoint waypoint)
    {
        if (span.Length < Length)
        {
            waypoint = default;
            return false;
        }

        var journalPosition = BinaryPrimitives.ReadUInt64BigEndian(span);
        var hash = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(sizeof(ulong)));
        var plane = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(sizeof(ulong) * 2));
        waypoint = new(journalPosition, hash, plane);
        return true;
    }

    /// <summary>
    /// Creates a waypoint with another hash.
    /// </summary>
    /// <param name="hash">The hash of the file content.</param>
    /// <returns>The new waypoint.</returns>
    public Waypoint WithHash(ulong hash)
        => new(this.JournalPosition, hash, this.Plane);

    /// <summary>
    /// Converts the waypoint to the binary form.
    /// </summary>
    /// <returns>An array with <see cref="Length"/> bytes.</returns>
    public byte[] ToByteArray()
    {
        var byteArray = new byte[Length];
        this.WriteSpan(byteArray.AsSpan());

        return byteArray;
    }

    /// <summary>
    /// Converts the waypoint to the text form. The order of the texts is the order of the journal positions.
    /// </summary>
    /// <returns>A text with <see cref="LengthInBase32"/> characters.</returns>
    public string ToBase32()
    {
        Span<byte> span = stackalloc byte[Length];
        this.WriteSpan(span);

        return Base32Sort.Default.FromBytesToString(span);
    }

    /// <summary>
    /// Returns the journal position and the plane as text. Use <see cref="ToBase32"/> for a text that can be parsed.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"Position: {this.JournalPosition}, Plane: {this.Plane}";

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is Waypoint other && this.Equals(other);

    /// <inheritdoc/>
    public bool Equals(Waypoint other)
        => this.JournalPosition == other.JournalPosition &&
        this.Hash == other.Hash &&
        this.Plane == other.Plane;

    /// <summary>
    /// Determines whether two waypoints are equal, without copying them.
    /// </summary>
    /// <param name="other">The other waypoint.</param>
    /// <returns><see langword="true"/> if the waypoints are equal; otherwise, <see langword="false"/>.</returns>
    public bool Equals(ref Waypoint other)
        => this.JournalPosition == other.JournalPosition &&
        this.Hash == other.Hash &&
        this.Plane == other.Plane;

    /// <summary>
    /// Determines whether a waypoint is newer than another one, see <see cref="CompareTo(Waypoint)"/>.
    /// </summary>
    /// <param name="left">The first waypoint.</param>
    /// <param name="right">The second waypoint.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is newer; otherwise, <see langword="false"/>.</returns>
    public static bool operator >(Waypoint left, Waypoint right)
        => left.CompareTo(right) > 0;

    /// <summary>
    /// Determines whether a waypoint is older than another one, see <see cref="CompareTo(Waypoint)"/>.
    /// </summary>
    /// <param name="left">The first waypoint.</param>
    /// <param name="right">The second waypoint.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is older; otherwise, <see langword="false"/>.</returns>
    public static bool operator <(Waypoint left, Waypoint right)
        => left.CompareTo(right) < 0;

    /// <summary>
    /// Compares two waypoints by their journal positions, and by the other values if the positions are equal.
    /// </summary>
    /// <param name="other">The other waypoint.</param>
    /// <returns>A negative value if this waypoint is older, 0 if both are equal, or a positive value if it is newer.</returns>
    public int CompareTo(Waypoint other)
    {
        var cmp = this.JournalPosition.CircularCompareTo(other.JournalPosition);
        if (cmp != 0)
        {
            return cmp;
        }

        if (this.Hash < other.Hash)
        {
            return -1;
        }
        else if (this.Hash > other.Hash)
        {
            return 1;
        }

        if (this.Plane < other.Plane)
        {
            return -1;
        }
        else if (this.Plane > other.Plane)
        {
            return 1;
        }

        return 0;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.JournalPosition, this.Plane, this.Hash);

    /// <summary>
    /// Writes the text form, see <see cref="ToBase32"/>.
    /// </summary>
    /// <param name="destination">The memory that receives the text, with at least <see cref="LengthInBase32"/> characters.</param>
    internal void WriteBase32(Span<char> destination)
    {
        Span<byte> span = stackalloc byte[Length];
        this.WriteSpan(span);
        Base32Sort.Default.FromBytesToSpan(span, destination, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSpan(Span<byte> span)
    {// The journal position is big-endian so that encoded names sort by position.
        BinaryPrimitives.WriteUInt64BigEndian(span, this.JournalPosition);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(sizeof(ulong)), this.Hash);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sizeof(ulong) * 2), this.Plane);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice((sizeof(ulong) * 2) + sizeof(uint)), this.Reserved);
    }
}
