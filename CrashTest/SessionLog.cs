// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Text;

namespace CrashTest;

/// <summary>
/// The log of one session. Each line is written by one system call, so it survives the termination of the process.
/// </summary>
/// <remarks>A line contains the time in microseconds, a code (see the constants), and values that are separated by spaces.</remarks>
public static class SessionLog
{
#pragma warning disable SA1600 // Elements should be documented
    public const string Phase = ">"; // name
    public const string Loaded = "l"; // result of PrepareAndLoad, whether the previous shutdown was clean, milliseconds
    public const string Observed = "D"; // key, state: the restored data
    public const string ChangeStarted = "B"; // key, version, length of the text
    public const string ChangeCompleted = "C"; // key
    public const string ChangeCanceled = "A"; // key: nothing was changed
    public const string DeletionStarted = "X"; // key
    public const string DeletionCompleted = "Y"; // key
    public const string DeletionCanceled = "Z"; // key: nothing was changed
    public const string StoreStarted = "S"; // id: CrystalControl.Store() or StoreAndRelease()
    public const string StoreCompleted = "s"; // id
    public const string StoreDataStarted = "Q"; // id, unit: StoreData() of one crystal
    public const string StoreDataCompleted = "q"; // id
    public const string RipStarted = "R"; // StoreAndRip()
    public const string RipCompleted = "r";
    public const string Error = "E"; // message: a violation that the session has found
    public const string Message = "!"; // level, source, message: a warning or an error in the log of CrystalData
    public const string Information = "i"; // level, source, message
    public const string FileOperation = "f"; // type, path, length, result
    public const string Terminated = "F"; // phase, file operation (optional): the process terminates itself
    public const string Memory = "M"; // bytes and files of the journal in memory; written every 500 ms
    public const string Storage = "O"; // files of the storages
    public const string Inconsistent = "INCONSISTENT"; // In the line of Storage: files and metadata do not match.
#pragma warning restore SA1600 // Elements should be documented

    private static readonly Lock LockObject = new();
    private static FileStream stream = default!;

    /// <summary>
    /// Gets the time in microseconds. All processes use the same clock.
    /// </summary>
    public static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);

    /// <summary>
    /// Creates the file. Call it before the other methods.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    public static void Open(string path)
        => stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 0);

    /// <summary>
    /// Writes a line.
    /// </summary>
    /// <param name="code">The code.</param>
    /// <param name="text">The values.</param>
    public static void Write(string code, string text = "")
    {
        using (LockObject.EnterScope())
        {
            stream.Write(Encoding.UTF8.GetBytes($"{Now} {code} {text.ReplaceLineEndings(" // ")}\n"));
        }
    }
}
