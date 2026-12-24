// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Reflection;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class MigrationRoot
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private RandomItem.GoshujinClass items = new();

    [Key(2, PropertyName = "Records", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private MigrationRecord.GoshujinClass records = new();

    [Key(3)]
    public partial StoragePoint<string> Text { get; set; } = new();

    /// <summary>
    /// Gets or sets the action that is called before the members are written.
    /// </summary>
    [IgnoreMember]
    public Action? Serializing { get; set; }

    [TinyhandOnSerializing]
    private void OnSerializing()
        => this.Serializing?.Invoke();
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record MigrationRecord
{
    public MigrationRecord()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "Value")]
    private int value;

    [Key(2, PropertyName = "Text")]
    private StoragePoint<string> text = new();
}

[TinyhandObject(Structural = true)]
public partial class MigrationParent<TData>
    where TData : class
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<TData> point = new();
}

[TinyhandObject(Structural = true)]
public partial class MigrationNode
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private RandomItem.GoshujinClass items = new();
}

/// <summary>
/// The previous version of <see cref="MigrationNode"/>. The data of its storage points is saved as part of the object, since the type is not structural.
/// </summary>
[TinyhandObject]
public partial class PlainMigrationNode
{
    [Key(0)]
    public int Value { get; set; }

    [Key(1)]
    public RandomItem.GoshujinClass Items { get; set; } = new();
}

/// <summary>
/// Verifies that data is not lost while it is moved from its parent to a storage, e.g. because a storage was added to the configuration of the crystal.
/// </summary>
public class StorageMigrationTest
{
    private const int LongLength = 30_000; // Exceeds the maximum length of a journal record.

