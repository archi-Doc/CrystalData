// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Unit;
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Tinyhand.IO;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class TextFirstData
{// Text accepts the binary data of this class: the first member is a string.
    [Key(0)]
    public partial string Name { get; set; } = string.Empty;

    [Key(1)]
    public partial RecoveryData Position { get; set; } = new();

    [Key(2)]
    public partial int[] Scores { get; set; } = [];
}

[TinyhandObject]
public partial class NamedSettings
{
    [Key("Name")]
    public string Name { get; set; } = string.Empty;
}

[TinyhandObject]
public partial class SingletonSettings
{
    [Key(0)]
    public int Count { get; set; }

    [Key(1)]
    public string Level { get; set; } = string.Empty;
}

/// <summary>
/// Verifies that data is read in the format in which it was written, and that a failure does not change existing data.
/// </summary>
public class SerializeHelperTest
{
    [Fact]
    public void BinaryDataIsNotReadAsText()
    {// The result does not depend on the bytes.
        var random = new Random(1);
        for (var i = 0; i < 2_000; i++)
        {
            var source = new TextFirstData { Name = string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => (char)random.Next('a', 'z' + 1))), };
            source.Position.First = random.Next(-200, 70_000);
            source.Position.Second = random.Next(-200, 70_000);
            source.Scores = random.Next(2) == 0 ? [] : [random.Next(300), random.Next(300),];
            var (data, format) = SerializeHelper.TryDeserialize<TextFirstData>(TinyhandSerializer.SerializeObject(source), SaveFormat.Utf8, true, default);
            Assert.Equal(SaveFormat.Binary, format);
            Assert.NotNull(data);
            Assert.Equal((source.Name, source.Position.First, source.Position.Second), (data.Name, data.Position.First, data.Position.Second));
            Assert.Equal(source.Scores, data.Scores);
        }
    }

    [Theory]
    [InlineData("Name=\"a\"")]
    [InlineData("\uFEFFName=\"a\"")] // Byte order mark
    [InlineData("// \u00E9\nName=\"a\"")]
    [InlineData("\u00E9=1, Name=\"a\"")] // The first character has several bytes.
    [InlineData("\u0702=1, Name=\"a\"")] // The first byte (0xDC) is also the header of an array.
    public void TextIsRead(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var (data, format) = SerializeHelper.TryDeserialize<NamedSettings>(bytes, SaveFormat.Utf8, true, default);
        Assert.Equal((SaveFormat.Utf8, "a"), (format, data?.Name));
        (data, format) = SerializeHelper.TryDeserialize<NamedSettings>(bytes, SaveFormat.Binary, true, default);
        Assert.Equal((SaveFormat.Utf8, "a"), (format, data?.Name));
    }

    [Theory]
    [InlineData(SaveFormat.Binary)]
    [InlineData(SaveFormat.Utf8)]
    public void IncompatibleDataDoesNotChangeTheSingleton(SaveFormat hint)
    {
        var writer = TinyhandWriter.CreateFromBytePool();
        writer.WriteArrayHeader(3);
        writer.Write("Name");
        writer.Write(5); // Position is an object.
        writer.WriteNil();
        var bytes = writer.FlushAndGetArray();
        writer.Dispose();

        Assert.Null(SerializeHelper.TryDeserialize<TextFirstData>(bytes, hint, true, default).Data); // It is not read as text, either.
        var singleton = new TextFirstData { Name = "Singleton", };
        Assert.Null(SerializeHelper.TryDeserialize(bytes, hint, true, singleton).Data);
        Assert.Equal("Singleton", singleton.Name);
    }

    [Fact]
    public async Task DataIsKeptWhenTheFormatIsChangedToText()
    {
        await using var scope = new RecoveryScope { HasStorage = false, SaveFormat = SaveFormat.Binary, };
        var control = await scope.Start(x => x.Add<TextFirstData>());
        var data = control.GetCrystal<TextFirstData>().Data;
        data.Name = "Name";
        data.Position.First = 3;
        await scope.Stop();

        scope.SaveFormat = SaveFormat.Utf8;
        control = await scope.Start(x => x.Add<TextFirstData>());
        data = control.GetCrystal<TextFirstData>().Data;
        Assert.Equal(("Name", 3), (data.Name, data.Position.First));
    }

    [Fact]
    public async Task IncompatibleSnapshotDoesNotChangeTheSingletonService()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Singleton-").FullName;
        try
        {
            var configuration = new CrystalConfiguration(new LocalFileConfiguration("data/app.th")) { SaveFormat = SaveFormat.Binary, };
            var product = Build(false, context => context.AddCrystal<RecoveryData>(configuration));
            var control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            control.GetCrystal<RecoveryData>().Data.First = 5;
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            // The second member has another type, so the snapshot cannot be loaded, and new data is created.
            product = Build(true, context => context.AddCrystal<SingletonSettings>(configuration));
            control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            var data = control.GetCrystal<SingletonSettings>().Data;
            Assert.Same(product.Context.ServiceProvider.GetRequiredService<SingletonSettings>(), data);
            Assert.Equal((0, string.Empty), (data.Count, data.Level));
            data.Count = 6;
            await control.StoreAndRip(TestContext.Current.CancellationToken);

            product = Build(true, context => context.AddCrystal<SingletonSettings>(configuration));
            control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
            Assert.Equal(CrystalResult.Success, await control.PrepareAndLoad(false));
            Assert.Equal(6, product.Context.ServiceProvider.GetRequiredService<SingletonSettings>().Count);
            await control.StoreAndRip(TestContext.Current.CancellationToken);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }

        UnitProduct Build(bool isSingleton, Action<ICrystalConfigurationContext> configure)
            => new CrystalUnit.Builder().ConfigureCrystal((unitContext, context) =>
            {
                context.SetCrystalOptions(new CrystalOptions { DataDirectory = directory, });
                configure(context);
                if (isSingleton)
                {
                    unitContext.Services.AddSingleton<SingletonSettings>();
                }
            }).Build();
    }

    [Fact]
    public async Task FileIsReplacedAsAWhole()
    {
        var directory = Directory.CreateTempSubdirectory("CrystalData-Helper-").FullName;
        try
        {
            var path = Path.Combine(directory, "data.tinyhand");
            Assert.True(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 1, Level = new('a', 1_000), }, path));
            Assert.True(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 2, }, path));
            var previous = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);

            if (OperatingSystem.IsWindows())
            {// The file can be opened and truncated, but the write fails. This is also the state after a crash during the write.
                using var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                blocker.Lock(0, long.MaxValue);
                Assert.False(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 3, }, path));
            }

            // The target is a directory, or is in a missing directory.
            var other = Directory.CreateDirectory(Path.Combine(directory, "directory")).FullName;
            Assert.False(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 3, }, other));
            Assert.False(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 3, }, Path.Combine(directory, "missing", "data.tinyhand")));

            // The file is not changed, and no temporary file is left.
            Assert.Equal(new[] { path, other, }.Order(), Directory.GetFileSystemEntries(directory).Order());
            Assert.Equal(previous, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(2, SerializeHelper.TryReadAndDeserialize<SingletonSettings>(path)?.Count);
            Assert.True(await SerializeHelper.TrySerializeAndWrite(new SingletonSettings { Count = 4, }, path));
            Assert.Equal(4, SerializeHelper.TryReadAndDeserialize<SingletonSettings>(path)?.Count);
        }
        finally
        {
            TestHelper.TryDeleteDirectory(directory);
        }
    }
}

/// <summary>
/// Verifies that the default options of Tinyhand apply to the data of crystals, except for the limits.
/// </summary>
[Collection(nameof(ConsoleCollection))] // The default options are shared by the process.
public class DefaultOptionsTest
{
    [Fact]
    public void ReplacedDefaultOptionsAreUsed()
    {
        byte[] bytes = [.. TinyhandSerializer.SerializeObject(new RecoveryData { First = 1, }), 0]; // Additional data at the end
        Assert.Equal(1, Read(bytes)?.First);

        var previousOptions = TinyhandSerializer.DefaultOptions;
        TinyhandSerializer.DefaultOptions = previousOptions with { Security = previousOptions.Security.WithRequireCompleteInput(true), };
        try
        {
            Assert.Null(Read(bytes));
            Assert.Equal(1, Read(bytes[..^1])?.First);
        }
        finally
        {
            TinyhandSerializer.DefaultOptions = previousOptions;
        }

        Assert.Equal(1, Read(bytes)?.First);

        static RecoveryData? Read(byte[] bytes)
            => SerializeHelper.TryDeserialize<RecoveryData>(bytes, SaveFormat.Binary, true, default).Data;
    }
}
