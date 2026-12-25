// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Threading;
using CrystalData;
using Tinyhand;
using ValueLink;

namespace CrashTest;

/// <summary>
/// Data whose members are always changed together: <see cref="First"/>, <see cref="Text"/>, and <see cref="Last"/> contain the same version.
/// </summary>
public interface IVersioned
{
    /// <summary>
    /// Gets or sets the version. It is changed first.
    /// </summary>
    int First { get; set; }

    /// <summary>
    /// Gets or sets a text that contains the version, see <see cref="VersionedText"/>.
    /// </summary>
    string Text { get; set; }

    /// <summary>
    /// Gets or sets the version. It is changed last.
    /// </summary>
    int Last { get; set; }
}

/// <summary>
/// Converts a version to a text with a specified length, whose content can be verified.
/// </summary>
public static class VersionedText
{
    /// <summary>
    /// The version of a text that is damaged.
    /// </summary>
    public const int Damaged = -999;

    /// <summary>
    /// Creates a text.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="length">The length of the content.</param>
    /// <returns>The text.</returns>
    public static string Create(int version, int length)
        => $"{version}:{length}:{new string(GetCharacter(version), length)}";

    /// <summary>
    /// Verifies a text.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The version, 0 for the default value, or <see cref="Damaged"/>.</returns>
    public static int GetVersion(string? text)
    {
        if (text is null)
        {
            return Damaged;
        }
        else if (text.Length == 0)
        {
            return 0;
        }

        var first = text.IndexOf(':');
        var second = first < 0 ? -1 : text.IndexOf(':', first + 1);
        if (second < 0 ||
            !int.TryParse(text.AsSpan(0, first), out var version) ||
            !int.TryParse(text.AsSpan(first + 1, second - first - 1), out var length) ||
            text.Length != second + 1 + length ||
            text.AsSpan(second + 1).ContainsAnyExcept(GetCharacter(version)))
        {
            return Damaged;
        }

        return version;
    }

    private static char GetCharacter(int version)
        => (char)('a' + (version % 26));
}

#pragma warning disable SA1600 // Elements should be documented

/// <summary>A crystal with members.</summary>
[TinyhandObject(Structural = true, LockMemberName = nameof(lockObject))]
public partial class PlainData
{
    private readonly Lock lockObject = new();

    [Key(0)]
    public partial int First { get; private set; }

    [Key(1)]
    public partial string Text { get; private set; } = string.Empty;

    [Key(2)]
    public partial int Last { get; private set; }

    public void Set(int version, int length)
    {
        using (this.lockObject.EnterScope())
        {
            this.First = version;
            this.Text = VersionedText.Create(version, length);
            this.Last = version;
        }
    }

    public string Get()
    {
        using (this.lockObject.EnterScope())
        {
            return Target.ToState(this.First, this.Text, this.Last);
        }
    }
}

/// <summary>The same as <see cref="PlainData"/>, saved in the other format. Each type can be registered once.</summary>
[TinyhandObject(Structural = true, LockMemberName = nameof(lockObject))]
public partial class OtherFormatData
{
    private readonly Lock lockObject = new();

    [Key(0)]
    public partial int First { get; private set; }

    [Key(1)]
    public partial string Text { get; private set; } = string.Empty;

    [Key(2)]
    public partial int Last { get; private set; }

    public void Set(int version, int length)
    {
        using (this.lockObject.EnterScope())
        {
            this.First = version;
            this.Text = VersionedText.Create(version, length);
            this.Last = version;
        }
    }

    public string Get()
    {
        using (this.lockObject.EnterScope())
        {
            return Target.ToState(this.First, this.Text, this.Last);
        }
    }
}

/// <summary>A crystal that is created at run time.</summary>
[TinyhandObject(Structural = true, LockMemberName = nameof(lockObject))]
public partial class RunTimeData
{
    private readonly Lock lockObject = new();

    [Key(0)]
    public partial int First { get; private set; }

