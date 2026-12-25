// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class ReleaseStressRoot
{
    [Key(0, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ReleaseItem.GoshujinClass items = new();

    [Key(1, PropertyName = "Node", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReleaseNode> node = new();

    [Key(2, PropertyName = "Collection", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ReleaseItem.GoshujinClass> collection = new();
}

/// <summary>
/// Verifies that no committed change is lost while data is saved, released, pinned, and loaded at the same time.
/// </summary>
public class ReleaseStressTest
{
    private const int NumberOfItems = 4;
    private const int NumberOfTargets = 3;

    [Theory]
    [InlineData(true, false, 1L)]
    [InlineData(true, false, CrystalOptions.DefaultMemoryUsageLimit)]
    [InlineData(false, false, 1L)]
    [InlineData(true, true, 1L)]
    public async Task CommittedChangesAreKept(bool hasJournal, bool isCrashed, long memoryUsageLimit)
    {
        var duration = TimeSpan.FromMilliseconds(int.TryParse(Environment.GetEnvironmentVariable("CRYSTALDATA_STRESS_MILLISECONDS"), out var x) ? x : 700);
        await using var scope = new RecoveryScope
        {
            HasJournal = hasJournal,
            JournalSaveInterval = 1_000,
            Options = new() { SaveDelay = TimeSpan.FromSeconds(1), MemoryUsageLimit = memoryUsageLimit, FilerTimeout = TimeSpan.FromSeconds(60), TimeoutUntilForcedRelease = TimeSpan.FromMinutes(10), },
        };
        var control = await scope.Start(x => x.Add<ReleaseStressRoot>());
        var crystal = control.GetCrystal<ReleaseStressRoot>();
        var expected = new int[NumberOfTargets, NumberOfItems];
        var childValue = 0;
        var rejections = 0;
        var stopwatch = Stopwatch.StartNew();
        var cancellationToken = TestContext.Current.CancellationToken;
        List<Task> tasks = new();
        for (var i = 0; i < NumberOfTargets * NumberOfItems; i++)
        {
            var (target, id) = (i % NumberOfTargets, i / NumberOfTargets);
            tasks.Add(Task.Run(() => ChangeItem(target, id), cancellationToken));
        }

        tasks.Add(Task.Run(ChangeChild, cancellationToken));
        tasks.Add(Task.Run(Release, cancellationToken));
        tasks.Add(Task.Run(StoreAll, cancellationToken));
        await Task.WhenAll(tasks);
        await Check();
        if (isCrashed)
        {
            await scope.Crash();
        }
        else
        {
            await scope.Stop();
        }

        control = await scope.Start(x => x.Add<ReleaseStressRoot>());
        crystal = control.GetCrystal<ReleaseStressRoot>();
        await Check();
        TestContext.Current.TestOutputHelper?.WriteLine($"Rejections: {rejections}, changes: {expected.Cast<int>().Sum()}, child: {childValue}");

        async Task ChangeItem(int target, int id)
        {
            var random = new Random(target + (id * NumberOfTargets));
            while (stopwatch.Elapsed < duration || expected[target, id] == 0)
            {
                ReleaseItem.WriterClass? writer = null;
                if (target == 0)
                {
                    writer = crystal.Data.Items.TryLock(id, AcquisitionMode.GetOrCreate);
                }
                else if (target == 1)
                {
                    using var dataScope = await crystal.Data.Node.TryLock();
                    writer = dataScope.Data?.Items.TryLock(id, AcquisitionMode.GetOrCreate);
                }
                else
                {
                    using var dataScope = await crystal.Data.Collection.TryLock();
                    writer = dataScope.Data?.TryLock(id, AcquisitionMode.GetOrCreate);
                }

                if (writer is null)
                {// The collection is being released.
                    Interlocked.Increment(ref rejections);
                    await Task.Delay(1);
                    continue;
                }

                using (writer)
                {
                    Assert.Equal(expected[target, id], writer.Value);
                    writer.Value++;
                    await Task.Delay(random.Next(4));
                    Assert.NotNull(writer.Commit());
                    expected[target, id]++;
                }

                if (random.Next(3) == 0)
                {
                    await Task.Delay(random.Next(5));
                }
            }
        }

        async Task ChangeChild()
        {
            var random = new Random(1);
            while (stopwatch.Elapsed < duration || childValue == 0)
            {
                StoragePoint<RecoveryData>? point;
                using (var dataScope = await crystal.Data.Node.TryLock())
                {
                    point = dataScope.Data?.Point;
                    _ = point?.IsEnabled; // The identifier is recorded in the scope.
                }

                if (point is null)
                {
                    continue;
                }

                using (var dataScope = await point.TryLock())
                {
                    if (dataScope.IsValid)
                    {
                        Assert.Equal(childValue, dataScope.Data.First);
                        dataScope.Data.First++;
                        childValue++;
                        await Task.Delay(random.Next(30));
                    }
                }
            }
        }

        async Task Release()
        {
            var random = new Random(2);
            while (stopwatch.Elapsed < duration)
            {
                switch (random.Next(5))
                {
                    case 0:
                        await crystal.Data.Node.StoreData(StoreMode.TryRelease);
                        break;
                    case 1:
                        await crystal.Data.Collection.StoreData(StoreMode.TryRelease);
                        break;
                    case 2:
                        await crystal.StoreData(StoreMode.TryRelease, TestContext.Current.CancellationToken);
                        break;
                    default:
                        var point = crystal.Data.Node;
                        ReleaseNode pinned;
                        try
                        {
                            pinned = await point.PinData();
                        }
                        catch (InvalidOperationException) when (point.PointId == 0)
                        {// The crystal has been released before the first use of the point.
                            break;
                        }

                        await Task.Delay(random.Next(10));
                        Assert.Same(pinned, await point.TryGet());
                        using (var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, TimeSpan.FromSeconds(20)))
                        {
                            Assert.True(dataScope.IsValid);
                            Assert.Same(pinned, dataScope.Data);
                            dataScope.SetControlState(DataControlState.None);
                        }

                        break;
                }

                await Task.Delay(random.Next(20));
            }
        }

        async Task StoreAll()
        {
            var random = new Random(3);
            while (stopwatch.Elapsed < duration)
            {
                using var cancellation = new CancellationTokenSource(random.Next(1, 40));
                try
                {
                    await (random.Next(3) == 0 ? control.Store(cancellation.Token) : control.StoreAndRelease(cancellation.Token));
                }
                catch (OperationCanceledException)
                {
                }

                await Task.Delay(random.Next(30));
            }
        }

        async Task Check()
        {
            var root = crystal.Data;
            for (var id = 0; id < NumberOfItems; id++)
            {
                Assert.Equal(
                    (expected[0, id], expected[1, id], expected[2, id]),
                    (root.Items.TryGet(id)?.Value, (await root.Node.TryGet())?.Items.TryGet(id)?.Value, (await root.Collection.TryGet())?.TryGet(id)?.Value));
            }

            Assert.Equal(childValue, (await (await root.Node.TryGet())!.Point.TryGet())?.First);
        }
    }
}
