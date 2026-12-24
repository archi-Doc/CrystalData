// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.UserInterface;

/// <summary>
/// The answer to a question with two choices, see <see cref="ICrystalDataQuery.LoadBackup(string)"/>.
/// </summary>
public enum YesOrNo
{
    /// <summary>
    /// There is no answer, for example because the input has ended.
    /// </summary>
    Invalid,

    /// <summary>
    /// Yes.
    /// </summary>
    Yes,

    /// <summary>
    /// No.
    /// </summary>
    No,
}

/// <summary>
/// The answer to a question that can be asked repeatedly.
/// </summary>
public enum YesOrNoOrYesToAll
{
    /// <summary>
    /// There is no answer, for example because the input has ended.
    /// </summary>
    Invalid,

    /// <summary>
    /// Yes.
    /// </summary>
    Yes,

    /// <summary>
    /// No.
    /// </summary>
    No,

    /// <summary>
    /// Yes, also to all following questions.
    /// </summary>
    YesToAll,
}

internal static class UserInterfaceHelper
{
    public static AbortOrContinue ToAbortOrContinue(this YesOrNo yesOrNo)
        => yesOrNo == YesOrNo.Yes ? AbortOrContinue.Continue : AbortOrContinue.Abort;

    /// <summary>
    /// Removes control characters and leading white-space and trailing white-space.
    /// </summary>
    /// <param name="input">The input string.</param>
    /// <returns>The result.</returns>
    public static string CleanupInput(this string input)
    {
        const int MaxStackLength = 256; // The input can be arbitrarily long (e.g. redirected), so it is not always allocated on the stack.
        var span = input.AsSpan();
        Span<char> dest = input.Length <= MaxStackLength ? stackalloc char[input.Length] : new char[input.Length];

        // Remove control characters.
        var destLength = 0;
        foreach (var x in span)
        {
            if (!char.IsControl(x))
            {
                dest[destLength++] = x;
            }
        }

        // Leading white-space
        var start = 0;
        for (start = 0; start < destLength; start++)
        {
            if (!char.IsWhiteSpace(dest[start]))
            {
                break;
            }
        }

        // Trailing white-space
        var end = destLength - 1;
        for (; start < end; end--)
        {
            if (!char.IsWhiteSpace(dest[end]))
            {
                break;
            }
        }

        if (start == 0 && end == (input.Length - 1))
        {// Returns the original string.
            return input;
        }
        else
        {// Cleaned string.
            return dest.Slice(start, end - start + 1).ToString();
        }
    }
}