    [Key(1)]
    public partial string Text { get; private set; } = string.Empty;

    [Key(2)]
    public partial int Last { get; private set; }

    public void Set(int version, int length)
    {
        using (this.lockObject.EnterScope())
        {
            this.First = version;
            this.Text = VersionedText.Create(version, length);
            this.Last = version;
        }
    }

    public string Get()
    {
        using (this.lockObject.EnterScope())
        {
            return Target.ToState(this.First, this.Text, this.Last);
        }
    }
}

/// <summary>A crystal whose type is not structural, so its changes are not recorded in the journal.</summary>
[TinyhandObject(LockMemberName = nameof(lockObject))]
public partial class UnrecordedData
{
    private readonly Lock lockObject = new();

    [Key(0)]
    private int first;

    [Key(1)]
    private string text = string.Empty;

    [Key(2)]
    private int last;

    public void Set(int version, int length)
    {
        using (this.lockObject.EnterScope())
        {
            this.first = version;
            this.text = VersionedText.Create(version, length);
            this.last = version;
        }
    }

    public string Get()
    {
        using (this.lockObject.EnterScope())
        {
            return Target.ToState(this.first, this.text, this.last);
        }
    }
}

/// <summary>The data of a storage point.</summary>
[TinyhandObject(Structural = true)]
public partial class Content : IVersioned
{
    [Key(0)]
    public partial int First { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;

    [Key(2)]
    public partial int Last { get; set; }
}

/// <summary>The data of a storage point that contains another one.</summary>
[TinyhandObject(Structural = true)]
public partial class Folder : IVersioned
{
    [Key(0)]
    public partial int First { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;

    [Key(2)]
    public partial int Last { get; set; }

    [Key(3)]
    public partial StoragePoint<Content> Child { get; set; } = new();
}

/// <summary>An object of a collection that is a crystal. It contains a storage point.</summary>
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class Item : IVersioned
{
    [Key(0)]
    [Link(Primary = true, Unique = true, Type = ChainType.Ordered)]
    public partial int Id { get; set; }

    [Key(1)]
    public partial int First { get; set; }

    [Key(2)]
    public partial string Text { get; set; } = string.Empty;

    [Key(3)]
    public partial int Last { get; set; }

    [Key(4)]
    public partial StoragePoint<Content> Point { get; set; } = new();
}

/// <summary>A record whose members are changed by a commit.</summary>
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record CommittedRecord
{
    public CommittedRecord()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "First")]
    private int first;

    [Key(2, PropertyName = "Text")]
    private string text = string.Empty;

    [Key(3, PropertyName = "Last")]
    private int last;
}

/// <summary>A storage point with an identifier, in a collection that is a crystal.</summary>
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.ReadCommitted)]
public partial class NumberedPoint : StoragePoint<Content>
{
    [Key(1)]
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered)]
    public int Id { get; private set; }
}

/// <summary>A crystal with storage points of different kinds.</summary>
[TinyhandObject(Structural = true, LockMemberName = nameof(semaphore))]
public partial class Holder
{
    private readonly SemaphoreLock semaphore = new();

    [Key(0)]
    public partial StoragePoint<Content> Small { get; set; } = new();

    [Key(1)]
    public partial StoragePoint<Content> Large { get; set; } = new();

    [Key(2)]
    public partial StoragePoint<string> Text { get; set; } = new();

    [Key(3)]
    public partial StoragePoint<Folder> Folder { get; set; } = new();

    [Key(4)]
    public partial StoragePoint<CommittedRecord.GoshujinClass> Records { get; set; } = new();
}

/// <summary>A crystal that is created at run time, and has its own storage.</summary>
[TinyhandObject(Structural = true, LockMemberName = nameof(semaphore))]
public partial class RunTimeHolder
{
    private readonly SemaphoreLock semaphore = new();

    [Key(0)]
    public partial StoragePoint<Content> Point { get; set; } = new();
}
