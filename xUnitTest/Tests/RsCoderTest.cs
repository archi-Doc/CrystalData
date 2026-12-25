// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.IO;
using Xunit;

namespace XunitTest;

public class RsCoderTest
{
    [Theory]
    /*[InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(8, 4)]
    [InlineData(10, 5)]
    [InlineData(16, 8)]*/
    [InlineData(128, 64)]
    public void EncodeDecodeRandomDataAndShards(int n, int m)
    {
        const int Iterations = 1_000;

        var random = new Random(12345);
        var coder = new CrystalData.RsCoder(n, m);

        var shardAvailable = new bool[n + m];
        var indices = new int[n + m];

        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = i;
        }

        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var sourceLength = random.Next(1, 128);
            var source = new byte[sourceLength];
            random.NextBytes(source);

            var encoded = coder.Encode(source);

            // Shuffle shard indices.
            for (var i = indices.Length - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (indices[i], indices[j]) = (indices[j], indices[i]);
            }

            Array.Clear(shardAvailable);

            // Exactly N of N+M shards are available.
            for (var i = 0; i < n; i++)
            {
                shardAvailable[indices[i]] = true;
            }

            var decoded = coder.Decode(encoded, shardAvailable, source.Length);

            Assert.Equal(source, decoded);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(8, 4)]
    [InlineData(16, 8)]
    [InlineData(200, 56)]
    public void LongShardsAreEncodedAsSingleBytes(int n, int m)
    {
        var random = new Random(12345);
        var coder = new CrystalData.RsCoder(n, m);
        int[] shardLengths = [1, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 200, 4095, 4096, 4097, 8200,];
        foreach (var shardLength in shardLengths)
        {
            var source = new byte[(shardLength * n) - random.Next(n)]; // The last shard is padded.
            random.NextBytes(source);
            Assert.Equal(shardLength, coder.GetShardLength(source.Length));
            var encoded = coder.Encode(source);
            Assert.Equal(coder.GetEncodedLength(source.Length), encoded.Length);

            // The bytes at the same offset do not depend on the others: vector instructions must give the same result as the table used for a single byte.
            var column = new byte[n];
            for (var offset = 0; offset < shardLength; offset++)
            {
                if (offset is >= 20 and < 4060 && offset < shardLength - 40)
                {
                    continue;
                }

                for (var i = 0; i < n; i++)
                {
                    var position = (i * shardLength) + offset;
                    column[i] = position < source.Length ? source[position] : (byte)0;
                }

                var expected = coder.Encode(column);
                for (var i = 0; i < n + m; i++)
                {
                    Assert.Equal(expected[i], coder.GetShard((ReadOnlySpan<byte>)encoded, source.Length, i)[offset]);
                }
            }

            // Exactly N of N+M shards are available. The others contain invalid data.
            var shardAvailable = new bool[n + m];
            shardAvailable.AsSpan(0, n).Fill(true);
            random.Shuffle(shardAvailable);
            for (var i = 0; i < shardAvailable.Length; i++)
            {
                if (!shardAvailable[i])
                {
                    random.NextBytes(coder.GetShard(encoded.AsSpan(), source.Length, i));
                }
            }

            Assert.Equal(source, coder.Decode(encoded, shardAvailable, source.Length));
            Assert.True(coder.TryDecodeInPlace(encoded, shardAvailable, source.Length));
            Assert.Equal(source, encoded[..source.Length]);
        }
    }

    [Theory]
    [InlineData(8, 4)]
    [InlineData(5, 2)]
    public void LongShardsAreDecodedInBlocks(int n, int m)
    {
        var random = new Random(12345);
        var coder = new CrystalData.RsCoder(n, m);
        foreach (var shardLength in (int[])[16384, 32767, 32768, 32769, 50_000,])
        {
            var source = new byte[(shardLength * n) - (n - 1)]; // The end of the last shard is padding, which is a whole block for 32769.
            random.NextBytes(source);
            Assert.Equal(shardLength, coder.GetShardLength(source.Length));
            var encoded = coder.Encode(source);
            foreach (var first in (int[])[0, n - m,])
            {// The first or the last data shards are missing, and contain invalid data.
                var shards = encoded.AsSpan().ToArray();
                var shardAvailable = new bool[n + m];
                Array.Fill(shardAvailable, true);
                for (var i = first; i < first + m; i++)
                {
                    shardAvailable[i] = false;
                    random.NextBytes(coder.GetShard(shards.AsSpan(), source.Length, i));
                }

                Assert.True(source.AsSpan().SequenceEqual(coder.Decode(shards, shardAvailable, source.Length)));
                Assert.True(coder.TryDecodeInPlace(shards, shardAvailable, source.Length));
                Assert.True(source.AsSpan().SequenceEqual(shards.AsSpan(0, source.Length)));
            }
        }
    }

    [Fact]
    public void MissingShardsAreReported()
    {
        var coder = new CrystalData.RsCoder(4, 2);
        byte[] source = [1, 2, 3, 4, 5, 6,];
        var encoded = coder.Encode(source); // 2 bytes x 6. The shard 3 only contains padding.
        var destination = new byte[source.Length];

        Assert.True(coder.TryDecode(encoded, [true, true, true, false, false, false,], source.Length, destination)); // Every data is available.
        Assert.Equal(source, destination);
        Assert.True(coder.TryDecode(encoded, [false, false, true, true, true, true,], source.Length, destination));
        Assert.Equal(source, destination);

        bool[] shardAvailable = [false, true, true, true, false, false,];
        Assert.False(coder.TryDecode(encoded, shardAvailable, source.Length, destination));
        Assert.False(coder.TryDecodeInPlace(encoded, shardAvailable, source.Length));
        Assert.Throws<InvalidDataException>(() => coder.Decode(encoded, shardAvailable, source.Length));
        Assert.Throws<InvalidDataException>(() => coder.DecodeInPlace(encoded, shardAvailable, source.Length));
    }

    [Fact]
    public void InvalidArgumentsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CrystalData.RsCoder(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CrystalData.RsCoder(257, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CrystalData.RsCoder(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CrystalData.RsCoder(1, 257));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CrystalData.RsCoder(200, 57));

        var coder = new CrystalData.RsCoder();
        Assert.Equal((8, 4, 12), (coder.DataShardCount, coder.ParityShardCount, coder.ShardCount));
        Assert.Contains("8", coder.ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => coder.GetShardLength(-1));
        Assert.Throws<OverflowException>(() => coder.GetEncodedLength(int.MaxValue));

        // No data
        var shardAvailable = new bool[12];
        Assert.Empty(coder.Encode([]));
        Assert.Empty(coder.Decode([], shardAvailable, 0));

        var encoded = coder.Encode(new byte[16]);
        Assert.Throws<ArgumentException>(() => coder.Encode(new byte[16], new byte[encoded.Length - 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => coder.Decode(encoded, shardAvailable, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => coder.TryDecode(encoded, shardAvailable, -1, new byte[16]));
        Assert.Throws<ArgumentException>(() => coder.TryDecode(encoded, new bool[11], 16, new byte[16]));
        Assert.Throws<ArgumentException>(() => coder.TryDecode(encoded, shardAvailable, 16, new byte[15]));
        Assert.Throws<ArgumentException>(() => coder.TryDecode(encoded.AsSpan(1), shardAvailable, 16, new byte[16]));
        Assert.Throws<ArgumentException>(() => coder.TryDecode(encoded, shardAvailable, 16, encoded.AsSpan(1))); // Partial overlap
        Assert.Throws<ArgumentOutOfRangeException>(() => coder.TryDecodeInPlace(encoded, shardAvailable, -1));
        Assert.Throws<ArgumentException>(() => coder.TryDecodeInPlace(new byte[15], shardAvailable, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => coder.GetShard(encoded.AsSpan(), 16, 12));
        Assert.Throws<ArgumentException>("encoded", () => coder.GetShard(encoded.AsSpan(1), 16, 0));
    }
}
