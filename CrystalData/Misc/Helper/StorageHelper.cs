// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

namespace CrystalData;

/// <summary>
/// Contains constants for sizes, and methods for paths, sizes, and directories.
/// </summary>
public static partial class StorageHelper
{
    /// <summary>
    /// The slash: <c>/</c>.
    /// </summary>
    public const char Slash = '/';

    /// <summary>
    /// The backslash: <c>\</c>.
    /// </summary>
    public const char Backslash = '\\';

    /// <summary>
    /// The colon: <c>:</c>.
    /// </summary>
    public const char Colon = ':';

    /// <summary>
    /// The slash as a string.
    /// </summary>
    public const string SlashString = "/";

    /// <summary>
    /// The backslash as a string.
    /// </summary>
    public const string BackslashString = "\\";

    /// <summary>
    /// The colon as a string.
    /// </summary>
    public const string ColonString = ":";

    /// <summary>
    /// The number of bytes in 1 MB (1,048,576), for example for <c>MemoryUsageLimit = 500 * StorageHelper.Megabytes</c>.
    /// </summary>
    public const long Megabytes = 1024 * 1024;

    /// <summary>
    /// The number of bytes in 1 GB (1,073,741,824), for example for <c>MemoryUsageLimit = 2 * StorageHelper.Gigabytes</c>.
    /// </summary>
    public const long Gigabytes = 1024 * 1024 * 1024;

    /// <summary>
    /// Converts a size to a short text, for example <c>999B</c>, <c>1.5K</c>, or <c>20M</c>. The units are powers of 1000.
    /// </summary>
    /// <param name="size">The size in bytes.</param>
    /// <returns>The text.</returns>
    public static string FormatByteSize(long size)
    {
        // MaxValue = 9_223_372_036_854_775_807
        // B, K, M, G, T, P, E

        if (size < 1000)
        {
            return $"{size}B";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}K";
        }