    [Theory]
    [InlineData("Background", false, 1, "")]
    [InlineData("Background", true, LongLength, "storage/")]
    [InlineData("Store", false, LongLength, "")]
    [InlineData("Store", true, 1, "journal/")]
    [InlineData("StoreCrystal", false, 1, "storage/")]
    [InlineData("StoreCrystal", true, LongLength, "storage/")]
    [InlineData("StoreAndRelease", false, 1, "")]
    [InlineData("StoreAndRip", true, LongLength, "journal/")]
    [InlineData("Access", true, 1, "storage/")]
    [InlineData("Access", true, LongLength, "storage/")]
    [InlineData("Add", true, LongLength, "storage/")]
    public async Task DataIsCompleteAfterACrashAtAnyTime(string operation, bool hasJournal, int length, string slowFiles)
    {
        await using var session = new Session(hasJournal);
        var control = await session.Start<RandomRoot>(false);
        await Create(control.GetCrystal<RandomRoot>().Data);
        await session.Stop();

        // The first session with a storage. The data is moved when it is accessed, recorded in the journal, or saved.
        var files = session.ReadFiles();
        control = await session.Start<RandomRoot>(true, slowFiles);
        await Operate(control.GetCrystal<RandomRoot>());
        if (operation != "StoreAndRip")
        {
            await session.Crash();
        }

        await Verify<RandomRoot>(session, files, Describe, [GetExpected(1, 1), GetExpected(1, 2), GetExpected(2, 1),]);

        async Task Create(RandomRoot root)
        {
            root.Value = 1;
            await SetPoint(root.Point);
            var item = AddItem(root.Items, 1);
            item.Text.Set(new('a', length));
            await SetPoint(item.Point);
        }

        async Task SetPoint(StoragePoint<RandomNode> point)
        {
            using var dataScope = await point.TryLock();
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 1;
            AddItem(dataScope.Data.Items, 2).Text.Set(new('b', length));
            using var childScope = await dataScope.Data.Child.TryLock();
            Assert.True(childScope.IsValid);
            childScope.Data.Value = 3;
        }

        async Task Operate(ICrystal<RandomRoot> crystal)
        {
            var root = crystal.Data;
            var item = Assert.Single(root.Items);
            switch (operation)
            {
                case "Access":
                    await item.Text.TryGet();
                    using (var dataScope = await item.Point.TryLock())
                    {
                        Assert.True(dataScope.IsValid);
                        dataScope.Data.Value = 2;
                    }

                    await control.StoreJournal(); // The journal refers to the storage, but the crystal has not been saved.
                    return;
                case "Add":
                    using (root.Items.LockObject.EnterScope())
                    {
                        item.Goshujin = default;
                        item.Goshujin = root.Items;
                    }

                    await control.StoreJournal();
                    return;
            }

            root.Value = 2;
            switch (operation)
            {
                case "Background":
                    await Task.Delay(4_000, TestContext.Current.CancellationToken);
                    break;
                case "Store":
                    await control.Store(TestContext.Current.CancellationToken);
                    break;
                case "StoreCrystal":
                    Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                    break;
                case "StoreAndRelease":
                    await control.StoreAndRelease(TestContext.Current.CancellationToken);
                    break;
                case "StoreAndRip":
                    await session.Stop();
                    break;
                default:
                    Assert.Fail(operation);
                    break;
            }
        }

        string GetExpected(int rootValue, int itemValue)
            => $"{rootValue}<1[2 b{length}]<3>>[1 a{length}<{itemValue}[2 b{length}]<3>>]";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PointsOfATypeThatBecomesStructuralAreMoved(bool hasJournal)
    {
        const int length = LongLength;
        await using var session = new Session(hasJournal);
        var control = await session.Start<MigrationParent<PlainMigrationNode>>(true);
        using (var dataScope = await control.GetCrystal<MigrationParent<PlainMigrationNode>>().Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 1;
            AddItem(dataScope.Data.Items, 1).Text.Set(new('a', length));
        }

        await session.Stop();
        Assert.Single(session.ReadFiles(), x => IsStorageFile(x.Key)); // The text is a part of the node.

        var files = session.ReadFiles();
        control = await session.Start<MigrationParent<MigrationNode>>(true, "storage/");
        using (var dataScope = await control.GetCrystal<MigrationParent<MigrationNode>>().Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Value = 2;
        }

        await control.Store(TestContext.Current.CancellationToken);
        await session.Crash();
        await Verify<MigrationParent<MigrationNode>>(session, files, Describe, [$"1[1 a{length}]", $"2[1 a{length}]",]);

        static async Task<string> Describe(MigrationParent<MigrationNode> parent)
            => await parent.Point.TryGet() is { } node ? node.Value + await DescribeItems(node.Items) : string.Empty;
    }

    [Fact]
    public async Task WritingManyFilesDoesNotCauseATimeout()
    {
        const int count = 200;
        await using var session = new Session(false);
        var control = await session.Start<MigrationRoot>(false);
        for (var i = 0; i < count; i++)
        {
            AddItem(control.GetCrystal<MigrationRoot>().Data.Items, i).Text.Set(i.ToString());
        }

        // It takes longer than the timeout to write all files.
        await session.Stop();
        control = await session.Start<MigrationRoot>(true, "storage/", TimeSpan.FromSeconds(1));
        var crystal = control.GetCrystal<MigrationRoot>();
        var items = crystal.Data.Items;
        var task = crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken);
        await items.IdChain.FindFirst(count - 1)!.Text.DeleteData(); // The file of this point has not been written.
        Assert.Equal(CrystalResult.Success, await task);
        await session.Crash();
        Assert.Equal(count - 1, session.ReadFiles().Count(x => IsStorageFile(x.Key)));
        control = await session.Start<MigrationRoot>(true);
        items = control.GetCrystal<MigrationRoot>().Data.Items;
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(i == count - 1 ? null : i.ToString(), await items.IdChain.FindFirst(i)!.Text.TryGet());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataMovedDuringTheLastSaveIsSaved(bool hasJournal)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, Options = new() { MaxConcurrentUnloads = 2, }, };
        var control = await scope.Start(x => Register(x, false));
        AddItem(control.GetCrystal<MigrationRoot>().Data.Items, 1).Text.Set("1");
        await scope.Stop();

        control = await scope.Start(x => Register(x, true));
        var root = control.GetCrystal<MigrationRoot>().Data;
        if (!hasJournal)
        {// Unlike the first item, this one has never been saved. Its data is stored in the item until the crystal is saved.
            var item = new RandomItem(2);
            item.Text.Set("2");
            using (root.Items.LockObject.EnterScope())
            {
                root.Items.Add(item);
            }
        }

