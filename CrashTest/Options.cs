// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrashTest;

/// <summary>
/// The options of the driver.
/// </summary>
public sealed record Options
{
    /// <summary>
    /// The description of the options.
    /// </summary>
    public const string Help = """
        Options:
          --rounds <number>    Sessions for each configuration (default: 50).
          --parallel <number>  Configurations that are tested at the same time (default: a quarter of the processors).
          --seed <number>      Seed of the random operations (default: 1). The time of a termination is not reproducible.
          --config <text>      Settings that differ from the default, e.g. "journal=0,backup=1". Can be repeated. Default: 14 combinations.
                               journal, limited, backup, low-memory, swap-formats, large (0 or 1),
                               histories, storage-histories, delay, threads (numbers)
          --output <path>      Directory for the data (default: the temporary directory).
          --old <path>         The same program, built with another version of the library. It executes the first sessions.
          --keep               Keeps the data even if there was no violation.
          --verbose            Shows the files of each configuration, and the messages in the logs.
          --help               Shows this text.
        """;

    /// <summary>
    /// Gets the number of sessions for each configuration.
    /// </summary>
    public int Rounds { get; init; } = 50;

    /// <summary>
    /// Gets the number of configurations that are tested at the same time.
    /// </summary>
    public int Parallel { get; init; } = Math.Max(1, Environment.ProcessorCount / 4);

    /// <summary>
    /// Gets the seed of the random operations.
    /// </summary>
    public int Seed { get; init; } = 1;

    /// <summary>
    /// Gets the configurations.
    /// </summary>
    public IReadOnlyList<Configuration> Configurations { get; init; } = Configuration.Defaults;

    /// <summary>
    /// Gets the directory in which a new directory for the data is created.
    /// </summary>
    public string Output { get; init; } = Path.GetTempPath();

    /// <summary>
    /// Gets the program that executes the first sessions, or <see langword="null"/> for this one.
    /// </summary>
    public string? OldProgram { get; init; }

    /// <summary>
    /// Gets a value indicating whether the data is kept.
    /// </summary>
    public bool Keep { get; init; }

    /// <summary>
    /// Gets a value indicating whether details are shown.
    /// </summary>
    public bool Verbose { get; init; }

    /// <summary>
    /// Reads the options from the command line.
    /// </summary>
    /// <param name="args">The arguments.</param>
    /// <returns>The options.</returns>
    /// <exception cref="FormatException">An argument is invalid.</exception>
    public static Options Parse(string[] args)
    {
        var options = new Options();
        List<Configuration> configurations = new();
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            options = name switch
            {
                "--rounds" => options with { Rounds = GetNumber(), },
                "--parallel" => options with { Parallel = GetNumber(), },
                "--seed" => options with { Seed = GetNumber(), },
                "--output" => options with { Output = GetPath(), },
                "--old" => options with { OldProgram = GetProgram(), },
                "--keep" => options with { Keep = true, },
                "--verbose" => options with { Verbose = true, },
                "--config" => AddConfiguration(),
                _ => throw new FormatException($"Unknown option: {name}"),
            };

            string GetValue()
                => ++i < args.Length ? args[i] : throw new FormatException($"A value is missing: {name}");

            int GetNumber()
                => int.TryParse(GetValue(), out var number) && number > 0 ? number : throw new FormatException($"Not a positive number: {name} {args[i]}");

            string GetPath()
                => GetValue() is { Length: > 0, } path ? Path.GetFullPath(path) : throw new FormatException($"A value is missing: {name}");

            string GetProgram()
                => GetPath() is var path && File.Exists(path) ? path : throw new FormatException($"The program does not exist: {path}");

            Options AddConfiguration()
            {
                configurations.Add(Configuration.Parse(GetValue()));
                return options with { Configurations = configurations, };
            }
        }

        return options;
    }
}
