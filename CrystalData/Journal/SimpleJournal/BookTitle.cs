// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace CrystalData.Journal;

internal readonly struct BookTitle
{// JournalPosition, Hash, Reserved
    public const int Length = 20; // 8 + 8 + 4
    public static readonly int LengthInBase32;

    static BookTitle()
    {
        LengthInBase32 = Base32Sort.GetEncodedLength(Length);
    }

    public BookTitle(ulong journalPosition, ulong hash)
    {
        this.JournalPosition = journalPosition;
        this.Hash = hash;
        this.Reserved = 0;
    }

    public static bool TryParse(string base32, out BookTitle bookTitle)
    {
        Span<byte> bytes = stackalloc byte[Length];
        if (base32.Length == LengthInBase32 &&
            Base32Sort.Default.FromStringToSpan(base32, bytes, out var written) && written == Length)
        {
            return TryParse(bytes, out bookTitle);
        }

        bookTitle = default;
        return false;
    }

    public static bool TryParse(ReadOnlySpan<byte> span, out BookTitle bookTitle)
    {
        if (span.Length != Length)
        {
            bookTitle = default;
            return false;
        }

        var journalPosition = BinaryPrimitives.ReadUInt64BigEndian(span);
        var hash = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(sizeof(ulong)));
        bookTitle = new(journalPosition, hash);
        return true;
    }

    public readonly ulong JournalPosition;
    public readonly ulong Hash;
    public readonly uint Reserved;

    public bool IsValid => this.JournalPosition != 0;

    public string ToBase32()
    {
        Span<byte> span = stackalloc byte[Length];
        this.WriteSpan(span);

        return Base32Sort.Default.FromBytesToString(span);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSpan(Span<byte> span)
    {// The journal position is big-endian so that encoded names sort by position.
        BinaryPrimitives.WriteUInt64BigEndian(span, this.JournalPosition);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(sizeof(ulong)), this.Hash);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sizeof(ulong) * 2), this.Reserved);
    }
}
