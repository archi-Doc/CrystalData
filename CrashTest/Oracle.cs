// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text.RegularExpressions;

namespace CrashTest;

/// <summary>
/// The changes that were lost when a process ended.
/// </summary>
/// <param name="Kind">The kind of the data.</param>
/// <param name="Milliseconds">The time between the oldest lost change and the end of the process.</param>
public readonly record struct Loss(string Kind, double Milliseconds);

/// <summary>
/// Knows all changes in one data directory from the logs of the sessions, and verifies the restored states.
/// </summary>
/// <remarks>
/// A restored state is allowed if:<br/>
/// It existed. The journal records each member separately, so the first members of the last change can be restored without the others.<br/>
/// It is not older than the last completed save (<c>Store</c>, <c>StoreAndRelease</c>, <c>StoreData</c>, and <c>StoreAndRip</c>), and not older than the changes that must have been saved because of the time.<br/>
/// Later states never return after an older one has been restored.
/// </remarks>
/// <param name="configuration">The configuration.</param>
public sealed partial class Oracle(Configuration configuration)
{
    /// <summary>
    /// The interval at which a session writes a line to the log, so that a delay of the whole process is noticed (milliseconds).
    /// </summary>
    public const int ReportInterval = 500;

    private const double JournalLimit = 2_000; // The journal is saved every second.
    private const double LargeLimit = 3_500; // Data with a change that is too large for the journal is saved within about a second.
    private const string RipKey = "rip";

    #region FieldAndProperty

    /// <summary>
    /// Gets the violations.
    /// </summary>
    public List<string> Violations { get; } = new();

    /// <summary>
    /// Gets the lost changes.
    /// </summary>
    public List<Loss> Losses { get; } = new();

    /// <summary>
    /// Gets the durations of <c>PrepareAndLoad</c> in milliseconds.
    /// </summary>
    public List<double> LoadTimes { get; } = new();

    /// <summary>
    /// Gets the number of events.
    /// </summary>
    public Dictionary<string, int> Counters { get; } = new();

    /// <summary>
    /// Gets the number of warnings and errors in the log of the library.
    /// </summary>
    public Dictionary<string, int> Messages { get; } = new();

    /// <summary>
    /// Gets the maximum size of the journal in memory.
    /// </summary>
    public long MaximumJournalMemory { get; private set; }

    /// <summary>
    /// Gets the maximum number of journal files.
    /// </summary>
    public int MaximumJournalFiles { get; private set; }

    private readonly Dictionary<string, KeyHistory> histories = new();
    private readonly Dictionary<string, List<(KeyHistory History, ObjectState State)>> saves = new(); // The states that a save must contain
    private bool mustBeClean; // The previous session has completed StoreAndRip().
    private bool canBeClean; // The previous session may have written the mark of a clean shutdown, or may not have deleted it.
    private double additionalTime; // The delay of the process, because the computer was busy (milliseconds)
    private long lastReport;

    #endregion

    /// <summary>
    /// Adds an event.
    /// </summary>
    /// <param name="name">The name of the event.</param>
    public void Count(string name)
        => this.Counters[name] = this.Counters.GetValueOrDefault(name) + 1;

    /// <summary>
    /// Reports that the main directory has been deleted, so that everything is restored from the backup.
    /// </summary>
    public void LoseMainDirectory()
    {
        this.mustBeClean = false;
        this.canBeClean = true;
        this.Count("main directory lost");
    }

