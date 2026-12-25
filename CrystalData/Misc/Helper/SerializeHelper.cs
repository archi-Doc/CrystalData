// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers;
using System.Text;
using Tinyhand.IO;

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

    private const string TemporarySuffix = ".tmp";

    private static Tuple<TinyhandSerializerOptions, TinyhandSerializerOptions>? binaryOptions; // The default options, and the options derived from them.

    /// <summary>
    /// Gets the options for reading binary data: the default options of Tinyhand without limits, since data of any size and depth is written.<br/>
    /// The stack is checked instead of the depth, so that nested data cannot terminate the process.
    /// </summary>
    internal static TinyhandSerializerOptions BinaryOptions
    {
        get
        {
            var defaultOptions = TinyhandSerializer.DefaultOptions; // It can be replaced by the application.
            var options = binaryOptions;
            if (options is null || !ReferenceEquals(options.Item1, defaultOptions))
            {
                options = new(defaultOptions, RemoveLimits(defaultOptions));
                binaryOptions = options;
            }

            return options.Item2;
        }
    }

    /// <summary>
    /// Gets the options for reading text: <see cref="TinyhandSerializerOptions.ConvertToString"/> without limits.
    /// </summary>
    private static TinyhandSerializerOptions Utf8Options { get; } = RemoveLimits(TinyhandSerializerOptions.ConvertToString);

    /// <summary>
    /// Deserializes an object from the binary format or the text format. The size of the data is not limited.
    /// </summary>
    /// <typeparam name="TData">The type of the object.</typeparam>
    /// <param name="span">The serialized data.</param>
    /// <param name="formatHint">The format that is tried first. The other format is tried afterwards. Data that does not start with a valid character is always read as binary data.</param>
    /// <param name="reconstructIfEmpty"><see langword="true"/> to create an object with default values if <paramref name="span"/> is empty.</param>
    /// <param name="singletonData">An existing object that receives the data, or <see langword="null"/> to create a new one. It is not changed if the data cannot be deserialized.</param>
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

        if (singletonData is not null)
        {// A failed attempt would leave some members changed, so the data is read into a new object first.
            (var newData, format) = TryDeserialize<TData>(span, formatHint, false, default);
            return newData is not null && TryDeserialize(span, format, ref data) ? (data, format) : (default, SaveFormat.Binary);
        }

        // The text parser accepts almost any data, so it must not read binary data: the headers of most arrays and maps are not valid characters.
        var isBinary = Rune.DecodeFromUtf8(span, out _, out _) != OperationStatus.Done;
        if (formatHint == SaveFormat.Utf8 && !isBinary)
        {
            format = SaveFormat.Utf8;
        }

        if (TryDeserialize(span, format, ref data))
        {
            return (data, format);
        }
        else if (!isBinary)
        {// Try the other format.
            data = default;
            format = format == SaveFormat.Utf8 ? SaveFormat.Binary : SaveFormat.Utf8;
            if (TryDeserialize(span, format, ref data))
            {
                return (data, format);
            }
        }

        return (default, SaveFormat.Binary);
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
            return TinyhandSerializer.DeserializeObjectFromUtf8<T>(data, Utf8Options);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// Writes an object to a text file (UTF-8). An existing file is replaced as a whole, so a failed or interrupted call keeps its content.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="obj">The object.</param>
    /// <param name="path">The path of the file. The directory must exist.</param>
    /// <returns><see langword="true"/> if the file was written; otherwise, <see langword="false"/>, for example while the file is open.</returns>
    /// <remarks>The text is written to <c>path.tmp</c> first, which then replaces the file.</remarks>
    public static async Task<bool> TrySerializeAndWrite<T>(T obj, string path)
        where T : ITinyhandSerializable<T>
    {
        var temporaryPath = path + TemporarySuffix;
        try
        {
            var bytes = TinyhandSerializer.SerializeToUtf8(obj);
            await File.WriteAllBytesAsync(temporaryPath, bytes).ConfigureAwait(false);
            File.Move(temporaryPath, path, true);
            return true;
        }
        catch
        {
            PathHelper.TryDeleteFile(temporaryPath);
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

    private static bool TryDeserialize<TData>(ReadOnlySpan<byte> span, SaveFormat format, ref TData? data)
        where TData : ITinyhandSerializable<TData>
    {
        try
        {
            if (format == SaveFormat.Utf8)
            {
                TinyhandSerializer.DeserializeObjectFromUtf8(span, ref data, Utf8Options);
                return true;
            }

            var options = BinaryOptions;
            var reader = new TinyhandReader(span);
            TinyhandSerializer.DeserializeObject(ref reader, ref data, options);
            return reader.End || !options.Security.RequireCompleteInput;
        }
        catch
        {
            return false;
        }
    }

    private static TinyhandSerializerOptions RemoveLimits(TinyhandSerializerOptions options)
        => options with { Security = options.Security.WithLimits(TinyhandDeserializationLimits.Unrestricted).WithMaximumObjectGraphDepth(int.MaxValue).WithCheckAvailableStack(true), };
}
