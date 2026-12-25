// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Internal;
using CrystalData.Storage;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Changes, pins, saves, and releases data at the same time while it is moved from its crystal to a storage, and some files cannot be written.<br/>
/// Verifies that no change is lost, and that the lists of the objects in memory are correct. The default duration is short; set CRYSTALDATA_STRESS_MILLISECONDS to run the test longer.
/// </summary>
public class MovedDataStressTest
{
    private const int NumberOfItems = 16;
    private const int NumberOfWorkers = 8;
    private const int FailureRate = 20; // Percent
    private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(true, 1L)]
    [InlineData(false, 1L)]
    [InlineData(false, CrystalOptions.DefaultMemoryUsageLimit)]
    public async Task ChangesAreKept(bool hasJournal, long memoryUsageLimit)
    {
        var duration = int.TryParse(Environment.GetEnvironmentVariable("CRYSTALDATA_STRESS_MILLISECONDS"), out var x) ? x : 400;
        await using var scope = new RecoveryScope
        {
            HasJournal = hasJournal,
            HasStorage = false,
            Options = new() { SaveDelay = TimeSpan.FromSeconds(1), MemoryUsageLimit = memoryUsageLimit, FilerTimeout = TimeSpan.FromMinutes(1), },
        };
        var control = await scope.Start(x => x.Add<RandomRoot>());
        var crystal = control.GetCrystal<RandomRoot>();
        var expected = new (int Value, int Child)[NumberOfItems];
        for (var i = 0; i < NumberOfItems; i++)
        {
            using (crystal.Data.Items.LockObject.EnterScope())
            {
                crystal.Data.Items.Add(new(i));
            }

            var node = new RandomNode() { Value = i, };
            node.Child.Set(new() { Value = i * 2, });
            GetPoint(i).Set(node);
            expected[i] = (i, i * 2);
        }

        await scope.Stop();
        scope.HasStorage = true;
        FailingFiler? filer = default;
        scope.Preparing = x => filer = new(x);
        control = await scope.Start(x => x.Add<RandomRoot>());
        crystal = control.GetCrystal<RandomRoot>();
        filer!.FailureRate = FailureRate;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(duration);
        var tasks = Enumerable.Range(0, NumberOfWorkers).Select(n => Task.Run(() => Change(n, new(n)), TestContext.Current.CancellationToken))
            .Append(Task.Run(() => Store(new(100)), TestContext.Current.CancellationToken))
            .Append(Task.Run(() => Store(new(101)), TestContext.Current.CancellationToken));
        await Task.WhenAll(tasks);
        filer.FailureRate = 0;

        await Check();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Timeout);
        while (FindProblem(control.StorageControl) is { } problem)
        {// The background task saves the data that could not be written.
            Assert.False(timeout.IsCancellationRequested, problem);
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        await scope.StopBackgroundTask();
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        AssertFiles(scope, crystal.Storage);
        await scope.Crash();
        scope.Preparing = default;
        control = await scope.Start(x => x.Add<RandomRoot>());
        crystal = control.GetCrystal<RandomRoot>();
        await Check();

        StoragePoint<RandomNode> GetPoint(int id)
        {
            var items = crystal.Data.Items;
            using (items.LockObject.EnterScope())
            {
                return items.IdChain.FindFirst(id)!.Point;
            }
        }

        async Task Change(int worker, Random random)
        {// Each item is changed by one worker, and read by all.
            while (!stop.IsCancellationRequested)
            {
                var id = worker + (NumberOfWorkers * random.Next(NumberOfItems / NumberOfWorkers));
                try
                {
                    switch (random.Next(6))
                    {
                        case 0:
                            Assert.Equal(expected[id].Value, (await GetPoint(id).TryGet(Timeout, default))!.Value);
                            _ = await GetPoint(random.Next(NumberOfItems)).TryGet(Timeout, default);
                            break;
                        case 1:
                            await GetPoint(id).StoreData((StoreMode)random.Next(3));
                            break;
                        case 2:
                            await GetPoint(id).PinData();
                            using (var dataScope = await GetPoint(id).TryLock(AcquisitionMode.GetOnly, Timeout))
                            {
                                dataScope.SetControlState(DataControlState.None);
                            }

                            break;
                        default:
                            using (var dataScope = await GetPoint(id).TryLock(AcquisitionMode.GetOnly, Timeout))
                            {
                                Assert.Equal(expected[id].Value, dataScope.Data!.Value);
                                using (var childScope = await dataScope.Data.Child.TryLock(AcquisitionMode.GetOnly, Timeout))
                                {
                                    Assert.Equal(expected[id].Child, childScope.Data!.Value);
                                    childScope.Data.Value++;
                                    expected[id].Child++;
                                }

                                dataScope.Data.Value++;
                                expected[id].Value++;
                            }

                            break;
                    }
                }
                catch (IOException)
                {// A file could not be written.
                }
            }
        }

        async Task Store(Random random)
        {
            while (!stop.IsCancellationRequested)
            {
                using var cancellation = new CancellationTokenSource(random.Next(1, 50));
                try
                {
                    await (random.Next(4) switch
                    {
                        0 => control.Store(cancellation.Token),
                        1 => control.StoreAndRelease(cancellation.Token),
                        _ => crystal.StoreData((StoreMode)random.Next(2), cancellation.Token),
                    });
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                }

                await Task.Delay(random.Next(20), TestContext.Current.CancellationToken);
            }
        }

        async Task Check()
        {
            for (var i = 0; i < NumberOfItems; i++)
            {
                var node = await GetPoint(i).TryGet(Timeout, default);
                Assert.Equal((i, expected[i]), (i, (node?.Value ?? -1, node is null ? -1 : (await node.Child.TryGet(Timeout, default))?.Value ?? -1)));
            }
        }
    }

    /// <summary>
    /// Verifies that the writes that have failed or were not necessary have left no files, neither in the list nor in the directory.
    /// </summary>
    private static void AssertFiles(RecoveryScope scope, IStorage storage)
    {
        var index = ((ICrystal<SimpleStorageData>)storage.GetType().GetField("storageCrystal", PrivateFlags)!.GetValue(storage)!).Data;
        var files = (uint[])typeof(StorageMap).GetMethod("GetReferencedFiles", PrivateFlags)!.Invoke(storage.StorageMap, [null])!;
        Assert.Empty((HashSet<uint>)typeof(SimpleStorageData).GetField("pendingFiles", PrivateFlags)!.GetValue(index)!);
        Assert.Equal(files.Order(), index.GetFileArray().Order());
        Assert.Equal(files.Select(x => x.ToString("x8")).Order(), scope.GetStorageFiles().Select(x => Path.GetFileName(Path.GetDirectoryName(x)) + Path.GetFileName(x)).Order());
        Assert.Equal(scope.GetStorageFiles().Sum(x => new FileInfo(x).Length), storage.StorageUsage);
    }

    /// <summary>
    /// Compares the lists of the objects in memory with the objects.
    /// </summary>
    /// <returns>The first difference, or <see langword="null"/>.</returns>
    private static string? FindProblem(StorageControl storageControl)
    {
        using var lockScope = ((Lock)GetField(storageControl, "lowestLockObject")!).EnterScope();
        var objects = GetList("onMemoryHead");
        var pinnedObjects = GetList("pinnedHead");
        if (objects.Count != (int)GetField(storageControl, "onMemoryCount")! || pinnedObjects.Count != (int)GetField(storageControl, "pinnedCount")!)
        {
            return $"Number of objects: {objects.Count}, {GetField(storageControl, "onMemoryCount")}, pinned: {pinnedObjects.Count}, {GetField(storageControl, "pinnedCount")}";
        }
        else if (objects.Sum(x => (long)x.Size) != storageControl.MemoryUsage)
        {
            return $"Memory usage: {objects.Sum(x => (long)x.Size)}, {storageControl.MemoryUsage}";
        }

        foreach (var map in (StorageMap[])GetField(storageControl, "storageMaps")!)
        {
            foreach (var x in (IEnumerable<StorageObject>)typeof(StorageMap).GetProperty("StorageObjects", PrivateFlags)!.GetValue(map)!)
            {
                var data = GetField(x, "data");
                if (data is not null != (objects.Contains(x) || pinnedObjects.Contains(x)))
                {
                    return $"Has data: {data is not null}, {x}";
                }
                else if ((bool)typeof(StorageObject).GetProperty("IsMoving", PrivateFlags)!.GetValue(x)! || (data is not null && (int)GetField(x, "saveQueueTime")! == 0 && !IsSaved(x, data)))
                {
                    return $"Not saved: {x}";
                }
            }
        }

        return default;

        List<StorageObject> GetList(string name)
        {
            List<StorageObject> list = new();
            var head = (StorageObject?)GetField(storageControl, name);
            for (var x = head; x is not null; x = GetField(x, "onMemoryNext") == head ? null : (StorageObject?)GetField(x, "onMemoryNext"))
            {
                list.Add(x);
            }

            return list;
        }

        static bool IsSaved(StorageObject storageObject, object data)
        {
            var (_, rentMemory) = TinyhandTypeIdentifier.TrySerializeRentMemory(storageObject.TypeIdentifier, data);
            var hash = Arc.Crypto.FarmHash.Hash64(rentMemory.Span);
            rentMemory.Return();
            return hash == ((StorageId)GetField(storageObject, "storageId0")!).Hash;
        }

        static object? GetField(object obj, string name)
            => obj.GetType().GetField(name, PrivateFlags)!.GetValue(obj);
    }

    /// <summary>
    /// Rejects some writes.
    /// </summary>
    private sealed class FailingFiler : LocalFiler
    {
        public FailingFiler(CrystalControl control)
            : base(control.Root)
            => typeof(CrystalControl).GetField("localFiler", PrivateFlags)!.SetValue(control, this);

        public int FailureRate { get; set; }

        protected override Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type != FilerWork.WorkType.Write || Random.Shared.Next(100) >= this.FailureRate)
            {
                return base.ProcessJobAsync(work, cancellationToken);
            }

            typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.FileOperationError);
            return Task.CompletedTask;
        }
    }
}