    /// <summary>
    /// Reads the log of a session that has ended.
    /// </summary>
    /// <param name="path">The path of the log.</param>
    /// <param name="session">The number of the session.</param>
    /// <param name="endTime">The time at which the process was terminated.</param>
    /// <returns><see langword="true"/> if the log contains the reason why the process has terminated itself.</returns>
    public bool Process(string path, int session, long endTime)
    {
        var ripSaves = this.saves.GetValueOrDefault(RipKey);
        this.saves.Clear();
        this.additionalTime = 0;
        this.lastReport = 0;
        var phase = string.Empty;
        var isLoaded = false;
        var isCompleted = false;
        var hasReason = false;
        var lines = File.ReadAllText(path).Split('\n');
        foreach (var line in lines.AsSpan(0, lines.Length - 1))
        {// The last line is empty or incomplete.
            var values = line.Split(' ', 5);
            var time = long.Parse(values[0]);
            switch (values[1])
            {
                case SessionLog.Phase:
                    phase = values[2];
                    break;
                case SessionLog.Loaded:
                    isLoaded = true;
                    if (values[2] == "Success")
                    {
                        this.LoadTimes.Add(double.Parse(values[4]));
                    }

                    this.VerifyStart(bool.Parse(values[3]), session, ripSaves);
                    break;
                case SessionLog.Observed:
                    this.Observe(this.GetHistory(values[2]), values[3], session, time);
                    break;
                case SessionLog.ChangeStarted:
                    var version = int.Parse(values[3]);
                    this.GetHistory(values[2]).States.Add(new() { Text = Target.ToState(version), Version = version, Started = time, IsLarge = int.Parse(values[4]) >= 16_000, Session = session, });
                    break;
                case SessionLog.DeletionStarted:
                    this.GetHistory(values[2]).States.Add(new() { Text = Target.None, Started = time, Session = session, });
                    break;
                case SessionLog.ChangeCompleted or SessionLog.DeletionCompleted:
                    this.GetHistory(values[2]).States[^1].Completed = time;
                    break;
                case SessionLog.ChangeCanceled or SessionLog.DeletionCanceled:
                    var states = this.GetHistory(values[2]).States;
                    states.RemoveAt(states.Count - 1);
                    break;
                case SessionLog.StoreStarted:
                    this.saves[values[2]] = this.GetCompletedStates(session);
                    break;
                case SessionLog.StoreDataStarted:
                    this.saves[values[2]] = this.GetCompletedStates(session, x => x.IsInCrystal && x.Unit == values[3]);
                    break;
                case SessionLog.RipStarted:
                    this.canBeClean = true;
                    this.saves[RipKey] = this.GetCompletedStates(session);
                    break;
                case SessionLog.StoreCompleted:
                    this.CompleteSave(values[2], "Store");
                    break;
                case SessionLog.StoreDataCompleted:
                    this.CompleteSave(values[2], "StoreData");
                    break;
                case SessionLog.RipCompleted:
                    isCompleted = true;
                    this.mustBeClean = true;
                    this.CompleteSave(RipKey, "StoreAndRip");
                    break;
                case SessionLog.Error:
                    hasReason = true;
                    this.Violations.Add($"Error: {line}");
                    break;
                case SessionLog.Message:
                    var message = NameRegex().Replace(NumberRegex().Replace(string.Join(' ', values[2..]), "#"), "...");
                    this.Messages[message] = this.Messages.GetValueOrDefault(message) + 1;
                    break;
                case SessionLog.FileOperation when line.Contains("KeepUnlistedFiles"):
                    this.Violations.Add($"The storage files are not cleaned any more: {line}");
                    break;
                case SessionLog.Terminated:
                    hasReason = true;
                    endTime = time;
                    this.Count($"terminated itself in {values[2]}");
                    break;
                case SessionLog.Memory:
                    this.UpdateAdditionalTime(time);
                    this.lastReport = time;
                    this.MaximumJournalMemory = Math.Max(this.MaximumJournalMemory, long.Parse(values[2]));
                    this.MaximumJournalFiles = Math.Max(this.MaximumJournalFiles, int.Parse(values[3]));
                    break;
            }
        }

        if (!isLoaded)
        {
            if (phase == "load")
            {// The mark of a clean shutdown may have been deleted.
                this.mustBeClean = false;
                this.canBeClean = true;
            }

            if (ripSaves is not null)
            {
                this.saves[RipKey] = ripSaves;
            }
        }

        foreach (var x in this.histories.Values)
        {
            if (x.States[^1].Session == session)
            {
                x.LastEnd = endTime;
            }
        }

        this.Count($"ended in {(phase.Length == 0 ? "start" : phase)}");
        if (!isCompleted)
        {
            this.UpdateAdditionalTime(endTime);
            this.RequireSavedStates(session, endTime);
        }

        return hasReason;
    }

    [GeneratedRegex("[0-9]+")]
    private static partial Regex NumberRegex();

    [GeneratedRegex("(?<=')[^']+(?=')|(?<=(from the journal file|been lost): ).+")]
    private static partial Regex NameRegex(); // Paths, and lists of types

    /// <summary>
    /// Finds the latest state before a change whose first members only have been restored.
    /// </summary>
    private static int FindPartialChange(KeyHistory history, string text)
    {
        if (text == Target.None)
        {
            return -1;
        }

        var members = ObjectState.ToMembers(text);
        for (var i = history.States.Count - 2; i >= 0; i--)
        {
            var (previous, next) = (history.States[i], history.States[i + 1]);
            if (next.Text == Target.None)
            {
                continue;
            }
            else if (previous.Text == Target.None && text == Target.Default)
            {
                return i;
            }

            var (previousMembers, nextMembers) = (previous.GetMembers(), next.GetMembers());
            if (members[0] == nextMembers[0] &&
                (members[1] == previousMembers[1] || members[1] == nextMembers[1]) &&
                members[2] == previousMembers[2])
            {
                return i;
            }
        }

        return -1;
    }

    private static void Require(List<(KeyHistory History, ObjectState State)> states, string reason)
    {
        foreach (var (history, state) in states)
        {
            history.Require(history.States.IndexOf(state), reason);
        }
    }

    private KeyHistory GetHistory(string key)
        => this.histories.TryGetValue(key, out var history) ? history : this.histories[key] = new(key);

    private void UpdateAdditionalTime(long time)
    {
        if (this.lastReport != 0)
        {
            this.additionalTime = Math.Max(this.additionalTime, ((time - this.lastReport) / 1000d) - ReportInterval - 20);
        }
    }

