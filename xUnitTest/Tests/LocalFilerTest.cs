// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Results;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the results of file operations, including the operations that fail.
/// </summary>
public sealed class LocalFilerTest : IAsyncDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-LocalFiler-").FullName;
    private readonly LocalFiler localFiler = new(new ExecutionRoot());

    private IFiler Filer => this.localFiler;

    [Fact]
    public async Task PartOfAFileIsWrittenAndRead()
    {
        Assert.True(this.Filer.SupportsPartialWrite);
        var path = Path.Combine(this.directory, "a", "b", "data"); // The directories are created.
        Assert.Equal(CrystalResult.Success, await this.Filer.WriteAsync(path, 0, Create(1, 2, 3, 4, 5)));
        Assert.Equal(CrystalResult.Success, await this.Filer.WriteAsync(path, 1, Create(12, 13), false));
        await AssertData([1, 12, 13, 4, 5], 0, -1);
        Assert.Equal(CrystalResult.Success, await this.Filer.WriteAsync(path, 3, Create(14))); // Truncated
        await AssertData([1, 12, 13, 14], 0, -1);
        await AssertData([12, 13], 1, 2);
        await AssertData([], 4, 0);

        var result = await this.Filer.ReadAsync(path, 3, 2);
        Assert.Equal(CrystalResult.CorruptedData, result.Result); // Shorter than requested
        Assert.True(result.Data.IsEmpty);
        result.Return();

        async Task AssertData(byte[] expected, long offset, int length)
        {
            var result = await this.Filer.ReadAsync(path, offset, length);
            Assert.Equal(CrystalResult.Success, result.Result);
            Assert.Equal(expected, result.Data.Span.ToArray());
            result.Return();
        }
    }

    [Fact]
    public async Task DirectoriesAreListedAndDeleted()
    {
        foreach (var x in (string[])["a1", "a2", "b1",])
        {
            Assert.Equal(CrystalResult.Success, await this.Filer.WriteAsync(Path.Combine(this.directory, x), 0, Create(1, 2, 3)));
        }

        Directory.CreateDirectory(Path.Combine(this.directory, "a3", "nested"));
        var (result, list) = await this.Filer.TryListAsync(Path.Combine(this.directory, "a"));
        Assert.Equal(CrystalResult.Success, result);
        Assert.Equal(["a1:3", "a2:3", "a3:-1"], list.Select(x => $"{Path.GetFileName(x.Path)}:{x.Length}").Order(StringComparer.Ordinal));
        Assert.Equal(4, (await this.Filer.ListAsync(this.directory + "/")).Count);

        // Directories that contain files are deleted only recursively.
        Assert.Equal(CrystalResult.FileOperationError, await this.Filer.DeleteDirectoryAsync(this.directory, false));
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteDirectoryAsync(Path.Combine(this.directory, "a3"), false));
        Assert.Equal(3, Directory.GetFileSystemEntries(this.directory).Length);
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteDirectoryAsync(this.directory, true));
        Assert.False(Directory.Exists(this.directory));
    }

    [Fact]
    public async Task MissingPathsAreNotErrorsUnlessTheyAreRead()
    {
        var missing = Path.Combine(this.directory, "missing");
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteAsync(missing));
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteAsync(Path.Combine(missing, "file")));
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteDirectoryAsync(missing, true));
        Assert.Equal(CrystalResult.Success, await this.Filer.DeleteDirectoryAsync(missing, false));
        var (result, list) = await this.Filer.TryListAsync(missing + "/");
        Assert.Equal(CrystalResult.Success, result);
        Assert.Empty(list);
        Assert.Equal(CrystalResult.NotFound, (await this.Filer.ReadAsync(missing, 0, -1)).Result);
        Assert.Empty(Directory.GetFileSystemEntries(this.directory));
    }

    [Fact]
    public async Task FailuresAreReported()
    {
        // A directory at the path of a file
        var path = Path.Combine(this.directory, "directory");
        Directory.CreateDirectory(path);
        Assert.Equal(CrystalResult.FileOperationError, await this.Filer.WriteAsync(path, 0, Create(1)));
        Assert.Equal(CrystalResult.FileOperationError, (await this.Filer.ReadAsync(path, 0, -1)).Result);
        Assert.Equal(CrystalResult.FileOperationError, await this.Filer.DeleteAsync(path));
        Assert.True(Directory.Exists(path));

        // A file at the path of a directory
        path = Path.Combine(this.directory, "file");
        await File.WriteAllTextAsync(path, "file", TestContext.Current.CancellationToken);
        Assert.Equal(CrystalResult.FileOperationError, await this.Filer.WriteAsync(Path.Combine(path, "child"), 0, Create(1)));
        var expected = OperatingSystem.IsWindows() ? CrystalResult.FileOperationError : CrystalResult.Success; // Other systems report that the directory does not exist.
        Assert.Equal(expected, (await this.Filer.TryListAsync(path + "/")).Result);
        Assert.Equal(expected, await this.Filer.DeleteDirectoryAsync(path, false));
        Assert.Equal(expected, await this.Filer.DeleteDirectoryAsync(path, true));
        Assert.Equal("file", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SingleFilerOperatesOnOnePath()
    {
        await using var scope = new RecoveryScope { HasJournal = false, HasStorage = false, };
        var control = await scope.Start(_ => { });
        var (filer, configuration) = control.ResolveSingleFiler(new LocalFileConfiguration("single/data.bin"));
        Assert.Equal("single/data.bin", configuration.Path);
        Assert.Contains(configuration.Path, filer.ToString());
        Assert.True(filer.SupportsPartialWrite);

        var path = Path.Combine(scope.RootDirectory, "single", "data.bin");
        Assert.Equal(CrystalResult.Success, await filer.WriteAsync(0, Create(1, 2, 3)));
        Assert.Equal("AQID", await ReadFile(path));
        var result = await filer.ReadAsync(1, 2);
        Assert.Equal([2, 3], result.Data.Span.ToArray());
        result.Return();

        // The same directory, another extension
        var clone = filer.CloneWithExtension("backup");
        clone.SetTimeout(TimeSpan.FromSeconds(10));
        var clonedPath = Path.ChangeExtension(path, "backup");
        Assert.Equal(CrystalResult.Started, clone.WriteAndForget(0, Create(4)));
        await scope.WaitForFiler();
        Assert.Equal("BA==", await ReadFile(clonedPath));
        Assert.Equal(CrystalResult.Started, clone.DeleteAndForget());
        await scope.WaitForFiler();
        Assert.False(File.Exists(clonedPath));
        Assert.True(File.Exists(path));
        Assert.Equal(CrystalResult.Success, await filer.DeleteAsync());
        Assert.False(File.Exists(path));

        Assert.Equal("single/", control.ResolveSingleFiler(new LocalDirectoryConfiguration("single")).FixedConfiguration.Path);
        Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalFileConfiguration("single/data.bin"))).Filer);
        Assert.NotNull((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalDirectoryConfiguration("single"))).Filer);

        // The directory cannot be created.
        await File.WriteAllTextAsync(path, "file", TestContext.Current.CancellationToken);
        Assert.Null((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalFileConfiguration("single/data.bin/child"))).Filer);
        Assert.Null((await control.ResolveAndPrepareAndCheckSingleFiler<RecoveryData>(new LocalDirectoryConfiguration("single/data.bin"))).Filer);
        Assert.Equal(AddStorageResult.WriteError, LocalFiler.CheckDirectory(control, "single/data.bin"));
        Assert.Equal(AddStorageResult.Success, LocalFiler.CheckDirectory(control, "single/created"));
        Assert.True(Directory.Exists(Path.Combine(scope.RootDirectory, "single", "created")));
        Assert.Equal(AddStorageResult.Success, LocalFiler.CheckDirectory(control, scope.RootDirectory));

        static async Task<string> ReadFile(string path)
            => Convert.ToBase64String(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        await this.Filer.FlushAsync(true);
        this.localFiler.Dispose();
        TestHelper.TryDeleteDirectory(this.directory);
    }

    private static BytePool.RentedReadOnlyMemory Create(params byte[] data)
        => BytePool.RentedReadOnlyMemory.CreateFrom(data);
}
