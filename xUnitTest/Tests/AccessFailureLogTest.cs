// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using Arc.Unit;
using CrystalData;
using CrystalData.Supplement;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that the log contains the location that cannot be used and the data type, or the damaged file, also without <see cref="CrystalOptions.EnableFilerLogger"/>.
/// </summary>
public sealed class AccessFailureLogTest : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-AccessFailure-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryIsLogged(bool enableFilerLogger)
    {
        await File.WriteAllTextAsync(Path.Combine(this.directory, "occupied"), "file", TestContext.Current.CancellationToken);
        await this.AssertLog("occupied", new LocalFileConfiguration("occupied/data.tinyhand"), new() { EnableFilerLogger = enableFilerLogger, });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BucketWithoutKeyIsLogged(bool enableFilerLogger)
        => this.AssertLog("bucket-without-key", new S3FileConfiguration("bucket-without-key", "data"), new() { EnableFilerLogger = enableFilerLogger, }); // No request is sent.

    [Theory]
    [InlineData(0, 0, "damaged")]
    [InlineData(2, 1, "damaged")]
    [InlineData(2, 2, "damaged")]
    [InlineData(2, 2, "")]
    public async Task DamagedFileIsLogged(int numberOfHistoryFiles, int numberOfDamagedFiles, string content)
    {
        var configuration = new CrystalConfiguration(new LocalFileConfiguration("Data/Data.th")) { NumberOfHistoryFiles = numberOfHistoryFiles, };
        var (control, _) = this.Build(configuration, new());
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        for (var i = 1; i <= 2; i++)
        {
            control.GetCrystal<RecoveryData>().Data.First = i;
            await control.Store(TestContext.Current.CancellationToken);
        }

        await control.StoreAndRip(TestContext.Current.CancellationToken);
        var files = Directory.GetFiles(Path.Combine(this.directory, "Data")).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Math.Max(numberOfHistoryFiles, 1), files.Length);
        var damagedFiles = numberOfDamagedFiles == 0 ? files : files[^numberOfDamagedFiles..];
        foreach (var x in damagedFiles)
        {
            await File.WriteAllTextAsync(x, content, TestContext.Current.CancellationToken);
        }

        (control, var output) = this.Build(configuration, new());
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        Assert.Equal(damagedFiles.Length < files.Length ? 1 : 0, control.GetCrystal<RecoveryData>().Data.First);
        await control.StoreAndRip(TestContext.Current.CancellationToken);
        var messages = output.Events.Where(x => x.LogLevel == LogLevel.Error).Select(x => x.Message).ToArray();
        Assert.Equal(damagedFiles.Length, messages.Length);
        Assert.All(damagedFiles, x => Assert.Contains(messages, y => y.Contains(Path.GetFileName(x))));
    }

    [Fact]
    public async Task IncompleteBackupIsLogged()
    {
        var configuration = new CrystalConfiguration(new LocalFileConfiguration("Data/Data.th")) { NumberOfHistoryFiles = 1, BackupFileConfiguration = new LocalFileConfiguration("Backup/Data.th"), };
        var (control, _) = this.Build(configuration, new());
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        control.GetCrystal<RecoveryData>().Data.First = 1;
        await control.StoreAndRip(TestContext.Current.CancellationToken);

        // The process has ended while the backup was being written.
        File.Delete(Path.Combine(this.directory, CrystalSupplement.DefaultSupplementFileName + CrystalSupplement.RipSuffix));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(this.directory, "Backup")));
        var content = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(file, content[..^1], TestContext.Current.CancellationToken);

        (control, var output) = this.Build(configuration, new());
        Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
        Assert.Contains(output.Events, x => x.LogLevel == LogLevel.Error && x.Message.Contains(Path.GetFileName(file)));
        await control.StoreAndRip(TestContext.Current.CancellationToken);
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(Path.Combine(this.directory, "Backup"))), TestContext.Current.CancellationToken));
    }

    public void Dispose()
        => TestHelper.TryDeleteDirectory(this.directory);

    private (CrystalControl Control, LogOutput Output) Build(CrystalConfiguration configuration, CrystalOptions options)
    {
        var product = new CrystalUnit.Builder()
            .Configure(context =>
            {
                context.AddSingleton<LogOutput>();
                context.ClearLogOutputResolvers();
                context.AddLogOutputResolver(x => x.SetOutput<LogOutput>());
            })
            .ConfigureCrystal(context =>
            {
                context.SetCrystalOptions(options with { DataDirectory = this.directory, });
                context.AddCrystal<RecoveryData>(configuration);
            })
            .Build();
        var provider = product.Context.ServiceProvider;
        return (provider.GetRequiredService<CrystalControl>(), provider.GetRequiredService<LogOutput>());
    }

    private async Task AssertLog(string location, FileConfiguration configuration, CrystalOptions options)
    {
        var (control, output) = this.Build(new(configuration), options);
        try
        {
            Assert.Equal(CrystalResult.NoAccess, await control.PrepareAndLoad(false));
            AssertMessage(typeof(RecoveryData));

            Assert.Null((await control.ResolveAndPrepareAndCheckSingleFiler<AccessFailureLogTest>(configuration)).Filer);
            AssertMessage(typeof(AccessFailureLogTest));
        }
        finally
        {
            Assert.True(await control.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
        }

        void AssertMessage(Type dataType)
            => Assert.Contains(output.Events, x => x.LogLevel == LogLevel.Fatal && x.Message.Contains(location) && x.Message.Contains(dataType.FullName!));
    }

    public sealed class LogOutput : ILogOutput
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Output(LogEvent logEvent)
            => this.Events.Enqueue(logEvent);
    }
}
