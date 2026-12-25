// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CrashTest;

/// <summary>
/// Executes consecutive sessions with one configuration on the same data, and terminates most of them.
/// </summary>
/// <param name="options">The options.</param>
/// <param name="configuration">The configuration.</param>
/// <param name="number">The number of the configuration.</param>
/// <param name="directory">The directory of the test.</param>
public sealed partial class ConfigurationTest(Options options, Configuration configuration, int number, string directory)
{
    private const int NumberOfCopies = 6;
    private const int NumberOfLogs = 200;
    private const int MaximumDuration = 120_000; // A process that takes longer does not end.

    #region FieldAndProperty

    /// <summary>
    /// Gets the number of processes that were terminated, or have terminated themselves.
    /// </summary>
    public int NumberOfTerminations { get; private set; }

    /// <summary>
    /// Gets the number of violations.
    /// </summary>
    public int NumberOfViolations { get; private set; }

    /// <summary>
    /// Gets the oracles. Another one with a new directory is used after a violation.
    /// </summary>
    public List<Oracle> Oracles { get; } = new();

    private readonly Random random = new((options.Seed * 1_000) + number);
    private readonly Queue<(int Session, Dictionary<string, byte[]> Files)> copies = new(); // The files before the last sessions
    private readonly List<string> details = new();
    private Oracle oracle = default!;
    private string root = string.Empty;
    private int session;
    private int numberOfOldSessions;

    #endregion

    private enum Round
    {
        /// <summary>
        /// The process is terminated at a random time.
        /// </summary>
        Terminate,

        /// <summary>
        /// The session changes data for a short time, and ends with a clean shutdown.
        /// </summary>
        Shutdown,

        /// <summary>
        /// The session verifies the whole data, and ends with a clean shutdown.
        /// </summary>
        Verify,

        /// <summary>
        /// The session verifies the whole data, and terminates itself.
        /// </summary>
        VerifyAndTerminate,

        /// <summary>
        /// The session waits until the unlisted files have been deleted, and ends with a clean shutdown.
        /// </summary>
        DeleteFiles,
    }

    /// <summary>
    /// Executes the sessions.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task Run()
    {
        try
        {
            this.StartNewData();
            for (var i = 1; i <= options.Rounds; i++)
            {
                await this.Execute(Round.Terminate);
                if (i % 50 == 0 || i == options.Rounds)
                {
                    await this.ShutDown();
                }
            }

            if (this.NumberOfViolations == 0 && !options.Keep)
            {
                Driver.DeleteDirectory(this.root);
            }
        }
        catch (Exception ex)
        {
            this.Report([$"The test has failed: {ex}"]);
        }
    }

    /// <summary>
    /// Gets the results.
    /// </summary>
    /// <returns>The results.</returns>
    public string GetSummary()
    {
        var text = $"[{number}] {(configuration.ToString() is { Length: > 0, } name ? name : "default")}: {this.NumberOfTerminations} terminated processes, {this.NumberOfViolations} violations, journal in memory: {this.Oracles.Max(x => x.MaximumJournalMemory) / 1024} KB, {this.Oracles.Max(x => x.MaximumJournalFiles)} files";
        return options.Verbose ? string.Join($"{Environment.NewLine}    ", this.details.Prepend(text)) : text;
    }

    [GeneratedRegex("^[a-z0-9]{8}\\.[a-z0-9]{3}$")]
    private static partial Regex TemporaryFileRegex(); // The library checks whether a directory is writable with an empty file. On Linux, it can remain if the process is terminated at this moment.

    private static Dictionary<string, byte[]> ReadFiles(string directory)
        => GetDataFiles(directory).ToDictionary(x => Path.GetRelativePath(directory, x), File.ReadAllBytes);

    private static string[] GetDataFiles(string directory)
        => Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Where(x => !x.EndsWith(".log")).ToArray();