        // The other crystals and the storage points are saved before this crystal is serialized.
        control.GetCrystal<RecoveryData>().Data.First = 1;
        control.GetCrystal<RecoveryData2>().Data.Value = 1;
        root.Serializing = () => Thread.Sleep(500);
        await scope.Stop();
        control = await scope.Start(x => Register(x, true));
        Assert.Equal(hasJournal ? "[1 11]" : "[1 11][2 21]", await DescribeItems(control.GetCrystal<MigrationRoot>().Data.Items));

        void Register(RecoveryScope.Registration registration, bool hasStorage)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryData2>();
            Add<MigrationRoot>(registration, scope, hasStorage);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LockedDataIsChangedWhileItIsMoved(bool hasJournal, bool storesData)
    {
        await using var scope = new RecoveryScope { HasJournal = hasJournal, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => Add<CallbackRoot>(x, scope, false));
        var crystal = control.GetCrystal<CallbackRoot>();
        crystal.Data.Point.Set(new CallbackData { Value = 1, Unrecorded = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        using (var dataScope = await crystal.Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            crystal.ConfigureStorage(scope.GetConfiguration<CallbackRoot>().StorageConfiguration);
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));

            // The crystal is saved in the background. The data is changed immediately after it has been serialized for the storage.
            var data = dataScope.Data;
            var isChanged = false;
            data.Serialized = () =>
            {
                if (!isChanged)
                {
                    isChanged = true;
                    data.Value = 2;
                }
            };
            var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(CallbackRoot));
            ((IStructuralRoot)crystal).AddToSaveQueue(1);
            await WaitUntilReplaced(scope, snapshots);
            data.Value = 3; // This change is recorded if there is a journal.
            if (!storesData)
            {
                await scope.Crash();
            }
        }

        if (storesData)
        {
            await control.Store(TestContext.Current.CancellationToken);
            await scope.Crash(false);
        }

