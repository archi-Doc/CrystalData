// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
using CrystalData;
using CrystalData.UserInterface;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[CollectionDefinition(nameof(ConsoleCollection), DisableParallelization = true)]
public sealed class ConsoleCollection; // The console is shared by the process.

/// <summary>
/// Verifies the decisions that the user makes in the console while the data is being recovered.
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class ConsoleQueryTest : IDisposable
{
    private readonly TextReader consoleIn = Console.In;
    private readonly TextWriter consoleOut = Console.Out;

    [Theory]
    [InlineData("y", YesOrNo.Yes)]
    [InlineData(" YES\t", YesOrNo.Yes)]
    [InlineData("n", YesOrNo.No)]
    [InlineData("No", YesOrNo.No)]
    [InlineData("maybe\n\n \ny", YesOrNo.Yes)] // Asked again
    [InlineData("maybe", YesOrNo.Invalid)] // End of the input
    [InlineData("", YesOrNo.Invalid)]
    public async Task AnswerIsReadFromTheConsole(string input, YesOrNo expected)
    {
        var query = GetQuery();
        Console.SetIn(new StringReader(input));
        Assert.Equal(expected, await query.LoadBackup("path"));

        var expectedDecision = expected == YesOrNo.Yes ? AbortOrContinue.Continue : AbortOrContinue.Abort;
        Console.SetIn(new StringReader(input));
        Assert.Equal(expectedDecision, await query.FailedToLoad(new LocalFileConfiguration("path"), CrystalResult.FileOperationError));
        Console.SetIn(new StringReader(input));
        Assert.Equal(expectedDecision, await query.InconsistentJournal("path"));
    }

    [Fact]
    public async Task LongAnswerIsRejected()
    {
        Console.SetIn(new StringReader(new string(' ', 100_000) + "y" + new string(' ', 100_000)));
        Assert.Equal(YesOrNo.Yes, await GetQuery().LoadBackup("path"));
        Console.SetIn(new StringReader(new string('y', 100_000)));
        Assert.Equal(YesOrNo.Invalid, await GetQuery().LoadBackup("path"));
    }

    [Fact]
    public async Task OnlyConsentIsRemembered()
    {
        var query = GetQuery();
        Console.SetIn(new StringReader("n\ny\nn"));
        Assert.Equal(AbortOrContinue.Abort, await query.InconsistentJournal("a"));
        Assert.Equal(AbortOrContinue.Continue, await query.InconsistentJournal("a"));
        Assert.Equal(AbortOrContinue.Continue, await query.InconsistentJournal("b")); // Not asked
        Assert.Equal(YesOrNo.No, await query.LoadBackup("a")); // Another question
        Assert.Equal(AbortOrContinue.Continue, await query.NoSupplementFile()); // Not asked
    }

    [Theory]
    [InlineData("y", 2)]
    [InlineData("n", 1)]
    public async Task LaterBackupIsLoadedAfterConfirmation(string input, int expected)
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, HasBackup = true, NumberOfHistoryFiles = 2, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await scope.Stop();
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData));
        Assert.Equal(2, snapshots.Length);
        File.Delete(snapshots[^1]);

        Console.SetIn(new StringReader(input));
        scope.UseQuery = true;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(expected, control.GetCrystal<RecoveryData>().Data.First);

        // The decision is reflected in the saved data.
        control.GetCrystal<RecoveryData>().Data.Second = 3;
        await scope.Stop();
        scope.UseQuery = false;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(expected, control.GetCrystal<RecoveryData>().Data.First);
        Assert.Equal(3, control.GetCrystal<RecoveryData>().Data.Second);
    }

    [Theory]
    [InlineData("y", 0)]
    [InlineData("y", 1)]
    [InlineData("n", 0)]
    [InlineData("n", 1)]
    public async Task UnreadableDataIsReplacedAfterConfirmation(string input, int histories)
    {
        await using var scope = new RecoveryScope { HasStorage = false, NumberOfHistoryFiles = histories, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await scope.Stop();

        var path = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(RecoveryData)));
        Console.SetIn(new StringReader(input));
        scope.UseQuery = true;
        var isReplaced = input == "y";
        CrystalResult result;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await scope.TryStart(x => x.Add<RecoveryData>());
        }

        Assert.Equal(isReplaced ? CrystalResult.Success : CrystalResult.FileOperationError, result);
        if (isReplaced)
        {
            control = scope.ServiceProvider.GetRequiredService<CrystalControl>();
            Assert.Equal(0, control.GetCrystal<RecoveryData>().Data.First);
            control.GetCrystal<RecoveryData>().Data.Second = 2;
            await scope.Stop();
        }
        else
        {
            await scope.Crash();
        }

        scope.UseQuery = false;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(isReplaced ? (0, 2) : (1, 0), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData>().Data.Second));
    }

    [Fact]
    public async Task StorageStateIsWritten()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var storage = control.GetCrystal<RecoveryData>().Storage;
        ulong fileId = 0;
        Assert.Equal(CrystalResult.Success, await storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom(new byte[123])));

        using var writer = new StringWriter();
        Console.SetOut(writer);
        control.Dump();
        Console.SetOut(this.consoleOut);
        Assert.Contains("123", writer.ToString());
        Assert.Contains("123B", storage.ToString());
        Assert.Empty(storage.StorageMap.Dump()); // No storage points
    }

    public void Dispose()
    {
        Console.SetIn(this.consoleIn);
        Console.SetOut(this.consoleOut);
    }

    private static ICrystalDataQuery GetQuery()
        => new CrystalUnit.Builder().Build().Context.ServiceProvider.GetRequiredService<ICrystalDataQuery>();
}
