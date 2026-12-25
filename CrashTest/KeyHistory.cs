// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrashTest;

/// <summary>
/// One state of an object.
/// </summary>
public sealed class ObjectState
{
    /// <summary>
    /// Gets the state, see <see cref="Target.ToState(int, string?, int)"/>.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// Gets the version, or 0 if the object does not exist.
    /// </summary>
    public int Version { get; init; }

    /// <summary>
    /// Gets the time before the change.
    /// </summary>
    public long Started { get; init; }

    /// <summary>
    /// Gets or sets the time after the change, or <see cref="long.MaxValue"/> if the process ended before.
    /// </summary>
    public long Completed { get; set; } = long.MaxValue;

    /// <summary>
    /// Gets a value indicating whether the change was too large for the journal.
    /// </summary>
    public bool IsLarge { get; init; }

    /// <summary>
    /// Gets the session that made the change.
    /// </summary>
    public int Session { get; init; }

    /// <summary>
    /// Gets a value indicating whether the change was completed.
    /// </summary>
    public bool IsCompleted => this.Completed != long.MaxValue;

    /// <summary>
    /// Gets the version of each member.
    /// </summary>
    /// <param name="text">The state.</param>
    /// <returns>The versions of the first member, the text, and the last member.</returns>
    public static int[] ToMembers(string text)
        => text == Target.None ? [0, 0, 0] : text.Split(',').Select(int.Parse).ToArray();

    /// <summary>
    /// Gets the version of each member.
    /// </summary>
    /// <returns>The versions of the first member, the text, and the last member.</returns>
    public int[] GetMembers()
        => ToMembers(this.Text);

    /// <inheritdoc/>
    public override string ToString()
        => $"[{this.Text}{(this.IsLarge ? " large" : string.Empty)}, session {this.Session}, {this.Started / 1000}{(this.IsCompleted ? $"+{(this.Completed - this.Started) / 1000}" : " not completed")}]";
}

/// <summary>
/// The states of an object since it was verified last, and the oldest one that may be restored.
/// </summary>
/// <param name="key">The key of the object, see <see cref="Target.Key"/>.</param>
public sealed class KeyHistory(string key)
{
    /// <summary>
    /// The key of the crystal whose changes are not recorded in the journal.
    /// </summary>
    public const string Unrecorded = "unrecorded";

    /// <summary>
    /// Gets the key.
    /// </summary>
    public string Key => key;

    /// <summary>
    /// Gets a value indicating whether the object is a part of a crystal, and not of a storage point.
    /// </summary>
    public bool IsInCrystal { get; } = key.StartsWith("item:") || key.StartsWith("record:") || IsCrystal(key);

    /// <summary>
    /// Gets the name of the crystal or the storage point that contains the object. If one of its changes is too large for the journal, the later ones are also saved later.
    /// </summary>
    public string Unit { get; } = key.Split(':')[0] is var name && name is "item" or "record" or "stored-record" ? name : key;

    /// <summary>
    /// Gets the unit that contains the storage point, or <see langword="null"/>.
    /// </summary>
    public string? ParentUnit { get; } = key.StartsWith("item-point:") ? "item" : key == "child" ? "folder" : null;

    /// <summary>
    /// Gets the states. The first one was verified, or is the initial state.
    /// </summary>
    public List<ObjectState> States { get; } = [new() { Text = IsCrystal(key) ? Target.Default : Target.None, Completed = 0, }];

    /// <summary>
    /// Gets the index of the oldest state that may be restored.
    /// </summary>
    public int Minimum { get; private set; }

    /// <summary>
    /// Gets the reason why older states are not allowed.
    /// </summary>
    public string MinimumReason { get; private set; } = "initial";

    /// <summary>
    /// Gets or sets the time at which the last session that changed the object ended.
    /// </summary>
    public long LastEnd { get; set; }

    /// <summary>
    /// Requires that a state or a later one is restored.
    /// </summary>
    /// <param name="index">The index of the state.</param>
    /// <param name="reason">The reason.</param>
    public void Require(int index, string reason)
    {
        if (index > this.Minimum)
        {
            this.Minimum = index;
            this.MinimumReason = reason;
        }
    }

    /// <summary>
    /// Replaces the states with the restored one.
    /// </summary>
    /// <param name="text">The state.</param>
    /// <param name="session">The session that restored it.</param>
    /// <param name="time">The time.</param>
    public void Reset(string text, int session, long time)
    {
        this.States.Clear();
        this.States.Add(new() { Text = text, Version = ObjectState.ToMembers(text)[2], Started = time, Completed = time, Session = session, });
        this.Minimum = 0;
        this.MinimumReason = $"observed in session {session}";
    }

    /// <inheritdoc/>
    public override string ToString()
        => $"minimum {this.Minimum} ({this.MinimumReason}), {this.States.Count} states: {string.Join(' ', this.States.TakeLast(12))}";

    private static bool IsCrystal(string key)
        => key is "plain" or "other-format" or Unrecorded or "run-time";
}