    private void VerifyStart(bool isClean, int session, List<(KeyHistory History, ObjectState State)>? ripSaves)
    {
        if (this.mustBeClean && !isClean)
        {
            this.Violations.Add("The start after a clean shutdown is not clean.");
        }
        else if (!this.canBeClean && !this.mustBeClean && isClean && session > 1)
        {
            this.Violations.Add("The start after a crash is clean.");
        }
        else if (isClean && !this.mustBeClean && ripSaves is not null)
        {// The process ended after the mark had been written, so everything must have been saved.
            Require(ripSaves, "clean start");
        }

        this.Count(isClean ? "clean start" : "recovery");
        this.mustBeClean = this.canBeClean = false; // The mark has been deleted.
    }

    /// <summary>
    /// Gets the latest completed change of each object that has been changed in the session.
    /// </summary>
    private List<(KeyHistory History, ObjectState State)> GetCompletedStates(int session, Func<KeyHistory, bool>? predicate = default)
    {
        List<(KeyHistory History, ObjectState State)> list = new();
        foreach (var x in this.histories.Values)
        {
            if (predicate?.Invoke(x) != false && x.States.FindLast(y => y.IsCompleted) is { } state && state.Session == session)
            {
                list.Add((x, state));
            }
        }

        return list;
    }

    private void CompleteSave(string id, string reason)
    {
        Require(this.saves[id], reason);
        this.Count($"{reason} completed");
    }

    /// <summary>
    /// Requires the changes that must have been saved because of the time since they were made.
    /// </summary>
    private void RequireSavedStates(int session, long endTime)
    {
        var largeChanges = this.histories.Values.SelectMany(x => x.States.Where(y => y.IsLarge && y.Session == session).Select(y => (x.Unit, State: y))).ToLookup(x => x.Unit, x => x.State);
        foreach (var x in this.histories.Values)
        {
            if (x.States[^1].Session != session)
            {// Not changed
                continue;
            }

            var isJournaled = this.IsJournaled(x);
            var limit = isJournaled ? JournalLimit : (x.IsInCrystal ? (configuration.SaveDelay * 1_000) + 3_500 : (configuration.SaveDelay * 2_000) + 5_000);
            for (var i = x.States.Count - 1; i > x.Minimum; i--)
            {
                var state = x.States[i];
                if (!state.IsCompleted || state.Session != session)
                {
                    continue;
                }

                var due = AddTime(state.Completed, limit);
                if (isJournaled)
                {// The changes after a large one can only be restored after the data has been saved.
                    foreach (var y in largeChanges[x.Unit].Concat(x.ParentUnit is { } parent ? largeChanges[parent] : []))
                    {
                        if (y.Started <= state.Completed)
                        {
                            due = Math.Max(due, AddTime(y.IsCompleted ? y.Completed : y.Started, LargeLimit));
                        }
                    }
                }

                if (due <= endTime)
                {
                    x.Require(i, isJournaled ? "journal" : "automatic save");
                    break;
                }
            }
        }

        long AddTime(long time, double milliseconds)
            => time + (long)((milliseconds + this.additionalTime) * 1_000);
    }

    private bool IsJournaled(KeyHistory history)
        => configuration.HasJournal && history.Key != KeyHistory.Unrecorded;

    private void Observe(KeyHistory history, string text, int session, long time)
    {
        var states = history.States;
        var isJournaled = this.IsJournaled(history);
        var index = states.FindLastIndex(x => x.Text == text);
        if (index < 0 || text == Target.Default)
        {
            var partialIndex = FindPartialChange(history, text);
            if (partialIndex > index)
            {
                index = partialIndex;
                this.Count(text == Target.Default ? "created without content" : "changed in part");
                if (!isJournaled)
                {// A snapshot or a storage file contains all members.
                    this.Violations.Add($"A part of a change was restored without a journal: {history.Key} {text}, {history}");
                }
            }
        }

        if (index < 0)
        {
            this.Violations.Add($"The state never existed, or was replaced with an older one before: {history.Key} {text}, {history}");
        }
        else if (index < history.Minimum)
        {
            this.Violations.Add($"Too old: {history.Key} {text} (state {index}; the next one was completed {(history.LastEnd - states[index + 1].Completed) / 1000} ms before the end), {history}");
        }

        if (index >= 0 && index + 1 < states.Count && states[index + 1].IsCompleted && states[index + 1].Session == states[^1].Session)
        {
            var next = states[index + 1];
            var isLarge = states.Skip(index + 1).Any(x => x.IsLarge) ||
                this.histories.Values.Any(x => (x.Unit == history.Unit || x.Unit == history.ParentUnit) && x.States.Any(y => y.IsLarge && y.Started <= next.Completed + 1_000_000));
            var kind = isJournaled ? (isLarge ? "journal, change of more than 16 KB" : "journal") : (history.IsInCrystal ? "no journal, crystal" : "no journal, storage point");
            this.Losses.Add(new(kind, (history.LastEnd - next.Completed) / 1000d));
        }

        this.Count("states verified");
        history.Reset(text, session, time);
    }
}
