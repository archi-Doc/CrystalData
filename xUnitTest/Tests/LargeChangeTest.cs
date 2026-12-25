// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using CrystalData;
using Tinyhand;
using Tinyhand.IO;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class LargeItem
{
    public LargeItem()
    {
    }

    public LargeItem(int id, string text)
    {
        this.id = id;
        this.Text = text;
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Ordered)]
    private int id;

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;
}

[TinyhandObject(Structural = true)]
public partial class LargeDocument
{
    [Key(0)]
    public partial string Text { get; set; } = string.Empty;

    [Key(1)]
    public partial int Count { get; set; }

    [Key(2, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private LargeItem.GoshujinClass items = new();
}

[TinyhandObject(Structural = true)]
public partial class LargeRoot
{
    [Key(0, PropertyName = "PointA", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<LargeDocument> pointA = new();

    [Key(1, PropertyName = "PointB", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<LargeDocument> pointB = new();
}

/// <summary>
/// Verifies the changes that are too large for the journal: the data is saved immediately, and a crash before this restores a state that existed, not a mixture with later changes.
/// </summary>
public class LargeChangeTest
{
    private static readonly string LargeText = new('x', 20_000);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 100)]
    [InlineData(true, 0)]
    [InlineData(true, 100)]
    public async Task RestoredDataIsAStateThatExisted(bool isPoint, int firstSeed)
    {// Set CRYSTALDATA_RANDOM_SEEDS to test more patterns.
        var numberOfSeeds = int.TryParse(Environment.GetEnvironmentVariable("CRYSTALDATA_RANDOM_SEEDS"), out var number) ? number : 3;
        for (var i = 0; i < numberOfSeeds; i++)
        {
            var session = new Session(firstSeed + i, isPoint);
            await session.Run();
        }
    }

    [Theory]
    [InlineData("Crystal")]
    [InlineData("Point")]
    [InlineData("NewPoint")]
    [InlineData("Set")]
    [InlineData("NewSet")]
    [InlineData("Factory")]
    public async Task LaterChangesAreNotRestoredWithoutTheLargeChange(string target)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        if (target is "Crystal" or "Point" or "Set")
        {
            await Change(x => x.Text = "old");
            await Change(x => x.Count = 1);
        }

        await ChangePoint(control.GetCrystal<LargeRoot>().Data.PointB, x => x.Count = 1);
        await control.Store(TestContext.Current.CancellationToken);
        if (target is "Set" or "NewSet")
        {
            control.GetCrystal<LargeRoot>().Data.PointA.Set(new() { Text = LargeText, Count = 1, });
        }
        else if (target == "Factory")
        {
            using var dataScope = await control.GetCrystal<LargeRoot>().Data.PointA.TryLock(factory: _ => new() { Text = LargeText, Count = 1, });
            Assert.Equal(DataScopeResult.Created, dataScope.Result);
        }
        else
        {
            await Change(x => x.Text = LargeText);
        }

        await Change(x => x.Count = 2);
        await ChangePoint(control.GetCrystal<LargeRoot>().Data.PointB, x => x.Count = 3);
        await scope.Crash();

        control = await scope.Start(Register);
        var data = target == "Crystal" ? control.GetCrystal<LargeDocument>().Data : await control.GetCrystal<LargeRoot>().Data.PointA.TryGet();
        if (data?.Text != LargeText)
        {// The background task has not saved the data before the crash.
            Assert.Equal(target is "Crystal" or "Point" or "Set" ? ("old", 1) : default, (data?.Text, data?.Count ?? 0));
        }
        else
        {
            Assert.Equal(2, data.Count);
        }

        // Other data is not affected.
        Assert.Equal(3, (await control.GetCrystal<LargeRoot>().Data.PointB.TryGet())?.Count);

        Task Change(Action<LargeDocument> action)
        {
            if (target != "Crystal")
            {
                return ChangePoint(control.GetCrystal<LargeRoot>().Data.PointA, action);
            }

            action(control.GetCrystal<LargeDocument>().Data);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task LargeChangesAreSavedImmediately()
    {// The save delay is 1 minute.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        await control.Store(TestContext.Current.CancellationToken);
        var root = control.GetCrystal<LargeRoot>().Data;
        var document = control.GetCrystal<LargeDocument>().Data;
        var snapshot = Assert.Single(scope.GetSnapshots(scope.DataDirectory, nameof(LargeDocument)));
        document.Text = LargeText;
        await ChangePoint(root.PointA, x => x.Text = LargeText);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (scope.GetStorageFiles().Length == 0)
        {
            await Task.Delay(20, timeout.Token);
        }

        for (var i = 1; i % 100 != 0 || scope.GetStorageFiles().Length < 2 || scope.GetSnapshots(scope.DataDirectory, nameof(LargeDocument))[^1] == snapshot; i++)
        {// Repeated changes do not postpone the save.
            timeout.Token.ThrowIfCancellationRequested();
            root.PointB.Set(new() { Text = LargeText, Count = i, });
        }

        // The saved data is the base of later changes.
        Assert.True(await root.PointA.StoreData(StoreMode.StoreOnly)); // Waits for the save.
        Assert.Equal(CrystalResult.Success, await control.GetCrystal<LargeDocument>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        document.Count = 1;
        await ChangePoint(root.PointA, x => x.Count = 2);
        await scope.Crash();
        control = await scope.Start(Register);
        document = control.GetCrystal<LargeDocument>().Data;
        Assert.Equal((LargeText, 1), (document.Text, document.Count));
        document = await control.GetCrystal<LargeRoot>().Data.PointA.TryGet();
        Assert.Equal((LargeText, 2), (document?.Text, document?.Count ?? 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAfterARevertedLargeChangeAreRestored(bool isPoint)
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register, false);
        await Change(x => x.Text = "a");
        await control.Store(TestContext.Current.CancellationToken);
        await Change(x => x.Text = LargeText);
        await Change(x => x.Text = "a");
        if (isPoint)
        {
            Assert.True(await control.GetCrystal<LargeRoot>().Data.PointA.StoreData(StoreMode.StoreOnly));
        }
        else
        {
            Assert.Equal(CrystalResult.Success, await control.GetCrystal<LargeDocument>().StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        }

        // The data is identical to the previous version, but the following changes can only be applied to one that was saved after the large change.
        await Change(x => x.Count = 1);
        await scope.Crash();
        control = await scope.Start(Register);
        var document = isPoint ? await control.GetCrystal<LargeRoot>().Data.PointA.TryGet() : control.GetCrystal<LargeDocument>().Data;
        Assert.Equal(("a", 1), (document?.Text, document?.Count ?? 0));

        Task Change(Action<LargeDocument> action)
        {
            if (isPoint)
            {
                return ChangePoint(control.GetCrystal<LargeRoot>().Data.PointA, action);
            }

            action(control.GetCrystal<LargeDocument>().Data);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ChangesAfterReplacedLargeDataAreRestored()
    {
        await using var scope = new RecoveryScope { StorageHistoryFiles = 2, HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        var point = control.GetCrystal<LargeRoot>().Data.PointA;
        point.Set(new() { Text = "a", });
        await control.Store(TestContext.Current.CancellationToken);
        var files = scope.GetStorageFiles();
        await ChangePoint(point, x => x.Text = LargeText);
        point.Set(new() { Text = "b", }); // The complete data is recorded.
        await ChangePoint(point, x => x.Count = 1);
        await scope.Stop();
        File.Delete(Assert.Single(scope.GetStorageFiles().Except(files)));
        control = await scope.Start(Register);
        var document = await control.GetCrystal<LargeRoot>().Data.PointA.TryGet();
        Assert.Equal(("b", 1), (document?.Text, document?.Count ?? 0));
    }

    [Fact]
    public async Task ChangesAreRestoredAfterTheSnapshotWithTheLargeChangeHasBeenLost()
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 2, HasBackgroundTask = false, };
        var control = await scope.Start(Register);
        control.GetCrystal<LargeDocument>().Data.Text = "a";
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<LargeDocument>().Data.Count = 1;
        control.GetCrystal<LargeDocument>().Data.Text = LargeText;
        control.GetCrystal<LargeDocument>().Data.Count = 2;
        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash();
        File.Delete(scope.GetSnapshots(scope.DataDirectory, nameof(LargeDocument))[^1]);
        for (var i = 1; i < 4; i++)
        {// The changes before the large one are restored. New changes are based on them, although no snapshot is saved.
            control = await scope.Start(Register);
            var document = control.GetCrystal<LargeDocument>().Data;
            Assert.Equal(("a", i), (document.Text, document.Count));
            document.Count = i + 1;
            await scope.Crash();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalTestSkipsLargeChanges(bool isUnrecorded)
    {
        await using var scope = new RecoveryScope { NumberOfHistoryFiles = 4, StorageHistoryFiles = 3, };
        var control = await scope.Start(Register);
        for (var i = 0; i < 4; i++)
        {
            var text = i == 2 ? LargeText : i.ToString();
            var document = control.GetCrystal<LargeDocument>().Data;
            document.Text = text;
            document.Count = i;
            await ChangePoint(control.GetCrystal<LargeRoot>().Data.PointA, x =>
            {
                x.Text = text;
                x.Count = i;
            });
            if (isUnrecorded && i == 3)
            {// Other differences are still found.
                AddRecord(document);
            }

            await control.Store(TestContext.Current.CancellationToken);
        }

        Assert.Equal(!isUnrecorded, await control.TestAllJournals());

        static void AddRecord(IStructuralObject data)
        {
            Assert.True(data.StructuralRoot!.TryGetJournalWriter(JournalType.Record, out var writer));
            writer.WriteKeyRecord();
            writer.Write(1);
            writer.WriteValueRecord();
            writer.Write(100);
            data.StructuralRoot.AddJournalAndDispose(ref writer);
        }
    }

    private static void Register(RecoveryScope.Registration registration)
    {
        registration.Add<LargeDocument>();
        registration.Add<LargeRoot>();
    }

    private static async Task ChangePoint(StoragePoint<LargeDocument> point, Action<LargeDocument> action)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        action(dataScope.Data);
    }

    private static string Describe(LargeDocument? data)
    {
        if (data is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        Add(data.Text);
        sb.Append(data.Count);
        foreach (var x in data.Items)
        {
            sb.Append($"[{x.Id} ");
            Add(x.Text);
            sb.Append(']');
        }

        var text = sb.ToString();
        return text == "() 0" ? string.Empty : text; // The default data may not exist after the recovery.

        void Add(string value)
        {
            var isLarge = value.EndsWith(LargeText, StringComparison.Ordinal);
            sb.Append($"({(isLarge ? value[..^LargeText.Length] + "L" : value)}) ");
        }
    }

    /// <summary>
    /// Applies random changes to a crystal or to the data of a storage point, and compares the restored data with all states since the last save.
    /// </summary>
    private sealed class Session(int seed, bool isPoint)
    {
        private readonly Random random = new(seed);
        private readonly RecoveryScope scope = new() { HasStorage = isPoint, NumberOfHistoryFiles = (seed % 3) + 1, StorageHistoryFiles = (seed % 3) + 1, };
        private readonly List<string> operations = new();
        private readonly List<string> states = new(); // The states before discarded changes are not included.
        private CrystalControl control = default!;
        private int counter;
        private int restorableState; // The index of the state that must be restored at least.
        private bool isGap; // Whether later changes cannot be restored until the data is saved.

        private ICrystal<LargeDocument> Crystal => this.control.GetOrCreateCrystal<LargeDocument>(this.scope.GetConfiguration<LargeDocument>());

        private StoragePoint<LargeDocument> Point => this.control.GetOrCreateCrystal<LargeRoot>(this.scope.GetConfiguration<LargeRoot>()).Data.PointA;

        public async Task Run()
        {
            await using var disposable = this.scope;
            try
            {
                this.control = await this.scope.Start(this.Register);
                this.states.Add(string.Empty);
                for (var i = 0; i < 5; i++)
                {
                    for (var n = this.random.Next(12); n >= 0; n--)
                    {
                        await this.Operate();
                    }

                    await this.Restart(this.random.Next(4) == 0);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Seed: {seed}, Operations: {string.Join(", ", this.operations)}", ex);
            }
        }

        private void Register(RecoveryScope.Registration registration)
        {
            if (seed % 2 != 0)
            {// The crystal is created after the start.
            }
            else if (isPoint)
            {
                registration.Add<LargeRoot>();
            }
            else
            {
                registration.Add<LargeDocument>();
            }
        }

        private async Task Operate()
        {
            var isLarge = this.random.Next(4) == 0;
            var text = $"{++this.counter}{(isLarge ? LargeText : string.Empty)}";
            var n = this.random.Next(10);
            if (n == 0)
            {
                this.operations.Add("Save");
                await (isPoint ? (IStructuralObject)this.Point : (IStructuralObject)this.Crystal).StoreData((StoreMode)this.random.Next(isPoint ? 3 : 1));
                this.restorableState = this.states.Count - 1;
                this.isGap = false;
                return;
            }
            else if (n == 1 && isPoint)
            {
                this.operations.Add(isLarge ? "LargeSet" : "Set");
                this.Point.Set(new() { Text = text, });
                this.isGap = isLarge && this.isGap; // The data is complete.
                await this.AddState(isLarge);
                return;
            }

            LargeDocument data;
            if (isPoint)
            {
                var hasFactory = this.random.Next(2) == 0;
                using var dataScope = await this.Point.TryLock(AcquisitionMode.GetOrCreate, hasFactory ? _ => new() { Text = text, } : null);
                Assert.True(dataScope.IsValid);
                if (hasFactory && dataScope.Result == DataScopeResult.Created)
                {
                    this.operations.Add(isLarge ? "LargeCreate" : "Create");
                    await this.AddState(isLarge);
                }

                data = dataScope.Data;
                isLarge = Change(data);
            }
            else
            {
                data = this.Crystal.Data;
                isLarge = Change(data);
            }

            await this.AddState(isLarge);

            bool Change(LargeDocument data)
            {
                if (n < 5)
                {
                    this.operations.Add("Count");
                    data.Count = this.counter;
                    return false;
                }
                else if (n < 7)
                {
                    this.operations.Add(isLarge ? "LargeText" : "Text");
                    data.Text = text;
                    return isLarge;
                }

                using (data.Items.LockObject.EnterScope())
                {
                    var id = this.random.Next(4);
                    if (data.Items.IdChain.FindFirst(id) is not { } item)
                    {
                        this.operations.Add(isLarge ? "LargeItem" : "Item");
                        data.Items.Add(new(id, text));
                    }
                    else if (n < 9)
                    {
                        this.operations.Add(isLarge ? "LargeItemText" : "ItemText");
                        item.Text = text;
                    }
                    else
                    {
                        this.operations.Add("Remove");
                        item.Goshujin = default;
                        return false;
                    }
                }

                return isLarge;
            }
        }

        private async Task AddState(bool isLarge)
        {
            this.isGap |= isLarge;
            this.states.Add(Describe(isPoint ? await this.Point.TryGet() : this.Crystal.Data));
            if (!this.isGap)
            {
                this.restorableState = this.states.Count - 1;
            }
        }

        private async Task Restart(bool isClean)
        {
            if (isClean)
            {
                this.operations.Add("Stop");
                await this.scope.Stop();
                this.restorableState = this.states.Count - 1;
            }
            else
            {
                this.operations.Add("Crash");
                await this.scope.Crash();
            }

            var files = isPoint ? this.scope.GetStorageFiles() : this.scope.GetSnapshots(this.scope.DataDirectory, nameof(LargeDocument));
            if (files.Length > 1 && !this.operations.Contains("Damage") && this.random.Next(2) == 0)
            {// An older file is restored with the journal.
                this.operations.Add("Damage");
                await File.WriteAllTextAsync(isPoint ? files.MaxBy(File.GetLastWriteTimeUtc)! : files[^1], "Damaged", TestContext.Current.CancellationToken);
                this.restorableState = 0;
            }

            this.control = await this.scope.Start(this.Register);
            var state = Describe(isPoint ? await this.Point.TryGet() : this.Crystal.Data);
            Assert.Contains(state, this.states.Skip(this.restorableState)); // The background task may have saved a later state.

            // New changes are based on this state, and can be restored immediately.
            this.states.RemoveRange(this.states.LastIndexOf(state) + 1, this.states.Count - this.states.LastIndexOf(state) - 1);
            this.restorableState = this.states.Count - 1;
            this.isGap = false;
        }
    }
}