        size /= 10;
        if (size < 1000)
        {
            return $"{size}K";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}M";
        }

        size /= 10;
        if (size < 1000)
        {
            return $"{size}M";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}G";
        }

        size /= 10;
        if (size < 1000)
        {
            return $"{size}G";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}T";
        }

        size /= 10;
        if (size < 1000)
        {
            return $"{size}T";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}P";
        }

        size /= 10;
        if (size < 1000)
        {
            return $"{size}P";
        }

        size /= 100;
        if (size < 100)
        {
            return $"{size / 10}.{size % 10}E";
        }

        size /= 10;
        return $"{size}E";
    }

    /// <summary>
    /// Determines whether a path ends with a text. A slash and a backslash are equal.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="value">The text to compare with the end of the path. The comparison is case-sensitive.</param>
    /// <returns><see langword="true"/> if the path ends with the text; otherwise, <see langword="false"/>.</returns>
    public static bool EndsWithSlashInsensitive(string path, string value)
    {
        if (path.Length < value.Length)
        {
            return false;
        }

        var pathSpan = path.AsSpan(path.Length - value.Length);
        var valueSpan = value.AsSpan();
        for (var i = valueSpan.Length - 1; i >= 0; i--)
        {
            if (pathSpan[i] == Slash || pathSpan[i] == Backslash)
            {
                if (valueSpan[i] == Slash || valueSpan[i] == Backslash)
                {
                    continue;
                }
                else
                {
                    return false;
                }
            }
            else if (pathSpan[i] != valueSpan[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Removes the root of a path, for example <c>C:\</c>.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The path without its root, or the same path if it is relative.</returns>
    public static string GetPathWithoutRoot(string path)
    {
        if (!Path.IsPathRooted(path))
        {
            return path;
        }

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return path;
        }

        return path.Substring(root.Length);
    }

    /// <summary>
    /// Splits a path at the last slash or backslash.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The directory without the separator at the end (a root directory keeps it), and the file name. The directory is empty if the path has no separator.</returns>
    public static (string Directory, string File) PathToDirectoryAndFile(string path)
    {
        var span = path.AsSpan();
        for (var i = span.Length - 1; i >= 0; i--)
        {
            if (span[i] == Slash || span[i] == Backslash)
            {
                var rootLength = Path.GetPathRoot(path)?.Length ?? 0;
                var directoryLength = Math.Max(i, rootLength);
                return (span[..directoryLength].ToString(), span[(i + 1)..].ToString());
            }
        }

        return (string.Empty, path);
    }

    /// <summary>
    /// Combines two paths with a backslash, see <see cref="CombineWith(char, string, string)"/>.
    /// </summary>
    /// <param name="path1">The first path.</param>
    /// <param name="path2">The second path.</param>
    /// <returns>The combined path.</returns>
    public static string CombineWithBackslash(string path1, string path2)
        => CombineWith(Backslash, path1, path2);

    /// <summary>
    /// Combines two paths with a slash, see <see cref="CombineWith(char, string, string)"/>.
    /// </summary>
    /// <param name="path1">The first path.</param>
    /// <param name="path2">The second path.</param>
    /// <returns>The combined path.</returns>
    public static string CombineWithSlash(string path1, string path2)
        => CombineWith(Slash, path1, path2);

    /// <summary>
    /// Combines two paths, so that there is exactly one separator between them.
    /// </summary>
    /// <param name="separator">The separator that is added if neither path has one at this place.</param>
    /// <param name="path1">The first path.</param>
    /// <param name="path2">The second path. It is always added to the first one, even if it starts with a separator.</param>
    /// <returns>The combined path, or the other path if one of them is empty.</returns>
    public static string CombineWith(char separator, string path1, string path2)
    {
        var omitLast1 = false;
        if (path1.Length > 0)
        {
            if (IsSeparator(path1[path1.Length - 1]))
            {
                omitLast1 = true;
            }
        }
        else
        {
            return path2;
        }

        var omitFirst2 = false;
        if (path2.Length > 0)
        {
            if (IsSeparator(path2[0]))
            {
                omitFirst2 = true;
            }
        }
        else
        {
            return path1;
        }

        if (omitLast1)
        {
            if (omitFirst2)
            {// path1/ + /path2
                return string.Concat(path1, path2.AsSpan(1));
            }
            else
            {// path1/ + path2
                return path1 + path2;
            }
        }
        else
        {
            if (omitFirst2)
            {// path1 + /path2
                return path1 + path2;
            }
            else
            {// path1 + path2
                return path1 + separator + path2;
            }
        }
    }

    /// <summary>
    /// Determines whether a path ends with a slash or a backslash.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> if the path ends with a slash or a backslash; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EndsWithSlashOrBackslash(string path)
        => path.EndsWith(Slash) || path.EndsWith(Backslash);

    /// <summary>
    /// Determines whether a character is a slash, a backslash, or a colon.
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> if the character is a separator; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSeparator(char c)
        => c == Slash || c == Backslash || c == Colon;

    /// <summary>
    /// Determines whether files can be created in a directory, by creating a temporary file.
    /// </summary>
    /// <param name="directory">The path of an existing directory.</param>
    /// <returns><see langword="true"/> if a file can be created; otherwise, <see langword="false"/>.</returns>
    public static bool IsDirectoryWritable(string directory)
    {
        try
        {
            using (var fs = File.Create(Path.Combine(directory, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Determines whether a directory or one of its subdirectories contains a file.
    /// </summary>
    /// <param name="path">The path of an existing directory.</param>
    /// <returns><see langword="true"/> if there is a file, or if an entry cannot be accessed; otherwise, <see langword="false"/>.</returns>
    /// <remarks>Links to other directories, such as symbolic links and junctions, are ignored.</remarks>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    public static bool ContainsAnyFile(string path)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            FileAttributes attr;
            try
            {
                attr = File.GetAttributes(entry);
            }
            catch
            {
                return true;
            }

            if ((attr & FileAttributes.Directory) == 0)
            {// Not directory
                return true;
            }

            if ((attr & FileAttributes.ReparsePoint) != 0)
            {// Skip reparse points (e.g., symlinks, junctions)
                continue;
            }

            if (ContainsAnyFile(entry))
            {
                return true;
            }
        }

        return false;
    }
}
