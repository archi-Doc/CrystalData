// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrashTest;

/// <summary>
/// Terminates real processes that change data with CrystalData, and verifies the data that the next process restores.
/// </summary>
/// <remarks>
/// The program starts itself: the driver (<see cref="Driver"/>) starts, terminates, and evaluates the processes, and each of them executes one session (<see cref="Worker"/>).<br/>
/// A session writes each change to a log before and after it is made. From these logs, <see cref="Oracle"/> knows which states of the data are allowed after the termination.
/// </remarks>
public static class Program
{
    /// <summary>
    /// Runs the driver, or a session.
    /// </summary>
    /// <param name="args">The options of the driver, see <see cref="Options.Help"/>, or the arguments of a session.</param>
    /// <returns>0 if no guarantee was violated, 1 if there were violations, and 2 if the arguments are invalid.</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == Worker.Command)
        {
            return await new Worker(args).Run();
        }
        else if (args.Contains("--help"))
        {
            Console.WriteLine(Options.Help);
            return 0;
        }

        try
        {
            return await Driver.Run(Options.Parse(args));
        }
        catch (FormatException ex)
        {
            Console.WriteLine(ex.Message);
            Console.WriteLine(Options.Help);
            return 2;
        }
    }
}
