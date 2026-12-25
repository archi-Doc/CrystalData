// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CrashTest;

/// <summary>
/// Tests several configurations at the same time, and shows the results.
/// </summary>
public static partial class Driver
{
    private static readonly Lock LockObject = new();

    /// <summary>
    /// Runs the test.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <returns>0 if no guarantee was violated; otherwise, 1.</returns>
    /// <exception cref="FormatException">The output directory cannot be created.</exception>
    public static async Task<int> Run(Options options)
    {
        if (OperatingSystem.IsWindows())
        {// The processes that are started inherit it: Windows Error Reporting would delay their termination.
            SetErrorMode(0x0001 | 0x0002);
        }

        var directory = Path.Combine(options.Output, $"CrystalData-CrashTest-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FormatException($"The output directory cannot be created: {ex.Message}");
        }

        Print($"{options.Configurations.Count} configurations, {options.Rounds} sessions each, data: {directory}");
        var stopwatch = Stopwatch.StartNew();
        var tests = options.Configurations.Select((x, i) => new ConfigurationTest(options, x, i, directory)).ToArray();
        await Parallel.ForEachAsync(tests, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, }, async (x, _) =>
        {
            await x.Run();
            Print(x.GetSummary());
        });

        var violations = tests.Sum(x => x.NumberOfViolations);
        PrintDetails(options, tests.SelectMany(x => x.Oracles).ToArray());
        Print($"{tests.Sum(x => x.NumberOfTerminations)} terminated processes, {violations} violations, {stopwatch.Elapsed.TotalSeconds:F0} s");
        if (violations == 0 && !options.Keep)
        {
            DeleteDirectory(directory);
        }
        else
        {
            Print($"The data is kept: {directory}");
        }

        return violations == 0 ? 0 : 1;
    }

    /// <summary>
    /// Writes a text to the console.
    /// </summary>
    /// <param name="text">The text.</param>
    public static void Print(string text)
    {
        using (LockObject.EnterScope())
        {
            Console.WriteLine(text);
        }
    }

    /// <summary>
    /// Deletes a directory. The files of a process that has just been terminated can still be in use for a short time.
    /// </summary>
    /// <param name="directory">The directory.</param>
    public static void DeleteDirectory(string directory)
    {
        for (var i = 0; i < 20 && Directory.Exists(directory); i++)
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void PrintDetails(Options options, Oracle[] oracles)
    {
        foreach (var x in oracles.SelectMany(x => x.Losses).GroupBy(x => x.Kind, x => x.Milliseconds).OrderBy(x => x.Key))
        {
            Print($"Lost changes ({x.Key}): {GetDistribution(x)} before the end");
        }

        Print($"PrepareAndLoad: {GetDistribution(oracles.SelectMany(x => x.LoadTimes))}");
        if (!options.Verbose)
        {
            return;
        }

        Print("Events:");
        foreach (var x in oracles.SelectMany(x => x.Counters).GroupBy(x => x.Key, x => x.Value).OrderBy(x => x.Key))
        {
            Print($"  {x.Sum(),8} {x.Key}");
        }

        Print("Warnings and errors in the log of the library:");
        foreach (var x in oracles.SelectMany(x => x.Messages).GroupBy(x => x.Key, x => x.Value).OrderByDescending(x => x.Sum()))
        {
            Print($"  {x.Sum(),8} {x.Key}");
        }
    }

    private static string GetDistribution(IEnumerable<double> values)
    {
        var array = values.Order().ToArray();
        return array.Length == 0 ? "none" : $"maximum {array[^1]:F0} ms, 99 % {array[array.Length * 99 / 100]:F0} ms, median {array[array.Length / 2]:F0} ms";
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);
}