        control = await scope.Start(x => Add<CallbackRoot>(x, scope, true));
        var restored = await control.GetCrystal<CallbackRoot>().Data.Point.TryGet();
        Assert.Equal((hasJournal || storesData ? 3 : 1, 1), (restored?.Value, restored?.Unrecorded));
    }

    [Fact]
    public async Task LockedDataIsSavedAfterItHasBeenMoved()
    {
        await using var scope = new RecoveryScope { HasJournal = false, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => Add<MigrationRoot>(x, scope, false));
        var crystal = control.GetCrystal<MigrationRoot>();
        var point = AddItem(crystal.Data.Items, 1).Point; // A save of the crystal does not include the points in this collection.
        point.Set(new RandomNode { Value = 1, });
        await control.Store(TestContext.Current.CancellationToken);
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot));
        using (var dataScope = await point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            crystal.ConfigureStorage(scope.GetConfiguration<MigrationRoot>().StorageConfiguration);
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
            crystal.Data.Value = 1;
            await WaitUntilReplaced(scope, snapshots);
            dataScope.Data.Value = 2;
        }

        await control.Store(TestContext.Current.CancellationToken);
        await scope.Crash(false);
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        Assert.Equal("[1 <2>]", await DescribeItems(control.GetCrystal<MigrationRoot>().Data.Items));
    }

    [Fact]
    public async Task DataOfACopiedObjectIsMoved()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x => Add<MigrationRoot>(x, scope, false));
        var root = control.GetCrystal<MigrationRoot>().Data;
        AddItem(root.Items, 1).Text.Set("1");
        using (var writer = root.Records.TryLock(1, AcquisitionMode.GetOrCreate))
        {
            Assert.NotNull(writer);
            writer.Text.Set("2");
            Assert.NotNull(writer.Commit());
        }

        await scope.Stop();
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        var crystal = control.GetCrystal<MigrationRoot>();
        root = crystal.Data;
        var item = Assert.Single(root.Items);
        using (root.Items.LockObject.EnterScope())
        {
            root.Items.Remove(item);
            root.Items.Add(TinyhandSerializer.CloneObject(item)!);
        }

        using (var writer = root.Records.TryLock(1, AcquisitionMode.GetOnly))
        {// The record is replaced with a copy.
            Assert.NotNull(writer);
            writer.Value = 2;
            Assert.NotNull(writer.Commit());
        }

        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash(false);
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        root = control.GetCrystal<MigrationRoot>().Data;
        Assert.Equal("[1 11]", await DescribeItems(root.Items));
        var record = root.Records.TryGet(1);
        Assert.Equal(2, record?.Value);
        Assert.Equal("2", await record!.Text.TryGet());
    }

    [Fact]
    public async Task DataIsMovedToAStorageConfiguredAtRunTime()
    {
        await using var scope = new RecoveryScope { HasJournal = false, };
        var control = await scope.Start(x => Add<MigrationRoot>(x, scope, false));
        var crystal = control.GetCrystal<MigrationRoot>();
        AddItem(crystal.Data.Items, 1).Text.Set("1");
        await control.Store(TestContext.Current.CancellationToken);

        crystal.ConfigureStorage(scope.GetConfiguration<MigrationRoot>().StorageConfiguration);
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        crystal.Data.Value = 2;
        Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
        await scope.Crash(false);
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        crystal = control.GetCrystal<MigrationRoot>();
        Assert.Equal(2, crystal.Data.Value);
        Assert.Equal("[1 11]", await DescribeItems(crystal.Data.Items));
    }

    [Theory]
    [InlineData(false, "Store")]
    [InlineData(true, "Store")]
    [InlineData(false, "StoreCrystal")]
    [InlineData(true, "StoreCrystal")]
    [InlineData(false, "Background")]
    public async Task SnapshotIsKeptUntilTheDataIsWritten(bool hasJournal, string operation)
    {
        var text = new string('a', LongLength);
        await using var scope = new RecoveryScope { HasJournal = hasJournal, Options = new() { SaveDelay = TimeSpan.FromSeconds(1), }, };
        var control = await scope.Start(x => Add<MigrationRoot>(x, scope, false));
        AddItem(control.GetCrystal<MigrationRoot>().Data.Items, 1).Text.Set(text);
        await scope.Stop();

        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot));
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        var crystal = control.GetCrystal<MigrationRoot>();
        var root = crystal.Data;

        // The storage cannot be written, since the directory is replaced with a file.
        Directory.Move(scope.StorageDirectory, scope.StorageDirectory + "-moved");
        await File.WriteAllTextAsync(scope.StorageDirectory, string.Empty, TestContext.Current.CancellationToken);
        root.Value = 2;
        switch (operation)
        {
            case "Store":
                await Assert.ThrowsAsync<IOException>(() => control.Store(TestContext.Current.CancellationToken));
                break;
            case "StoreCrystal":
                Assert.Equal(CrystalResult.FileOperationError, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                break;
            default:
                await Task.Delay(2_500, TestContext.Current.CancellationToken);
                break;
        }

        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot)));
        File.Delete(scope.StorageDirectory);
        Directory.Move(scope.StorageDirectory + "-moved", scope.StorageDirectory);
        switch (operation)
        {// The data is written again.
            case "Store":
                await control.Store(TestContext.Current.CancellationToken);
                break;
            case "StoreCrystal":
                Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
                break;
            default:
                await WaitUntilReplaced(scope, snapshots);
                break;
        }

        Assert.NotEqual(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(MigrationRoot)));
        Assert.Equal(TinyhandSerializer.Serialize(text).Length, control.StorageControl.StorageUsage); // The other files have been deleted.
        await scope.Crash(false);
        control = await scope.Start(x => Add<MigrationRoot>(x, scope, true));
        root = control.GetCrystal<MigrationRoot>().Data;
        Assert.Equal(2, root.Value);
        Assert.Equal($"[1 a{LongLength}]", await DescribeItems(root.Items));
    }

    private static void Add<TData>(RecoveryScope.Registration registration, RecoveryScope scope, bool hasStorage)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var configuration = scope.GetConfiguration<TData>();
        registration.Context.AddCrystal<TData>(hasStorage ? configuration : configuration with { StorageConfiguration = EmptyStorageConfiguration.Default, });
    }

    private static bool IsStorageFile(string path)
        => path.StartsWith("storage/", StringComparison.Ordinal) && path.Count(x => x == '/') == 2; // The metadata is not in a subdirectory.

    private static RandomItem AddItem(RandomItem.GoshujinClass items, int id)
    {
        var item = new RandomItem(id);
        using (items.LockObject.EnterScope())
        {
            items.Add(item);
        }

        return item;
    }

    /// <summary>
    /// Waits until the background task has saved the crystal.
    /// </summary>
    private static async Task WaitUntilReplaced(RecoveryScope scope, string[] snapshots)
    {
        var name = Path.GetFileName(Assert.Single(snapshots)).Split('.')[0];
        for (var i = 0; scope.GetSnapshots(scope.DataDirectory, name) is not [{ } snapshot,] || snapshot == snapshots[0]; i++)
        {
            Assert.True(i < 1_000);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<string> Describe(RandomRoot root)
        => root.Value + await DescribePoint(root.Point) + await DescribeItems(root.Items);

    private static async Task<string> DescribePoint(StoragePoint<RandomNode> point)
        => await point.TryGet() is { } node ? $"<{node.Value}{await DescribeItems(node.Items)}{await DescribePoint(node.Child)}>" : string.Empty;

    private static async Task<string> DescribeItems(RandomItem.GoshujinClass items)
    {
        var result = string.Empty;
        foreach (var x in items.OrderBy(x => x.Id).ToArray())
        {
            var text = await x.Text.TryGet();
            result += $"[{x.Id} {text?[0]}{text?.Length}{await DescribePoint(x.Point)}]";
        }

        return result;
    }

    /// <summary>
    /// Restores the files at any time during the latest session, and verifies the data that is loaded from them.
    /// </summary>
    private static async Task Verify<TData>(Session session, Dictionary<string, byte[]> files, Func<TData, Task<string>> describe, string[] expected)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        var failures = new ConcurrentQueue<string>();
        var states = session.GetStates(files);
        await Parallel.ForEachAsync(states, TestContext.Current.CancellationToken, async (state, cancellationToken) =>
        {
            await using var session2 = new Session(session.HasJournal);
            session2.WriteFiles(state.Files);
            var control = await session2.Start<TData>(true);
            var actual = await describe(control.GetCrystal<TData>().Data);
            if (!expected.Contains(actual))
            {
                failures.Enqueue($"{state.Name}: {actual}");
                return;
            }

            // The restored data can be saved.
            await session2.Stop();
            control = await session2.Start<TData>(true);
            var actual2 = await describe(control.GetCrystal<TData>().Data);
            if (actual2 != actual)
            {
                failures.Enqueue($"{state.Name}: {actual} -> {actual2}");
            }
        });

        Assert.True(states.Count > 5);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Runs consecutive sessions on a data directory. The files do not depend on its path, so they can be copied to another directory.
    /// </summary>
    private sealed class Session(bool hasJournal) : IAsyncDisposable
    {
        private const BindingFlags PrivateFlags = BindingFlags.Instance | BindingFlags.NonPublic;

        private readonly string directory = Directory.CreateTempSubdirectory("CrystalData-Migration-").FullName;
        private CrystalControl? control;
        private RecordingFiler? filer;

        public bool HasJournal => hasJournal;

        public async Task<CrystalControl> Start<TData>(bool hasStorage, string slowFiles = "", TimeSpan? timeout = null)
            where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
        {
            var product = new CrystalUnit.Builder().ConfigureCrystal(context =>
            {
                context.SetCrystalOptions(new() { DataDirectory = this.directory, SaveDelay = TimeSpan.FromSeconds(1), FilerTimeout = timeout ?? TimeSpan.FromSeconds(30), });
                if (hasJournal)
                {
                    context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("journal")));
                }

                context.AddCrystal<TData>(new(new LocalFileConfiguration("data/data.th"))
                {
                    StorageConfiguration = hasStorage ? new SimpleStorageConfiguration(new LocalDirectoryConfiguration("storage")) : EmptyStorageConfiguration.Default,
                });
            }).Build();
            this.control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
            this.filer = new(this.control.Root, this.directory, slowFiles);
            typeof(CrystalControl).GetField("localFiler", PrivateFlags)!.SetValue(this.control, this.filer);
            Assert.Equal(CrystalResult.Success, await this.control.PrepareAndLoad(false));
            return this.control;
        }

        public async Task Stop()
        {
            await this.control!.StoreAndRip(TestContext.Current.CancellationToken);
            this.control = null;
        }

        public async Task Crash()
        {
            var core = (ExecutionCore)typeof(CrystalControl).GetField("crystalControlCore", PrivateFlags)!.GetValue(this.control)!;
            core.RequestTermination();
            Assert.True(await core.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(await this.control!.Root.WaitForTerminationAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
            this.control = null;
        }

        public Dictionary<string, byte[]> ReadFiles()
            => Directory.GetFiles(this.directory, "*", SearchOption.AllDirectories).ToDictionary(x => Path.GetRelativePath(this.directory, x).Replace('\\', '/'), File.ReadAllBytes);

        public void WriteFiles(Dictionary<string, byte[]> files)
        {
            foreach (var x in files)
            {
                var path = Path.Combine(this.directory, x.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, x.Value);
            }
        }

        /// <summary>
        /// Gets the files at any time during the latest session.
        /// </summary>
        /// <param name="files">The files before the session.</param>
        /// <returns>The files after each operation. An operation that was being executed may have been completed or not.</returns>
        public List<(string Name, Dictionary<string, byte[]> Files)> GetStates(Dictionary<string, byte[]> files)
            => this.filer!.GetStates(files);

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (this.control is not null)
                {
                    await this.Crash();
                }
            }
            finally
            {
                TestHelper.TryDeleteDirectory(this.directory);
            }
        }
    }

    /// <summary>
    /// Records the operations that change files.
    /// </summary>
    private sealed class RecordingFiler(ExecutionRoot root, string directory, string slowFiles) : LocalFiler(root)
    {
        private readonly Lock lockObject = new();
        private readonly List<Operation> operations = new(); // In the order of the start.
        private int time; // The number of completed operations.

        public List<(string Name, Dictionary<string, byte[]> Files)> GetStates(Dictionary<string, byte[]> files)
        {
            var states = new List<(string Name, Dictionary<string, byte[]> Files)>();
            files = new(files);
            using (this.lockObject.EnterScope())
            {
                var completed = this.operations.Where(x => x.End < int.MaxValue).OrderBy(x => x.End).ToArray();
                for (var i = 0; i <= completed.Length; i++)
                {
                    states.Add((i == 0 ? "Start" : $"{i} {completed[i - 1]}", new(files)));
                    foreach (var x in this.operations.Where(x => x.Start <= i && i <= x.End && x.Data is not null))
                    {// The file can be incomplete, or be written before the other ones.
                        AddState(x, x.Data!.Length / 2);
                        if (x.End != i)
                        {
                            AddState(x, x.Data.Length);
                        }
                    }

                    if (i < completed.Length)
                    {
                        Apply(files, completed[i], completed[i].Data?.Length ?? 0);
                    }

                    void AddState(Operation operation, int length)
                    {
                        var state = new Dictionary<string, byte[]>(files);
                        Apply(state, operation, length);
                        states.Add(($"{i} + {operation} {length}", state));
                    }
                }
            }

            return states;

            static void Apply(Dictionary<string, byte[]> files, Operation operation, int length)
            {
                if (operation.Data is not null)
                {
                    files[operation.Path] = operation.Data[..length];
                }
                else
                {
                    files.Remove(operation.Path);
                }
            }
        }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type is not (FilerWork.WorkType.Write or FilerWork.WorkType.Delete))
            {
                await base.ProcessJobAsync(work, cancellationToken);
                return;
            }

            var path = Path.GetRelativePath(directory, Path.Combine(directory, work.Path)).Replace('\\', '/');
            var operation = new Operation(path, work.Type == FilerWork.WorkType.Write ? work.WriteData.Memory.ToArray() : null);
            Assert.Equal((0, true), (work.Offset, work.Truncate || work.Type == FilerWork.WorkType.Delete)); // The whole file is written.
            using (this.lockObject.EnterScope())
            {
                operation.Start = this.time;
                this.operations.Add(operation);
            }

            if (slowFiles.Length > 0 && path.StartsWith(slowFiles, StringComparison.Ordinal))
            {// Long texts are written after the files that refer to them, unless the control waits.
                await Task.Delay(operation.Data?.Length >= LongLength ? 200 : 30, CancellationToken.None);
            }

            await base.ProcessJobAsync(work, cancellationToken);
            using (this.lockObject.EnterScope())
            {
                operation.End = this.time++;
            }
        }

        private sealed class Operation(string path, byte[]? data)
        {
            public string Path => path;

            public byte[]? Data => data; // Null if the file is deleted.

            public int Start { get; set; }

            public int End { get; set; } = int.MaxValue;

            public override string ToString()
                => (data is null ? "Delete " : "Write ") + path;
        }
    }
}
