// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using CrystalData;
using Tinyhand;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the messages are available in all languages.
/// </summary>
[Collection(nameof(ConsoleCollection))] // The language is shared by the process.
public class MessageTest
{
    [Fact]
    public void AllMessagesAreTranslated()
    {
        _ = new CrystalUnit.Builder().Build(); // Loads the messages.
        var english = GetIdentifiers("en").ToDictionary(x => x, HashedString.Get);
        Assert.Equal(english.Keys, GetIdentifiers("ja"));
        Assert.All(english, x => Assert.True(HashedString.TryGet(x.Key, out _)));

        var cultureName = HashedString.CurrentCultureName;
        Assert.NotEqual("ja-JP", cultureName);
        Assert.True(HashedString.TrySetCurrentCulture("ja"));
        try
        {
            foreach (var x in english)
            {
                var message = HashedString.Get(x.Key);
                Assert.Matches("[\u3040-\u30ff\u4e00-\u9fff]", message);
                Assert.Equal(GetPlaceholders(x.Value), GetPlaceholders(message));
                Assert.Contains("A", string.Format(CultureInfo.InvariantCulture, message + "{0}{1}", "A", "B"));
            }
        }
        finally
        {
            Assert.True(HashedString.TrySetCurrentCulture(cultureName));
        }
    }

    private static string[] GetPlaceholders(string message)
        => Regex.Matches(message, @"\{\d\}|\{\{|\}\}").Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Reads the identifiers in a resource. Invalid lines are ignored when it is loaded, so they must be found by the test.
    /// </summary>
    private static List<string> GetIdentifiers(string language)
    {
        using var stream = typeof(CrystalControl).Assembly.GetManifestResourceStream($"CrystalData.UserInterface.Strings.strings-{language}.tinyhand")!;
        using var reader = new StreamReader(stream);
        var identifiers = new List<string>();
        var group = string.Empty;
        while (reader.ReadLine() is { } line)
        {
            if (Regex.Match(line, @"^(\w+)=$") is { Success: true, } groupMatch)
            {
                group = groupMatch.Groups[1].Value;
            }
            else if (Regex.Match(line, "^\\s+(\\w+)\\s*=\\s*\"") is { Success: true, } match)
            {
                identifiers.Add($"{group}.{match.Groups[1].Value}");
            }
        }

        Assert.NotEmpty(identifiers);
        return identifiers;
    }
}
