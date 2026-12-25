// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class RandomRoot
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private RandomItem.GoshujinClass items = new();

    [Key(2, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RandomNode> point = new();
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class RandomItem
{
    public RandomItem()
    {
    }

    public RandomItem(int id)
    {
        this.id = id;
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Ordered)]
    private int id;

    [Key(1)]
    public partial int Value { get; set; }

    [Key(2, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RandomNode> point = new();

    [Key(3, PropertyName = "Text", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<string> text = new();
}

[TinyhandObject(Structural = true)]
public partial class RandomNode
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Child", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<RandomNode> child = new();

    [Key(2, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private RandomItem.GoshujinClass items = new();
}

/// <summary>
/// Compares the data with the recovered one after random operations.
/// </summary>
public class RandomRecoveryTest
{
    private const int NumberOfOperations = 150;
    private const int LongTextLength = 20_000; // Exceeds the maximum length of a journal record.

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(100, 2, false)]
    [InlineData(200, 3, false)]
    [InlineData(300, 1, true)]
    public async Task DataIsRecoveredAfterRandomOperations(int firstSeed, int histories, bool isStorageAdded)
    {// Set CRYSTALDATA_RANDOM_SEEDS to test more patterns, and CRYSTALDATA_RANDOM_OFFSET to start from a different one.
        var numberOfSeeds = GetVariable("CRYSTALDATA_RANDOM_SEEDS", 3);
        firstSeed += GetVariable("CRYSTALDATA_RANDOM_OFFSET", 0);
        for (var i = 0; i < numberOfSeeds; i++)
        {
            await new Session(firstSeed + i, histories, isStorageAdded).Run();
        }

        static int GetVariable(string name, int defaultValue)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out var number) ? number : defaultValue;
    }

    private sealed class Session(int seed, int histories, bool isStorageAdded)
    {
        private readonly Random random = new(seed);
        private readonly RecoveryScope scope = new()
        {
            HasStorage = !isStorageAdded,
            NumberOfHistoryFiles = histories,
            JournalCapacity = IsLimited(seed) ? 0 : null,
            JournalFileLength = IsLimited(seed) ? 4_096 : null,
        };

        private readonly List<string> operations = new();
        private CrystalControl control = default!;
        private int counter;
        private bool isJournalLost;
        private bool isExaminable; // Whether the storage files left by the previous session can be deleted.

        private ICrystal<RandomRoot> Crystal => this.control.GetCrystal<RandomRoot>();

        private bool HasLongText => seed % 2 == 0; // Long texts are not recorded in the journal until they are saved.

        private bool IsDynamic => seed % 4 >= 2; // The crystal is created after CrystalControl.PrepareAndLoad().

        private bool IsLocked => seed % 5 >= 3; // Some journal files cannot be read when the crystal is loaded.

        public async Task Run()
        {
            await using var disposable = this.scope;
            try
            {
                await this.Start();
                for (var i = 0; i < NumberOfOperations; i++)
                {
                    if (!this.scope.HasStorage && i == NumberOfOperations / 3)
                    {
                        await this.AddStorage();
                    }

                    await this.Operate();
                }

                // Unnecessary files must not be left.
                await this.Restart("Crash");
                await this.CleanStorages();
                await this.Restart("Stop");
                var numberOfPoints = await Count(this.Crystal.Data);
                await this.scope.Stop();
                if (histories == 1 && !this.isJournalLost)
                {
                    Assert.Equal(numberOfPoints, this.scope.GetStorageFiles().Length);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Seed: {seed}, Histories: {histories}, Operations: {string.Join(", ", this.operations)}", ex);
            }
        }

        private static bool IsLimited(int seed)
            => seed % 3 == 0; // Old journal files are deleted as soon as their changes have been saved.

        private static async Task<string> Describe(RandomRoot root)
        {
            var sb = new StringBuilder();
            sb.Append(root.Value);
            await DescribePoint(sb, root.Point);
            await DescribeItems(sb, root.Items);
            return sb.ToString();
        }

        private static async Task DescribePoint(StringBuilder sb, StoragePoint<RandomNode> point)
        {
            var start = sb.Length;
            if (await point.TryGet() is { } node)
            {
                sb.Append('<').Append(node.Value);
                await DescribePoint(sb, node.Child);
                await DescribeItems(sb, node.Items);
                sb.Append('>');
                if (sb.ToString(start, sb.Length - start) == "<0>")
                {// The default data may not exist after the recovery.
                    sb.Length = start;
                }
            }
        }

        private static async Task DescribeItems(StringBuilder sb, RandomItem.GoshujinClass items)
        {
            foreach (var x in items.OrderBy(x => x.Id).ToArray())
            {
                var text = await x.Text.TryGet();
                sb.Append($"[{x.Id} {x.Value} {(text?.Length > LongTextLength ? text.TrimEnd('a') + "..." : text)}");
                await DescribePoint(sb, x.Point);
                sb.Append(']');
            }
        }

        private static async Task DeletePoint(StoragePoint<RandomNode> point)
        {// Collections with IsolationLevel.Serializable do not delete the data of their items.
            if (await point.TryGet() is { } node)
            {
                await DeletePoint(node.Child);
                foreach (var x in node.Items.ToArray())
                {
                    await DeleteItem(x);
                }
            }

            await point.DeleteData();
        }

        private static async Task DeleteItem(RandomItem item)
        {
            await DeletePoint(item.Point);
            await item.Text.DeleteData();
        }

        private static async Task<int> Count(RandomRoot root)
            => await CountPoint(root.Point) + await CountItems(root.Items);

        private static async Task<int> CountPoint(StoragePoint<RandomNode> point)
            => await point.TryGet() is { } node ? 1 + await CountPoint(node.Child) + await CountItems(node.Items) : 0;

        private static async Task<int> CountItems(RandomItem.GoshujinClass items)
        {
            var count = 0;
            foreach (var x in items.ToArray())
            {
                count += await CountPoint(x.Point) + (await x.Text.TryGet() is null ? 0 : 1);
            }

            return count;
        }

        /// <summary>
        /// Adds a storage to the configuration of the crystal, so that the data of the points is moved from the snapshot to the storage.
        /// </summary>
        private async Task AddStorage()
        {
            this.operations.Add("AddStorage");
            var expected = await Describe(this.Crystal.Data);
            await this.scope.Stop();
            this.scope.HasStorage = true;
            for (var i = this.random.Next(4); i > 0; i--)
            {// Nothing is changed, so nothing can be lost, even if the latest records of the journal are lost.
                await this.Start();
                switch (this.random.Next(5))
                {
                    case 0:
                        this.operations.Add("StoreCrystal");
                        _ = this.Crystal.Data; // It may have been released. In this case, there is nothing to save.
                        Assert.Equal(CrystalResult.Success, await this.Crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                        break;
                    case 1:
                        this.operations.Add("Store");
                        await this.control.Store(TestContext.Current.CancellationToken);
                        break;
                    case 2:
                        this.operations.Add("StoreAndRelease");
                        await this.control.StoreAndRelease(TestContext.Current.CancellationToken);
                        break;
                    default:
                        await this.VisitNode(this.Crystal.Data, false, _ => Task.CompletedTask);
                        break;
                }

                var storesJournal = this.random.Next(2) == 0;
                this.operations.Add(storesJournal ? "Crash" : "CrashWithoutJournal");
                await this.scope.Crash(storesJournal);
                this.scope.AgeFiles();
                this.isJournalLost = true;
                this.isExaminable = true;
            }

            await this.Start();
            Assert.Equal(expected, await Describe(this.Crystal.Data));
        }

        private async Task CleanStorages()
        {
            this.operations.Add("Clean");
            await this.scope.CleanStorages();
            if (!this.isExaminable || File.Exists(Path.Combine(this.scope.StorageDirectory, "KeepUnlistedFiles.txt")))
            {
                return;
            }

            // The files replaced in this session are deleted after the journal has been saved.
            await this.control.StoreJournal();
            await this.scope.WaitForFiler();
            var storage = this.Crystal.Storage;
            var index = storage.GetType().GetProperty("storageData", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
            var indexedFiles = (uint[])index.GetType().GetMethod("GetFileArray")!.Invoke(index, null)!;
            var referencedFiles = (uint[])typeof(StorageMap).GetMethod("GetReferencedFiles", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(storage.StorageMap, [null])!;
            var files = this.scope.GetStorageFiles().Select(x => Convert.ToUInt32(Path.GetFileName(Path.GetDirectoryName(x)) + Path.GetFileName(x), 16)).ToHashSet();
            Assert.Empty(referencedFiles.Except(files));
            Assert.Empty(files.Except(indexedFiles).Except(referencedFiles));
        }

        private async Task Start()
        {
            while (await this.StartWithLockedJournal())
            {// The journal files are no longer locked, but the session has ended.
            }

            if (this.scope.HasStarted)
            {
                this.control = this.scope.Control;
                Assert.Equal(CrystalResult.Success, await this.control.PrepareAndLoad(false));
            }
            else
            {
                this.control = await this.scope.Start(this.Register);
            }

            if (this.IsDynamic)
            {
                var crystal = this.control.GetOrCreateCrystal<RandomRoot>(this.scope.GetConfiguration<RandomRoot>());
                Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
            }
        }

        private void Register(RecoveryScope.Registration registration)
        {
            if (!this.IsDynamic)
            {
                registration.Add<RandomRoot>();
            }
        }

        /// <summary>
        /// Loads the data while some journal files cannot be read, and saves or terminates the session.
        /// </summary>
        /// <returns><see langword="true"/> if the session has been terminated, and another one can be started.</returns>
        private async Task<bool> StartWithLockedJournal()
        {
            if (!this.IsLocked || !Directory.Exists(this.scope.JournalDirectory) || this.random.Next(3) == 0)
            {
                return false;
            }

            var files = Directory.GetFiles(this.scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
            var rate = this.random.Next(1, 4);
            var locks = files.Where(x => this.random.Next(rate) == 0).Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
            this.operations.Add($"Lock({locks.Length}/{files.Length})");
            var isTerminated = false;
            try
            {
                var result = await this.scope.TryStart(this.Register);
                var control = this.scope.Control;
                ICrystal<RandomRoot>? crystal = default;
                if (result == CrystalResult.Success)
                {
                    crystal = control.GetOrCreateCrystal<RandomRoot>(this.scope.GetConfiguration<RandomRoot>());
                    result = await crystal.PrepareAndLoad(false);
                }
                else if (!this.IsDynamic)
                {
                    crystal = control.GetCrystal<RandomRoot>();
                }

                this.operations.Add(result.ToString());
                Assert.True(result is CrystalResult.Success or CrystalResult.FileOperationError);
                if (result != CrystalResult.Success && crystal is not null && this.random.Next(2) == 0)
                {
                    Assert.Throws<IOException>(() => crystal.Data);
                }

                switch (this.random.Next(6))
                {
                    case 0:
                        this.operations.Add("Store");
                        await control.Store(TestContext.Current.CancellationToken);
                        break;
                    case 1:
                        this.operations.Add("StoreAndRelease");
                        await control.StoreAndRelease(TestContext.Current.CancellationToken);
                        break;
                    case 2:
                        this.operations.Add("StoreJournal");
                        await control.StoreJournal();
                        break;
                    case 3 when result != CrystalResult.Success:
                        this.operations.Add("Stop");
                        await this.scope.Stop(false);
                        isTerminated = true;
                        break;
                }
            }
            finally
            {
                Array.ForEach(locks, x => x.Dispose());
            }

            if (!isTerminated && this.random.Next(3) == 0)
            {
                this.operations.Add("Crash");
                await this.scope.Crash(false);
                isTerminated = true;
            }

            return isTerminated;
        }

        private async Task Operate()
        {
            var root = this.Crystal.Data;
            var n = this.random.Next(100);
            if (!this.scope.HasStorage && (n is >= 80 and < 87 || n >= 95))
            {// There are no storage files, and changes of the data in the points are not recorded.
                if (n >= 98)
                {
                    await this.Restart("Stop");
                }

                return;
            }

            if (n < 8)
            {
                this.operations.Add("Value");
                root.Value = ++this.counter;
            }
            else if (n < 40)
            {
                await this.VisitNode(root, true, x =>
                {
                    x.Value = ++this.counter;
                    return Task.CompletedTask;
                });
            }
            else if (n < 50)
            {
                if (this.random.Next(2) == 0)
                {
                    this.AddItem(root.Items);
                }
                else
                {
                    await this.VisitNode(root, true, x =>
                    {
                        this.AddItem(x.Items);
                        return Task.CompletedTask;
                    });
                }
            }
            else if (n < 58)
            {// Text
                if (this.GetItem(root.Items) is { } item)
                {
                    var isLong = this.HasLongText && this.random.Next(8) == 0;
                    this.operations.Add(isLong ? $"LongText({item.Id})" : $"Text({item.Id})");
                    item.Text.Set((++this.counter).ToString() + (isLong ? new string('a', LongTextLength) : string.Empty));
                    if (isLong)
                    {
                        Assert.True(await item.Text.StoreData(StoreMode.StoreOnly));
                    }
                }
            }
            else if (n < 62)
            {// Item value
                if (this.GetItem(root.Items) is { } item)
                {
                    this.operations.Add($"ItemValue({item.Id})");
                    using (root.Items.LockObject.EnterScope())
                    {
                        item.Value = ++this.counter;
                    }
                }
            }
            else if (n < 64)
            {// Move
                if (this.GetItem(root.Items) is { } item && await root.Point.TryGet() is { } node)
                {
                    bool isMovable;
                    using (node.Items.LockObject.EnterScope())
                    {
                        isMovable = !node.Items.IdChain.ContainsKey(item.Id);
                    }

                    if (isMovable)
                    {
                        this.operations.Add($"Move({item.Id})");
                        using (var dataScope = await root.Point.TryLock())
                        using (root.Items.LockObject.EnterScope())
                        using (dataScope.Data!.Items.LockObject.EnterScope())
                        {
                            item.Goshujin = dataScope.Data.Items;
                        }
                    }
                }
            }
            else if (n < 66)
            {// Remove
                if (this.GetItem(root.Items) is { } item)
                {
                    this.operations.Add($"Remove({item.Id})");
                    await DeleteItem(item);
                    using (root.Items.LockObject.EnterScope())
                    {
                        item.Goshujin = default;
                    }
                }
            }
            else if (n < 68)
            {
                await this.VisitPoint(root, false, x =>
                {
                    this.operations.Add("DeletePoint");
                    return DeletePoint(x);
                });
            }
            else if (n < 80)
            {
                var storeMode = (StoreMode)this.random.Next(3);
                await this.VisitPoint(root, false, async x =>
                {
                    this.operations.Add($"StorePoint({storeMode})");
                    Assert.True(await x.StoreData(storeMode));
                });
            }
            else if (n < 84)
            {
                await this.StoreMetadata("mapCrystal");
            }
            else if (n < 87)
            {
                await this.StoreMetadata("storageCrystal");
            }
            else if (n < 90)
            {
                var storeMode = this.random.Next(2) == 0 ? StoreMode.StoreOnly : StoreMode.TryRelease;
                this.operations.Add($"StoreCrystal({storeMode})");
                var result = await this.Crystal.StoreData(storeMode, TestContext.Current.CancellationToken);
                Assert.True(result == CrystalResult.Success || (result == CrystalResult.DataIsLocked && storeMode == StoreMode.TryRelease), result.ToString()); // The background task may be saving a storage point.
            }
            else if (n < 92)
            {
                this.operations.Add("Store");
                await this.control.Store(TestContext.Current.CancellationToken);
            }
            else if (n < 93)
            {
                this.operations.Add("StoreAndRelease");
                await this.control.StoreAndRelease(TestContext.Current.CancellationToken);
            }
            else if (n < 95)
            {
                this.operations.Add("StoreJournal");
                await this.control.StoreJournal();
                if (IsLimited(seed))
                {
                    this.operations.Add("LimitJournal");
                    await this.scope.LimitJournal();
                }
            }
            else if (n < 96)
            {
                if (this.random.Next(2) == 0)
                {
                    this.operations.Add("Merge");
                    await this.control.MergeJournalForTest();
                }
                else
                {
                    await this.CleanStorages();
                }
            }
            else if (n < 97)
            {
                if (!this.HasLongText && !this.isJournalLost && !isStorageAdded)
                {// All changes must be recorded.
                    this.operations.Add("TestJournal");
                    Assert.True(await this.control.TestAllJournals());
                }
            }
            else
            {
                n = this.random.Next(5);
                if (n == 0)
                {
                    await this.Restart("Stop");
                }
                else if (n == 1)
                {// The changes after the last save are lost.
                    if (this.random.Next(2) == 0)
                    {
                        this.operations.Add("Store");
                        await this.control.Store(TestContext.Current.CancellationToken);
                        await this.Restart("CrashAfterStore");
                    }
                    else
                    {
                        this.isJournalLost = true;
                        await this.Restart("CrashWithoutJournal");
                    }
                }
                else
                {
                    await this.Restart("Crash");
                }
            }
        }

        private async Task Restart(string operation)
        {
            this.operations.Add(operation);
            var expected = await Describe(this.Crystal.Data);
            if (operation == "Stop")
            {
                await this.scope.Stop();
            }
            else
            {
                await this.scope.Crash(operation == "Crash");
            }

            this.isExaminable = operation != "Stop";
            this.scope.AgeFiles();
            await this.Start();
            var actual = await Describe(this.Crystal.Data);
            if (operation != "CrashWithoutJournal")
            {
                Assert.Equal(expected, actual);
            }
        }

        private async Task StoreMetadata(string fieldName)
        {// The index and the map are saved separately in the background.
            this.operations.Add(fieldName);
            var storage = this.Crystal.Storage;
            var crystal = (IPersistable)storage.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
            Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        private void AddItem(RandomItem.GoshujinClass items)
        {
            var item = new RandomItem(this.random.Next(20)) { Value = ++this.counter, };
            using (items.LockObject.EnterScope())
            {
                if (items.IdChain.ContainsKey(item.Id))
                {
                    return;
                }
            }

            var hasData = this.random.Next(2) == 0;
            this.operations.Add(hasData ? $"AddWithData({item.Id})" : $"Add({item.Id})");
            if (hasData)
            {// The data is stored in the item until it belongs to a crystal.
                item.Point.Set(new RandomNode { Value = ++this.counter, });
                item.Text.Set((++this.counter).ToString());
            }

            using (items.LockObject.EnterScope())
            {
                items.Add(item);
            }
        }

        private RandomItem? GetItem(RandomItem.GoshujinClass items)
        {
            using (items.LockObject.EnterScope())
            {
                return items.Count == 0 ? default : items.OrderBy(x => x.Id).ElementAt(this.random.Next(items.Count));
            }
        }

        private async Task VisitNode(RandomRoot root, bool create, Func<RandomNode, Task> action)
        {
            await this.VisitPoint(root, create, async point =>
            {
                using var dataScope = await point.TryLock(create ? AcquisitionMode.GetOrCreate : AcquisitionMode.GetOnly);
                if (dataScope.IsValid)
                {
                    this.operations.Add("Node");
                    await action(dataScope.Data);
                }
            });
        }

        private async Task VisitPoint(RandomRoot root, bool create, Func<StoragePoint<RandomNode>, Task> action)
        {
            var point = this.random.Next(3) == 0 ? root.Point : (this.GetItem(root.Items)?.Point ?? root.Point);
            for (var i = 0; i < 2 && this.random.Next(2) == 0; i++)
            {
                RandomNode? node;
                using (var dataScope = await point.TryLock(create ? AcquisitionMode.GetOrCreate : AcquisitionMode.GetOnly))
                {
                    node = dataScope.IsValid ? dataScope.Data : default;
                }

                if (node is null)
                {
                    break;
                }

                point = this.random.Next(2) == 0 ? node.Child : (this.GetItem(node.Items)?.Point ?? node.Child);
            }

            await action(point);
        }
    }
}
