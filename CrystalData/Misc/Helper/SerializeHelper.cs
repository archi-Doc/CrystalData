// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/*public interface ISimpleSerializable
{
    void Serialize(ref Tinyhand.IO.TinyhandWriter writer);

    bool Deserialize(ReadOnlySpan<byte> span, out int bytesRead);
}*/

/// <summary>
/// Contains methods to serialize objects without exceptions. To save data with an application, use <see cref="ICrystal{TData}"/>.
/// </summary>
public static class SerializeHelper
{
    // public const int StandardFragmentSize = 1024 * 4; // 4KB

    // public static TinyhandSerializerOptions SerializerOptions { get; } = TinyhandSerializerOptions.Standard;

    /// <summary>
    /// Deserializes an object from the binary format or the text format.
    /// </summary>
    /// <typeparam name="TData">The type of the object.</typeparam>
    /// <param name="span">The serialized data.</param>
    /// <param name="formatHint">The format that is tried first. The other format is tried afterwards.</param>
    /// <param name="reconstructIfEmpty"><see langword="true"/> to create an object with default values if <paramref name="span"/> is empty.</param>
    /// <param name="singletonData">An existing object that receives the data, or <see langword="null"/> to create a new one.</param>
    /// <returns>The object, or <see langword="null"/> if the data cannot be deserialized, and the format of the data.</returns>
    public static (TData? Data, SaveFormat Format) TryDeserialize<TData>(ReadOnlySpan<byte> span, SaveFormat formatHint, bool reconstructIfEmpty, TData? singletonData)
        where TData : ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        TData? data = singletonData;
        SaveFormat format = SaveFormat.Binary;

        if (span.Length == 0)
        {// Empty
            if (reconstructIfEmpty)
            {// Reconstruct in place, so that the singleton instance is kept.
                TinyhandSerializer.ReconstructObject(ref data);
            }

            return (data, format);
        }

        if (formatHint == SaveFormat.Utf8)
        {// utf8
            try
            {
                TinyhandSerializer.DeserializeObjectFromUtf8(span, ref data);
                format = SaveFormat.Utf8;
            }
            catch
            {// Maybe binary... (retry with the singleton instance, not a new one)
                data = singletonData;
                try
                {
                    TinyhandSerializer.DeserializeObject(span, ref data);
                }
                catch
                {
                    data = default;
                }
            }
        }
        else
        {// Binary
            try
            {
                TinyhandSerializer.DeserializeObject(span, ref data);
            }
            catch
            {// Maybe utf8... (retry with the singleton instance, not a new one)
                data = singletonData;
                try
                {
                    TinyhandSerializer.DeserializeObjectFromUtf8(span, ref data);
                    format = SaveFormat.Utf8;
                }
                catch
                {
                    data = default;
                }
            }
        }

        return (data, format);
    }

    /// <summary>
    /// Reads an object from a text file (UTF-8).
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="path">The path of the file.</param>
    /// <returns>The object, or the default value if the file cannot be read or deserialized.</returns>
    public static T? TryReadAndDeserialize<T>(string path)
        where T : ITinyhandSerializable<T>
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch
        {
            return default;
        }

        try
        {
            return TinyhandSerializer.DeserializeObjectFromUtf8<T>(data);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// Writes an object to a text file (UTF-8). An existing file is overwritten.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="obj">The object.</param>
    /// <param name="path">The path of the file. The directory must exist.</param>
    /// <returns><see langword="true"/> if the file was written; otherwise, <see langword="false"/>.</returns>
    public static async Task<bool> TrySerializeAndWrite<T>(T obj, string path)
        where T : ITinyhandSerializable<T>
    {
        try
        {
            var bytes = TinyhandSerializer.SerializeToUtf8(obj);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /*public static bool TrySerialize<T>(T obj, out BytePool.RentedMemory rentedMemory)
        where T : ITinyhandSerializable<T>
    {
        var arrayOwner = BytePool.Default.Rent(StandardFragmentSize);
        try
        {
            var writer = new Tinyhand.IO.TinyhandWriter(arrayOwner.Array);
            TinyhandSerializer.SerializeObject(ref writer, obj, SerializerOptions);

            writer.FlushAndGetArray(out var array, out var arrayLength, out var isInitialBuffer);
            if (isInitialBuffer)
            {
                rentedMemory = arrayOwner.AsMemory(0, arrayLength);
                return true;
            }
            else
            {
                arrayOwner.Return();
                rentedMemory = new BytePool.RentedMemory(array);
                return true;
            }
        }
        catch
        {
            arrayOwner.Return();
            rentedMemory = default;
            return false;
        }
    }

    public static bool Serialize<T>(T obj, TinyhandSerializerOptions options, out BytePool.RentedMemory rentedMemory)
    {
        var arrayOwner = BytePool.Default.Rent(StandardFragmentSize);
        try
        {
            var writer = new Tinyhand.IO.TinyhandWriter(arrayOwner.Array);
            TinyhandSerializer.Serialize(ref writer, obj, options);

            writer.FlushAndGetArray(out var array, out var arrayLength, out var isInitialBuffer);
            if (isInitialBuffer)
            {
                rentedMemory = arrayOwner.AsMemory(0, arrayLength);
                return true;
            }
            else
            {
                arrayOwner.Return();
                rentedMemory = new BytePool.RentedMemory(array);
                return true;
            }
        }
        catch
        {
            arrayOwner.Return();
            rentedMemory = default;
            return false;
        }
    }*/

    /*public static byte[] Serialize(Dictionary<ulong, ISimpleSerializable> dictionary)
    {
        var writer = default(Tinyhand.IO.TinyhandWriter);
        byte[]? byteArray;
        try
        {
            foreach (var x in dictionary)
            {
                var span = writer.GetSpan(12); // Id + Length
                writer.Advance(12);

                var written = writer.Written;
                x.Value.Serialize(ref writer);

                BitConverter.TryWriteBytes(span, x.Key); // Id
                span = span.Slice(8);
                BitConverter.TryWriteBytes(span, (int)(writer.Written - written)); // Length
            }

            byteArray = writer.FlushAndGetArray();
        }
        finally
        {
            writer.Dispose();
        }

        return byteArray;
    }

    public static bool Deserialize(Dictionary<ulong, ISimpleSerializable> dictionary, ReadOnlySpan<byte> span)
    {
        try
        {
            while (span.Length >= 12)
            {
                var id = BitConverter.ToUInt64(span); // Id
                span = span.Slice(8);
                var length = BitConverter.ToInt32(span); // Length
                span = span.Slice(4);

                if (dictionary.TryGetValue(id, out var x))
                {
                    x.Deserialize(span, out _);
                }

                span = span.Slice(length);
            }
        }
        catch
        {
            return false;
        }

        return true;
    }*/
}
