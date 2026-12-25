// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Crypto;
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using Xunit;
using xUnitTest.CrystalDataTest;

namespace xUnitTest;

public static class TestHelper
{
    private const int DefaultNumberOfHistoryFiles = 3;

    public static async Task<ICrystal<TData>> CreateAndStartCrystal<TData>(bool addStorage = false)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var directory = $"Crystal[{RandomVault.Default.NextUInt32():x4}]";
        StorageConfiguration storageConfiguration = addStorage
            ? new SimpleStorageConfiguration(new LocalDirectoryConfiguration(Path.Combine(directory, "Storage"))) { NumberOfHistoryFiles = DefaultNumberOfHistoryFiles, }
            : EmptyStorageConfiguration.Default;

        var builder = new CrystalUnit.Builder();
        builder.ConfigureCrystal(context =>
        {
            context.SetCrystalOptions(new CrystalOptions { SupplementFile = new LocalFileConfiguration(Path.Combine(directory, "State", "Supplement")), });
            context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration(Path.Combine(directory, "Journal"))));
            context.AddCrystal<TData>(
                new(new LocalFileConfiguration(Path.Combine(directory, "Test.tinyhand")))
                {
                    SaveFormat = SaveFormat.Utf8,
                    NumberOfHistoryFiles = DefaultNumberOfHistoryFiles,
                    StorageConfiguration = storageConfiguration,
                });
        });

        var product = builder.Build();
        TinyhandSerializer.ServiceProvider = product.Context.ServiceProvider;
        var crystalControl = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        crystalControl.StorageControl.MemoryUsage.Is(0);

        var crystal = crystalControl.GetCrystal<TData>();
        var result = await crystalControl.PrepareAndLoad(false);
        result.Is(CrystalResult.Success);
        return crystal;
    }

    public static async Task<ICrystal<TData>> CreateAndStartCrystal2<TData>()
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var builder = new CrystalUnit.Builder();
        builder.ConfigureCrystal(context =>
        {
            context.SetCrystalOptions(new CrystalOptions { SupplementFile = new GlobalFileConfiguration("State/Supplement"), });
            context.SetJournal(new SimpleJournalConfiguration(new GlobalDirectoryConfiguration("Journal")));
            context.AddCrystal<TData>(
                new(new GlobalFileConfiguration("Test.tinyhand"))
                {
                    SaveFormat = SaveFormat.Utf8,
                    NumberOfHistoryFiles = DefaultNumberOfHistoryFiles,
                    StorageConfiguration = new SimpleStorageConfiguration(new GlobalDirectoryConfiguration("Storage")),
                });
        });

        builder.PostConfigure(context =>
        {
            context.SetOptions(context.GetOrCreateOptions<CrystalOptions>() with
            {
                GlobalDirectory = new LocalDirectoryConfiguration($"Crystal[{RandomVault.Default.NextUInt32():x4}]"),
            });
        });

        var product = builder.Build();
        var crystalControl = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        crystalControl.StorageControl.MemoryUsage.Is(0);

        var crystal = crystalControl.GetCrystal<TData>();
        var result = await crystalControl.PrepareAndLoad(false);
        result.Is(CrystalResult.Success);
        return crystal;
    }

    public static async Task StoreAndReleaseAndDelete(ICrystal crystal)
    {
        var crystalControl = crystal.CrystalControl;
        crystalControl.StorageControl.Rip();
        await crystalControl.StoreAndRelease();
        if (crystalControl.StorageControl.MemoryUsage > 0)
        {
            crystalControl.StorageControl.MemoryUsage.Is(0);
        }

        await crystalControl.DeleteAll();
        await crystalControl.StoreJournal(); // The deletions are recorded. Otherwise, the background task would create the directory of the journal again.

        if (crystal.CrystalControl.JournalConfiguration is SimpleJournalConfiguration journalConfiguration)
        {
            crystalControl.DeleteDirectory(journalConfiguration.DirectoryConfiguration);
        }

        var directory = Path.GetDirectoryName(crystal.CrystalConfiguration.FileConfiguration.Path);
        if (!string.IsNullOrEmpty(directory))
        {
            crystalControl.DeleteDirectory(new LocalDirectoryConfiguration(Path.Combine(directory, "State")));
            StorageHelper.ContainsAnyFile(directory).IsFalse(); // Directory is empty
            Directory.Delete(directory, true);
        }

        if (crystalControl.Options.GlobalDirectory is not EmptyDirectoryConfiguration)
        {
            crystalControl.DeleteDirectory(crystalControl.Options.GlobalDirectory);
        }
    }

    /// <summary>
    /// Saves a crystal, and removes its data from memory, so that it is loaded again.
    /// </summary>
    /// <param name="crystal">The crystal.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public static async Task Release(ICrystal crystal)
    {
        (await crystal.StoreData(StoreMode.ForceRelease)).IsTrue();
        crystal.State.Is(CrystalState.Initial);
    }

    public static async Task Load(ICrystal crystal)
    {
        (await crystal.PrepareAndLoad(false)).Is(CrystalResult.Success);
        crystal.State.Is(CrystalState.Prepared);
    }

    /// <summary>
    /// Waits until a condition is met, for example by the background task.
    /// </summary>
    /// <param name="condition">The condition, which is tested repeatedly.</param>
    /// <returns>A task that represents the asynchronous operation. It is canceled after 30 seconds.</returns>
    public static Task WaitUntil(Func<bool> condition)
        => WaitUntil(() => Task.FromResult(condition()));

    public static async Task WaitUntil(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    public static StoragePoint<RandomNode> GetPoint(RandomRoot root, int id)
        => root.Items.IdChain.FindFirst(id)!.Point;

    public static async Task SetValue(StoragePoint<RandomNode> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.Value = value;
    }

    public static async Task SetValue(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }

    /// <summary>
    /// Changes one byte of a file.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    public static void Damage(string path)
    {
        var data = File.ReadAllBytes(path);
        data[data.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, data);
    }

    /// <summary>
    /// Renames a directory. Another program, such as a virus scanner, can use the new files for a moment.
    /// </summary>
    /// <param name="source">The path of the directory.</param>
    /// <param name="destination">The new path. A directory with this path is deleted.</param>
    public static void MoveDirectory(string source, string destination)
    {
        for (var i = 0; true; i++)
        {
            try
            {
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, true);
                }

                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 200)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Prevents a file from being changed. It can still be read.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>An object that allows changes again when it is disposed.</returns>
    public static IDisposable ProtectFile(string path)
        => new ProtectedFile(path);

    public static void TryDeleteDirectory(string path)
    {// Best effort: after a failed assertion, files may still be in use, and the original failure should be reported.
        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static bool ByteArrayEquals(byte[]? array1, byte[]? array2, int length)
    {
        if (array1 == null || array2 == null)
        {
            return false;
        }
        else if (array1.Length < length || array2.Length < length)
        {
            return false;
        }

        for (var n = 0; n < length; n++)
        {
            if (array1[n] != array2[n])
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ProtectedFile : IDisposable
    {
        private readonly string path;

        public ProtectedFile(string path)
        {
            this.path = path;
            File.SetAttributes(path, FileAttributes.ReadOnly);
        }

        public void Dispose()
            => File.SetAttributes(this.path, FileAttributes.Normal);
    }
}