    private static async Task Wait(double milliseconds, Task exited)
    {
        if (milliseconds >= 15)
        {
            await Task.WhenAny(exited, Task.Delay((int)milliseconds));
            return;
        }

        // Task.Delay() is not precise enough.
        var timestamp = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds < milliseconds)
        {
            Thread.SpinWait(100);
        }
    }

    private void StartNewData()
    {
        this.oracle = new(configuration);
        this.Oracles.Add(this.oracle);
        this.root = Path.Combine(directory, $"{number:D2}-{this.Oracles.Count}");
        Directory.CreateDirectory(this.root);
        this.copies.Clear();
        this.session = 0;
        this.numberOfOldSessions = options.OldProgram is null ? 0 : this.random.Next(1, 12);
    }

    /// <summary>
    /// Verifies a clean shutdown, and that no files accumulate.
    /// </summary>
    private async Task ShutDown()
    {
        await this.Execute(Round.Shutdown);
        if (configuration.HasBackup && this.session > 1 && this.random.Next(2) == 0)
        {// Everything has been saved in both locations.
            Driver.DeleteDirectory(Path.Combine(this.root, "data"));
            this.oracle.LoseMainDirectory();
        }

        await this.Execute(Round.Verify);
        await this.Execute(Round.VerifyAndTerminate);
        this.AgeFiles();
        await this.Execute(Round.DeleteFiles);
        this.VerifyFiles();
        await this.Execute(Round.Verify);
    }

    /// <summary>
    /// Changes the write time of all files, as if the previous session had ended long ago. The library keeps new files.
    /// </summary>
    private void AgeFiles()
    {
        var time = DateTime.UtcNow - TimeSpan.FromDays(100);
        foreach (var x in GetDataFiles(this.root))
        {
            try
            {
                File.SetLastWriteTimeUtc(x, time);
            }
            catch (IOException)
            {// Another program (e.g. a virus scanner) uses it.
            }
        }
    }

    private void VerifyFiles()
    {
        if (this.session == 0)
        {// There was a violation, so another directory is used.
            return;
        }

        var files = GetDataFiles(this.root);
        this.details.Add($"session {this.session}: {files.Length} files, {files.Sum(x => new FileInfo(x).Length) / 1024} KB");
        foreach (var x in files.Where(x => Path.GetFileName(Path.GetDirectoryName(x)) == "files").GroupBy(x => Path.Combine(Path.GetDirectoryName(x)!, Path.GetFileName(x).Split('.')[0])))
        {
            if (x.Count() > configuration.Histories + 2)
            {
                this.Report([$"Too many snapshots: {x.Key}, {x.Count()}"]);
            }
        }

        if (files.Where(x => new FileInfo(x).Length == 0 && !TemporaryFileRegex().IsMatch(Path.GetFileName(x))).ToArray() is { Length: > 0, } empty)
        {
            this.Report([$"Empty files: {string.Join(", ", empty)}"]);
        }

        if (files.FirstOrDefault(x => Path.GetFileName(x) == "KeepUnlistedFiles.txt") is { } keep)
        {
            this.Report([$"The storage files are not cleaned any more: {keep}"]);
        }

        var line = File.ReadLines(this.GetLogPath(this.session)).LastOrDefault(x => x.Contains($" {SessionLog.Storage} "));
        if (line is null || line.Contains(SessionLog.Inconsistent))
        {
            this.Report([$"Storage files: {line ?? "not examined"}"]);
        }
        else
        {
            this.details.Add(line[(line.IndexOf(SessionLog.Storage) + 2)..]);
        }
    }

    private string GetLogPath(int session)
        => Path.Combine(this.root, $"{session:D5}.log");

    private async Task Execute(Round round)
    {
        this.session++;
        var (end, duration) = round switch
        {
            Round.Shutdown => (SessionEnd.Rip, 300),
            Round.Verify => (SessionEnd.Verify, 0),
            Round.VerifyAndTerminate => (SessionEnd.VerifyAndTerminate, 0),
            Round.DeleteFiles => (SessionEnd.Verify, 4_500),
            _ => (SessionEnd.None, 100_000),
        };
        Termination? termination = default;
        var phase = "work"; // The process is terminated some time after this phase has started.
        double delay = MaximumDuration;
        if (round == Round.Terminate)
        {
            if (this.random.Next(6) == 0)
            {
                this.AgeFiles();
            }

            (termination, phase, delay, end, duration) = this.SelectTermination();
        }

        this.copies.Enqueue((this.session, ReadFiles(this.root)));
        if (this.copies.Count > NumberOfCopies)
        {
            this.copies.Dequeue();
        }

        var log = this.GetLogPath(this.session);
        using var process = new Process { StartInfo = this.GetStartInfo(log, termination, duration, end), };
        var phaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == phase)
            {
                phaseStarted.TrySetResult();
            }
        };
        process.ErrorDataReceived += (_, e) => error.AppendLine(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var exited = process.WaitForExitAsync();
        if (phase.Length > 0 && await Task.WhenAny(phaseStarted.Task, exited, Task.Delay(MaximumDuration)) is var task && task != phaseStarted.Task && task != exited)
        {
            this.Report([$"The phase '{phase}' has not started."]);
        }

        await Wait(delay, exited);
        var endTime = SessionLog.Now;
        var isTerminated = !process.HasExited;
        if (isTerminated)
        {
            process.Kill();
        }

        await exited;
        if (isTerminated && delay >= MaximumDuration)
        {
            this.Report(["The process does not end."]);
        }

        if (isTerminated || process.ExitCode != 0)
        {
            this.NumberOfTerminations++;
        }

        this.Evaluate(log, isTerminated ? endTime : 0, process.ExitCode, error.ToString().Trim());
    }

    private (Termination? Termination, string Phase, double Delay, SessionEnd End, int Duration) SelectTermination()
    {
        var n = this.random.Next(100);
        if (n < 15)
        {// While the process is starting
            return (default, string.Empty, this.random.Next(10, 500), SessionEnd.None, 100_000);
        }
        else if (n < 32)
        {// While the data is being loaded
            return (default, "load", this.random.NextDouble() * 100, SessionEnd.None, 100_000);
        }
        else if (n < 62)
        {
            return (default, "work", this.random.Next(50, 3_500), SessionEnd.None, 100_000);
        }
        else if (n < 67)
        {
            return (default, "work", this.random.Next(4_000, 7_000), SessionEnd.None, 100_000);
        }
        else if (n < 88)
        {// At a file operation
            var (phase, maximum) = this.random.Next(3) switch { 0 => ("load", 60), 1 => ("work", 300), _ => ("rip", 50), };
            var termination = new Termination(phase, this.random.Next(1, maximum), (TerminationMoment)this.random.Next(4), this.random.Next(3) != 0);
            return phase == "rip"
                ? (termination, "work", MaximumDuration, SessionEnd.Rip, this.random.Next(50, 1_500))
                : (termination, "work", this.random.Next(500, 4_000), SessionEnd.None, 100_000);
        }
        else if (n < 95)
        {// During the shutdown
            return (default, "rip", this.random.NextDouble() * 60, SessionEnd.Rip, this.random.Next(50, 1_500));
        }
        else
        {// Not terminated
            return (default, "work", MaximumDuration, SessionEnd.Rip, this.random.Next(50, 2_000));
        }
    }

    private ProcessStartInfo GetStartInfo(string log, Termination? termination, int duration, SessionEnd end)
    {
        var program = this.session <= this.numberOfOldSessions ? options.OldProgram! : Environment.ProcessPath!;
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true, // It ends if this process ends, see Worker.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var x in Worker.GetArguments(this.root, log, this.session, this.random.Next(), configuration, termination, duration, end))
        {
            info.ArgumentList.Add(x);
        }

        return info;
    }

    private void Evaluate(string log, long endTime, int exitCode, string error)
    {
        var isTerminated = endTime != 0;
        if (!File.Exists(log))
        {
            this.oracle.Count("ended before the log was created");
            if (!isTerminated)
            {
                this.Report([$"The process ended before it created the log (exit code {exitCode}): {error}"]);
            }

            return;
        }

        if (!isTerminated)
        {// The process has terminated itself.
            endTime = File.ReadLines(log).LastOrDefault(x => x.Length > 0) is { } line && long.TryParse(line.Split(' ')[0], out var time) ? time : SessionLog.Now;
        }

        var count = this.oracle.Violations.Count;
        if (!this.oracle.Process(log, this.session, endTime) && !isTerminated && exitCode != 0)
        {
            this.oracle.Violations.Add($"The process ended unexpectedly, e.g. because of an unhandled exception (exit code {exitCode}).");
        }

        if (this.oracle.Violations.Count > count)
        {
            this.Report(error.Length == 0 ? this.oracle.Violations.Skip(count) : this.oracle.Violations.Skip(count).Append($"Standard error: {error}"));
            this.StartNewData();
        }
        else if (this.session > NumberOfLogs)
        {
            File.Delete(this.GetLogPath(this.session - NumberOfLogs));
        }
    }

    /// <summary>
    /// Shows violations, and keeps the logs and the files before the last sessions.
    /// </summary>
    private void Report(IEnumerable<string> violations)
    {
        var array = violations.ToArray();
        this.NumberOfViolations += array.Length;
        var target = Path.Combine(directory, "violations", $"{Path.GetFileName(this.root)}-{this.session}");
        Directory.CreateDirectory(target);
        foreach (var x in Directory.GetFiles(this.root, "*.log"))
        {
            File.Copy(x, Path.Combine(target, Path.GetFileName(x)), true);
        }

        foreach (var (session, files) in this.copies)
        {
            foreach (var x in files)
            {
                var path = Path.Combine(target, $"before-{session:D5}", x.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, x.Value);
            }
        }

        File.AppendAllLines(Path.Combine(target, "violations.txt"), [$"--config \"{configuration}\"", .. array]);
        var version = this.numberOfOldSessions == 0 ? string.Empty : this.session <= this.numberOfOldSessions ? " (old version)" : $" (this version since session {this.numberOfOldSessions + 1})";
        Driver.Print($"VIOLATION in configuration {number}, session {this.session}{version}, see {target}");
        foreach (var x in array.Take(6))
        {
            Driver.Print($"  {(x.Length > 1_500 ? x[..1_500] : x)}");
        }
    }
}
