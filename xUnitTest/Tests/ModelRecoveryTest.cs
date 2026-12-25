// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Supplement;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.RepeatableRead)]
public partial record ModelRecord
{
    public ModelRecord()
    {
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Unordered)]
    private int id;

    [Key(1, PropertyName = "Text")]
    private string text = string.Empty;
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class ModelItem
{
    public ModelItem()
    {
    }

    public ModelItem(int id)
    {
        this.id = id;
    }

    [Key(0, PropertyName = "Id", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    [Link(Unique = true, Primary = true, Type = ChainType.Ordered)]
    private int id;

    [Key(1)]
    public partial int Value { get; set; }

    [Key(2, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ModelDocument> point = new();

    [Key(3, PropertyName = "Blob", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<string> blob = new();
}

[TinyhandObject(Structural = true)]
public partial class ModelDocument
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;

    [Key(2, PropertyName = "Records", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ModelRecord.GoshujinClass records = new();

    [Key(3, PropertyName = "Items", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private ModelItem.GoshujinClass items = new();

    [Key(4, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ModelDocument> point = new();

    [Key(5, PropertyName = "Collection", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<ModelRecord.GoshujinClass> collection = new();
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.ReadCommitted)]
public partial class ModelPoint : StoragePoint<ModelDocument>
{
    [Key(1)]
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered)]
    public int Id { get; private set; }
}

/// <summary>
/// Applies random operations to several crystals, terminates the session at any file operation, damages files, and compares the restored data with a model.<br/>
/// The model knows all states of each crystal and of each storage point, and the oldest of them that may be restored.
/// </summary>
public class ModelRecoveryTest
{
    private const int LargeLength = 20_000; // Exceeds the maximum length of a journal record.
    private const int MediumLength = 6_000;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(0)]
    [InlineData(100_000)]
    [InlineData(200_000)]
    [InlineData(300_000)]
    public async Task RestoredDataIsAllowedByTheModel(int firstSeed)
    {// Set CRYSTALDATA_RANDOM_SEEDS to test more patterns, and CRYSTALDATA_RANDOM_OFFSET to start from a different one. To reduce a failure, set CRYSTALDATA_RANDOM_SKIP to the numbers of the steps to be skipped (e.g. 0,1,5).
        var numberOfSeeds = GetVariable("CRYSTALDATA_RANDOM_SEEDS", 2);
        firstSeed += GetVariable("CRYSTALDATA_RANDOM_OFFSET", 0);
        List<Exception> exceptions = new();
        for (var i = 0; i < numberOfSeeds; i++)
        {
            try
            {
                await new Session(firstSeed + i).Run();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                exceptions.Add(ex);
            }
        }

        if (exceptions.Count > 0)
        {
            throw new AggregateException(exceptions);
        }

        static int GetVariable(string name, int defaultValue)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out var number) ? number : defaultValue;
    }

    private enum Kind
    {
        Document,
        Records,
        Text,
        Points,
    }

    /// <summary>
    /// The current data of a crystal or a storage point, without the data of the storage points in it.
    /// </summary>
    private sealed class Content
    {
        public int Value { get; set; }

        public string Text { get; set; } = string.Empty;

        public SortedDictionary<int, string> Records { get; } = new();

        public SortedDictionary<int, int> Items { get; } = new();

        public static Content From(object? data)
        {
            var content = new Content();
            switch (data)
            {
                case ModelDocument document:
                    content.Value = document.Value;
                    content.Text = document.Text;
                    AddRecords(document.Records);
                    using (document.Items.LockObject.EnterScope())
                    {
                        foreach (var x in document.Items)
                        {
                            content.Items.Add(x.Id, x.Value);
                        }
                    }

                    break;
                case ModelRecord.GoshujinClass records:
                    AddRecords(records);
                    break;
                case ModelPoint.GoshujinClass points:
                    foreach (var x in points.GetArray())
                    {
                        content.Items.Add(x.Id, 0);
                    }

                    break;
                case string text:
                    content.Text = text;
                    break;
            }

            return content;

            void AddRecords(ModelRecord.GoshujinClass records)
            {
                foreach (var x in records.GetArray())
                {
                    content.Records.Add(x.Id, x.Text);
                }
            }
        }

        public override string ToString()
        {// Data with default values may not exist after the recovery, so it is regarded as no data.
            var sb = new StringBuilder();
            if (this.Value != 0)
            {
                sb.Append(this.Value);
            }

            if (this.Text.Length > 0)
            {
                sb.Append('"').Append(Shorten(this.Text)).Append('"');
            }

            foreach (var x in this.Records)
            {
                sb.Append($"({x.Key} {Shorten(x.Value)})");
            }

            foreach (var x in this.Items)
            {
                sb.Append($"[{x.Key} {x.Value}]");
            }

            return sb.ToString();
        }

        private static string Shorten(string text)
        {
            var trimmed = text.TrimEnd('a');
            return text.Length == trimmed.Length ? text : $"{trimmed}~{text.Length}";
        }
    }

    /// <summary>
    /// A crystal, or a storage point, with its history.
    /// </summary>
    private sealed class Node(Kind kind, Node? parent, char member, int id)
    {
        public Kind Kind => kind;

        public Node? Parent => parent;

        /// <summary>
        /// Gets the location in the parent: p: the point of a document, c: its collection, i: the point of an item, b: the blob of an item, s: a point in a set.
        /// </summary>
        public char Member => member;

        public int Id => id;

        public string Name { get; init; } = parent is null ? string.Empty : $"{parent.Name}/{member}{(id == 0 ? string.Empty : id)}";

        /// <summary>
        /// Gets the storage points in the data, and the index of the first state that contains them. If the data is replaced as a whole, its storage points are replaced, too.
        /// </summary>
        public List<(int Start, Dictionary<(char Member, int Id), Node> Children)> Generations { get; } = [(0, new())];

        public Content Content { get; set; } = new();

        /// <summary>
        /// Gets all states since the creation. States that are not restored are removed.
        /// </summary>
        public List<string> States { get; } = [string.Empty];

        /// <summary>
        /// Gets the indexes of the states after changes that are too large for the journal, or are not recorded, because there is no storage.
        /// </summary>
        public List<int> Gaps { get; } = new();

        /// <summary>
        /// Gets or sets the index of the state after the last change that was certainly too large for the journal: large storage points in a new object can be moved to the storage before the object is recorded.
        /// </summary>
        public int LastLargeChange { get; set; } = -1;

        /// <summary>
        /// Gets the indexes of the states in the files whose locations are known after a crash.
        /// </summary>
        public List<int> Saves { get; } = [0];

        /// <summary>
        /// Gets or sets the index of the state in the latest file whose location is known without the journal.
        /// </summary>
        public int ListedSave { get; set; }

        /// <summary>
        /// Gets or sets the index of the state in a file whose location has not been written.
        /// </summary>
        public int UnlistedSave { get; set; } = -1;

        /// <summary>
        /// Gets or sets the index of the state whose changes have been written to the journal.
        /// </summary>
        public int Journaled { get; set; }

        /// <summary>
        /// Gets or sets the index of the state that has been restored: it must be restored again if no file is damaged.
        /// </summary>
        public int Floor { get; set; }

        /// <summary>
        /// Gets or sets the index of the first state that is the base of the current changes in the journal. The changes after older files may not be complete.
        /// </summary>
        public int Unbroken { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether a journal file has been damaged since the data was loaded.
        /// </summary>
        public bool IsJournalDamaged { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the latest records of the journal have been lost since the data was loaded.
        /// </summary>
        public bool IsJournalCut { get; set; }

        /// <summary>
        /// Gets or sets the index of the state of the parent that refers to this point.
        /// </summary>
        public int Attached { get; set; } = int.MaxValue;

        /// <summary>
        /// Gets or sets a value indicating whether the crystal is loaded.
        /// </summary>
        public bool IsLoaded { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the storage points of the crystal have their own files.
        /// </summary>
        public bool HasStorage { get; set; } = true;

        public bool IsDeleted { get; set; }

        public int Last => this.States.Count - 1;

        public Node GetRoot()
            => parent is null ? this : parent.GetRoot();

        public Node GetChild(char member, int id, int generation = -1)
        {
            var children = this.Generations[generation < 0 ? ^1 : generation].Children;
            if (!children.TryGetValue((member, id), out var child))
            {
                child = new(member == 'b' ? Kind.Text : (member == 'c' ? Kind.Records : Kind.Document), this, member, id);
                children.Add((member, id), child);
            }

            return child;
        }

        /// <summary>
        /// Gets this node and all nodes that have ever existed in it.
        /// </summary>
        /// <returns>The nodes.</returns>
        public IEnumerable<Node> GetAll()
            => this.Generations.SelectMany(x => x.Children.Values).SelectMany(x => x.GetAll()).Prepend(this);

        /// <summary>
        /// Gets the storage points in the current state that may have data.
        /// </summary>
        /// <returns>The nodes.</returns>
        public IEnumerable<Node> GetCurrentChildren()
            => this.Generations[^1].Children.Values.Where(x => x.Id == 0 || this.Content.Items.ContainsKey(x.Id)).ToArray();

        /// <summary>
        /// Gets this node and all nodes in the current state.
        /// </summary>
        /// <returns>The nodes.</returns>
        public IEnumerable<Node> GetCurrent()
            => this.GetCurrentChildren().SelectMany(x => x.GetCurrent()).Prepend(this);

        /// <summary>
        /// Gets all storage points in the current state.
        /// </summary>
        /// <returns>The member and the identifier of each storage point.</returns>
        public IEnumerable<(char Member, int Id)> GetPoints()
            => this.Kind switch
            {
                Kind.Document => this.Content.Items.Keys.SelectMany(x => new[] { ('i', x), ('b', x), }).Prepend(('c', 0)).Prepend(('p', 0)),
                Kind.Points => this.Content.Items.Keys.Select(x => ('s', x)),
                _ => [],
            };

        public void Change(bool isLarge)
        {
            this.States.Add(this.Content.ToString());
            if (isLarge || (parent is not null && !this.GetRoot().HasStorage))
            {
                this.Gaps.Add(this.Last);
            }
        }

        /// <summary>
        /// Replaces the data as a whole.
        /// </summary>
        /// <param name="content">The new data.</param>
        /// <param name="isLarge">Whether the change is too large for the journal.</param>
        public void Replace(Content content, bool isLarge)
        {
            this.Content = content;
            this.Change(isLarge);
            this.Generations.Add((this.Last, new()));
        }

        /// <summary>
        /// Adds a record without data: it exists as soon as its first writer has been created.
        /// </summary>
        /// <param name="id">The identifier.</param>
        /// <returns><see langword="true"/> if there was no record.</returns>
        public bool CreateRecord(int id)
        {
            var isCreated = this.Content.Records.TryAdd(id, string.Empty);
            if (isCreated)
            {
                this.Change(false);
            }

            return isCreated;
        }

        public void Attach()
        {
            if (parent is not null && this.Attached == int.MaxValue)
            {// The identifier of the point is a change of the parent.
                parent.Change(false);
                this.Attached = parent.Last;
            }
        }

        /// <summary>
        /// Removes the later files from the history.
        /// </summary>
        /// <param name="state">The state in the latest file that is not damaged.</param>
        public void UsePreviousSave(string state)
        {
            var index = Math.Max(this.States.IndexOf(state), 0); // If the state is unknown, the file is also damaged.
            this.Saves.RemoveAll(x => x > index);
            this.Saves.Add(index);
            this.ListedSave = Math.Min(this.ListedSave, index);
            this.Floor = 0;
        }

        /// <summary>
        /// Gets the index of the oldest state that may be restored.
        /// </summary>
        /// <returns>The index.</returns>
        public int GetMinimum()
        {
            var save = this.Saves[^1];
            var index = save;
            if (save < this.Journaled && save >= this.Unbroken)
            {// The changes are applied up to the first one that is too large.
                index = this.Journaled;
                foreach (var x in this.Gaps)
                {
                    if (x > save && x <= index)
                    {
                        index = x - 1;
                    }
                }
            }

            return Math.Max(index, this.Floor);
        }

        public override string ToString()
            => $"{this.Name} States: {string.Join(" | ", this.States.Select((x, i) => $"{i}:{x}"))}, Gaps: {string.Join(' ', this.Gaps)}, Saves: {string.Join(' ', this.Saves)}, Listed: {this.ListedSave}, Unlisted: {this.UnlistedSave}, Journaled: {this.Journaled}, Floor: {this.Floor}, Unbroken: {this.Unbroken}, Attached: {this.Attached}";
    }

    /// <summary>
    /// The data of a crystal or a storage point in the current session.
    /// </summary>
    private sealed class LiveData
    {
        public Content Content { get; private init; } = new();

        public Dictionary<(char Member, int Id), LiveData?> Children { get; } = new();

        public static async Task<LiveData?> From(object? data)
        {
            if (data is null)
            {
                return default;
            }

            var live = new LiveData { Content = Content.From(data), };
            if (data is ModelDocument document)
            {
                live.Children.Add(('p', 0), await From(await document.Point.TryGet(Timeout, default)));
                live.Children.Add(('c', 0), await From(await document.Collection.TryGet(Timeout, default)));
                foreach (var x in document.Items.ToArray())
                {
                    live.Children.Add(('i', x.Id), await From(await x.Point.TryGet(Timeout, default)));
                    live.Children.Add(('b', x.Id), await From(await x.Blob.TryGet(Timeout, default)));
                }
            }
            else if (data is ModelPoint.GoshujinClass points)
            {
                foreach (var x in points.GetArray())
                {
                    live.Children.Add(('s', x.Id), await From(await x.TryGet(Timeout, default)));
                }
            }

            return live;
        }
    }

    /// <summary>
    /// A local filer that stops writing at a random operation, as if the process had been terminated.
    /// </summary>
    private sealed class MortalFiler : LocalFiler
    {
        private volatile TaskCompletionSource? pause;
        private int numberOfOperations;
        private int remaining = int.MaxValue;
        private bool isTorn;

        public MortalFiler(CrystalControl control)
            : base(control.Root)
        {
            typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);
        }

        public bool IsDead => Volatile.Read(ref this.remaining) <= 0;

        /// <summary>
        /// Gets the file that has been written in part.
        /// </summary>
        public string? DamagedFile { get; private set; }

        /// <summary>
        /// Stops writing after some operations.
        /// </summary>
        /// <param name="operations">The number of operations that are completed.</param>
        /// <param name="isTorn">Whether the next write is executed in part.</param>
        public void Die(int operations, bool isTorn)
        {
            this.isTorn = isTorn;
            Volatile.Write(ref this.remaining, operations);
        }

        /// <summary>
        /// Executes an action while no file operation is in progress. Otherwise, the directory of a new file can be created again at the moment when it is moved.
        /// </summary>
        /// <param name="action">The action.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public async Task RunExclusively(Action action)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            this.pause = source;
            Interlocked.MemoryBarrier();
            try
            {
                while (Volatile.Read(ref this.numberOfOperations) > 0)
                {
                    await Task.Delay(1, TestContext.Current.CancellationToken);
                }

                action();
            }
            finally
            {
                this.pause = null;
                source.SetResult();
            }
        }

        protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.numberOfOperations);
            while (this.pause is { } source)
            {
                Interlocked.Decrement(ref this.numberOfOperations);
                await source.Task;
                Interlocked.Increment(ref this.numberOfOperations);
            }

            try
            {
                await this.ProcessJob(work, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref this.numberOfOperations);
            }
        }

        private async Task ProcessJob(FilerWork work, CancellationToken cancellationToken)
        {
            if (work.Type is not FilerWork.WorkType.Read and not FilerWork.WorkType.List && Volatile.Read(ref this.remaining) != int.MaxValue)
            {
                var number = Interlocked.Decrement(ref this.remaining);
                if (number < 0)
                {
                    if (number == -1 && this.isTorn && work.Type == FilerWork.WorkType.Write)
                    {
                        try
                        {
                            using var handle = File.OpenHandle(this.GetQueuePath(work.Path), FileMode.OpenOrCreate, FileAccess.Write);
                            RandomAccess.Write(handle, work.WriteData.Memory.Span[..(work.WriteData.Memory.Length / 2)], work.Offset);
                        }
                        catch (IOException)
                        {// The directory does not exist.
                        }

                        this.DamagedFile = work.Path;
                    }

                    typeof(FilerWork).GetMethod("ReturnWriteData", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(work, null);
                    typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, CrystalResult.Success); // Nobody can notice it.
                    return;
                }
            }

            await base.ProcessJobAsync(work, cancellationToken);
        }
    }

    private sealed class Session
    {
        private readonly int seed;
        private readonly int numberOfSteps;
        private readonly bool hasBackup;
        private readonly bool isLimited; // Old journal files are deleted as soon as their changes have been saved.
        private readonly bool isBusy; // The background task saves and releases data all the time.
        private readonly bool isStorageAdded; // The storage points are stored in the crystals at first.
        private readonly bool isExtraUnmanaged;
        private readonly bool isExtraShared; // Whether the crystal created at run time uses the storage of the others.
        private readonly RecoveryScope scope;
        private readonly HashSet<int> skippedSteps = new();
        private readonly List<string> operations = new();

        private readonly Node main = new(Kind.Document, null, ' ', 0) { Name = "Main", };
        private readonly Node records = new(Kind.Records, null, ' ', 0) { Name = "Records", };
        private readonly Node points = new(Kind.Points, null, ' ', 0) { Name = "Points", };
        private Node extra = new(Kind.Document, null, ' ', 0) { Name = "Extra", };

        private Random random;
        private CrystalControl control = default!;
        private MortalFiler filer = default!;
        private ICrystal<ModelDocument>? extraCrystal;
        private int counter;
        private int numberOfStores; // The number of operations that may have saved storage points since the storage map was saved.
        private bool isJournalLost;
        private bool isSaved; // Whether the crystal that is being verified has been loaded without changes.
        private bool isFinished;
        private bool isMoving; // Whether data may still be moved from the crystals to the storage.
        private bool isItemDeleted; // The order of the items in an unordered collection can be different after they have been loaded, so the snapshots cannot be compared.
        private bool isCrystalRedundant; // Whether each location contains the latest data.
        private bool isJournalRedundant;
        private bool isStorageRedundant;
        private bool isStorageLost;
        private bool isJournalDamaged;
        private bool isSupplementLost; // Without the supplement, damaged files cannot be distinguished from files that are not necessary.
        private bool isDamaged; // Whether a snapshot or a journal file has been damaged. The supplement contains the information that the next files do not require the lost records.
        private bool isExtraGivenUp; // Whether changes in the journal were not applied before a clean shutdown.
        private string? movedDirectory; // The location that is not available.

        public Session(int seed)
        {
            this.seed = seed;
            this.random = new(seed);
            this.numberOfSteps = 40 + this.random.Next(60);
            this.hasBackup = this.random.Next(4) == 0;
            this.isLimited = this.random.Next(4) == 0;
            this.isExtraUnmanaged = this.random.Next(3) == 0;
            this.isExtraShared = this.random.Next(2) == 0;
            this.isBusy = this.random.Next(4) == 0;
            this.isStorageAdded = new Random(~seed).Next(5) == 0;
            this.scope = new()
            {
                HasBackup = this.hasBackup,
                HasStorage = !this.isStorageAdded,
                NumberOfHistoryFiles = this.random.Next(1, 4),
                StorageHistoryFiles = this.random.Next(1, 4),
                JournalCapacity = this.isLimited ? 0 : null,
                JournalFileLength = this.random.Next(2) == 0 ? 4_096 : null,
                JournalSaveInterval = this.isBusy ? 50 : int.MaxValue,
                Options = new()
                {
                    SaveDelay = TimeSpan.FromSeconds(this.isBusy ? 1 : 60),
                    MemoryUsageLimit = this.isBusy ? 1 : CrystalOptions.DefaultMemoryUsageLimit,
                    FilerTimeout = TimeSpan.FromSeconds(60),
                    TimeoutUntilForcedRelease = TimeSpan.FromMinutes(10),
                    BackupSupplementFile = this.hasBackup ? new LocalFileConfiguration("backup/Supplement") : null!,
                },
                Preparing = x => this.filer = new(x),
            };

            foreach (var x in (Environment.GetEnvironmentVariable("CRYSTALDATA_RANDOM_SKIP") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                this.skippedSteps.Add(int.Parse(x));
            }
        }

        private IEnumerable<Node> Roots => [this.main, this.records, this.points, this.extra];

        public async Task Run()
        {
            try
            {
                await this.RunSteps();
            }
            catch
            {
                try
                {
                    await this.scope.DisposeAsync();
                }
                catch (Exception)
                {// The first failure is reported.
                }

                throw;
            }

            await this.scope.DisposeAsync();
        }

        #region Data access

        private static object? GetPoint(Node node, object parent)
            => node.Member switch
            {
                'p' => ((ModelDocument)parent).Point,
                'c' => ((ModelDocument)parent).Collection,
                'i' => FindItem((ModelDocument)parent, node.Id)?.Point,
                'b' => FindItem((ModelDocument)parent, node.Id)?.Blob,
                _ => ((ModelPoint.GoshujinClass)parent).GetObject(node.Id),
            };

        private static ModelItem? FindItem(ModelDocument document, int id)
        {
            using (document.Items.LockObject.EnterScope())
            {
                return document.Items.IdChain.FindFirst(id);
            }
        }

        private static async Task<object?> TryGet(object? point)
            => point switch
            {
                StoragePoint<ModelDocument> x => await x.TryGet(Timeout, default),
                StoragePoint<ModelRecord.GoshujinClass> x => await x.TryGet(Timeout, default),
                StoragePoint<string> x => await x.TryGet(Timeout, default),
                _ => null,
            };

        private static void Unlock(Stack<IDisposable> scopes)
        {
            while (scopes.TryPop(out var scope))
            {
                scope.Dispose();
            }
        }

        private static async Task<string> ReadSnapshot(string path)
        {
            var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            return Path.GetFileName(path).Split('.')[0] switch
            {
                "Records" => Read<ModelRecord.GoshujinClass>(),
                "Points" => Read<ModelPoint.GoshujinClass>(),
                _ => Read<ModelDocument>(),
            };

            string Read<TData>()
                where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
                => Content.From(SerializeHelper.TryDeserialize<TData>(bytes, SaveFormat.Binary, false, default).Data).ToString();
        }

        private static void SetDeleted(Node node)
        {
            foreach (var x in node.GetCurrentChildren())
            {
                if (x.Member is 'p' or 'c' && !x.IsDeleted)
                {
                    SetDeleted(x);
                }
            }

            node.Replace(new(), false);
            node.IsDeleted = true;
        }

        private object GetRootData(Node node)
        {
            if (node == this.main)
            {
                return this.control.GetCrystal<ModelDocument>().Data;
            }
            else if (node == this.records)
            {
                return this.control.GetCrystal<ModelRecord.GoshujinClass>().Data;
            }
            else if (node == this.points)
            {
                return this.control.GetCrystal<ModelPoint.GoshujinClass>().Data;
            }
            else
            {
                return this.extraCrystal!.Data;
            }
        }

        private ICrystal GetCrystal(Node node)
        {
            if (node == this.main)
            {
                return this.control.GetCrystal<ModelDocument>();
            }
            else if (node == this.records)
            {
                return this.control.GetCrystal<ModelRecord.GoshujinClass>();
            }
            else if (node == this.points)
            {
                return this.control.GetCrystal<ModelPoint.GoshujinClass>();
            }
            else
            {
                return this.extraCrystal!;
            }
        }

        /// <summary>
        /// Locks a node and the nodes that contain it.
        /// </summary>
        /// <param name="node">The node.</param>
        /// <param name="factory">Creates the data if it does not exist.</param>
        /// <returns>The scopes, and the data, or <see langword="null"/> if the point has been deleted.</returns>
        private async Task<(Stack<IDisposable> Scopes, object? Data, DataScopeResult Result)> Lock(Node node, Func<object>? factory = default)
        {
            if (node.Parent is null)
            {
                return (new(), this.GetRootData(node), DataScopeResult.Retrieved);
            }

            var (scopes, parent, _) = await this.Lock(node.Parent);
            object? data = default;
            var result = DataScopeResult.Obsolete;
            if (parent is not null)
            {
                switch (GetPoint(node, parent))
                {
                    case StoragePoint<ModelDocument> point:
                        {
                            var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, Timeout, factory: factory is null ? null : _ => (ModelDocument)factory());
                            (data, result) = Add(dataScope, dataScope.IsValid, dataScope.Data, dataScope.Result);
                            break;
                        }

                    case StoragePoint<ModelRecord.GoshujinClass> point:
                        {
                            var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, Timeout, factory: factory is null ? null : _ => (ModelRecord.GoshujinClass)factory());
                            (data, result) = Add(dataScope, dataScope.IsValid, dataScope.Data, dataScope.Result);
                            break;
                        }

                    case StoragePoint<string> point:
                        {
                            var dataScope = await point.TryLock(AcquisitionMode.GetOrCreate, Timeout, factory: factory is null ? null : _ => (string)factory());
                            (data, result) = Add(dataScope, dataScope.IsValid, dataScope.Data, dataScope.Result);
                            break;
                        }

                    default:
                        Assert.Fail($"{node.Name} was not found.");
                        break;
                }

                if (data is null)
                {
                    Assert.True(result == DataScopeResult.Obsolete && node.IsDeleted, $"{node.Name}: {result}");
                }
                else
                {
                    if (result == DataScopeResult.Created && node.IsDeleted)
                    {// The crystal has been released. The point gets another identifier.
                        node.IsDeleted = false;
                        node.Attached = int.MaxValue;
                    }

                    node.Attach();
                }
            }

            return (scopes, data, result);

            (object? Data, DataScopeResult Result) Add(IDisposable dataScope, bool isValid, object? data, DataScopeResult result)
            {
                if (!isValid)
                {
                    return (default, result);
                }

                scopes.Push(dataScope);
                return (data, result);
            }
        }

        #endregion

        #region Verification

        /// <summary>
        /// Verifies that the data in the current session is the latest state.
        /// </summary>
        private async Task VerifyMemory()
        {
            foreach (var x in this.Roots)
            {
                if (x.IsLoaded)
                {
                    Verify(x, await LiveData.From(this.GetRootData(x)));
                }
            }

            static void Verify(Node node, LiveData? live)
            {
                var actual = live?.Content.ToString() ?? string.Empty;
                Assert.True(node.States[^1] == actual, $"Lost in memory: {actual}, {node}");
                foreach (var x in node.GetCurrentChildren())
                {
                    Verify(x, live?.Children[(x.Member, x.Id)]);
                }
            }
        }

        /// <summary>
        /// Determines whether the latest snapshot contains the data, and does not require lost records.
        /// </summary>
        private bool IsSaved(ICrystal crystal)
            => !(bool)crystal.GetType().GetField("requiresSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(crystal)! &&
            !(bool)typeof(ICrystal).Assembly.GetType("CrystalData.ICrystalInternal")!.GetMethod("HasUnsavedChanges")!.Invoke(crystal, null)!;

        private async Task VerifyRestored(Node root)
        {
            this.isSaved = this.IsSaved(this.GetCrystal(root)); // Reading the storage points can change the crystal.
            var error = this.Verify(root, await LiveData.From(this.GetRootData(root)), true, true);
            Assert.True(error is null, error);
            root.IsLoaded = true;
        }

        /// <summary>
        /// Verifies that the restored data is a state that existed, and that it is not older than necessary.
        /// </summary>
        /// <param name="node">The node.</param>
        /// <param name="live">The restored data.</param>
        /// <param name="isEnforced">Whether the changes that created the storage point must have been restored.</param>
        /// <param name="isAccepted">Whether new changes are based on the restored state.</param>
        /// <returns>The reason why the state is not allowed, or <see langword="null"/>.</returns>
        private string? Verify(Node node, LiveData? live, bool isEnforced, bool isAccepted)
        {
            var state = live?.Content.ToString() ?? string.Empty;
            var minimum = isEnforced ? node.GetMinimum() : 0;
            string? error = default;
            for (var i = node.Generations.Count - 1; i >= 0; i--)
            {// The same state can exist several times.
                var (start, children) = node.Generations[i];
                var end = i + 1 < node.Generations.Count ? node.Generations[i + 1].Start : node.States.Count;
                start = Math.Max(start, minimum);
                var index = start < end ? node.States.LastIndexOf(state, end - 1, end - start) : -1;
                if (index < 0)
                {
                    continue;
                }

                var points = (live is null ? children.Keys.Where(x => x.Id == 0) : live.Children.Keys).ToArray();
                string? childError = default;
                foreach (var x in points)
                {
                    var child = node.GetChild(x.Member, x.Id, i);
                    childError ??= this.Verify(child, live?.Children[x], isEnforced && child.Attached <= minimum, false);
                }

                if (childError is not null)
                {
                    error ??= childError;
                    continue;
                }

                if (isAccepted)
                {
                    Accept(i, index, points);
                }

                return null;
            }

            return error ?? $"Not allowed: {state}, Minimum: {minimum}, {node}, Parent: {node.Parent}";

            void Accept(int generation, int index, (char Member, int Id)[] points)
            {
                node.Generations.RemoveRange(generation + 1, node.Generations.Count - generation - 1);
                node.IsDeleted = false;
                node.LastLargeChange = -1;
                node.Content = live?.Content ?? new();
                node.States.RemoveRange(index + 1, node.States.Count - index - 1);
                node.Gaps.RemoveAll(x => x > index);
                node.Saves.RemoveAll(x => x > index);
                node.ListedSave = Math.Min(node.ListedSave, index);
                node.UnlistedSave = -1;
                if (index > node.Journaled)
                {// The changes may exist only in the file, so an older file is not sufficient.
                    node.Unbroken = index;
                }

                if (node.Parent is null && this.isSaved)
                {
                    var saved = node.Saves[^1];
                    var isWritten = state != node.States[saved] || node.States.FindIndex(saved, x => x != state) < 0; // Otherwise, the data has returned to the last saved state. It is not written again, so the snapshot still requires the journal.
                    if (node.IsJournalCut)
                    {// The snapshot may be newer than the journal, so an older one is not sufficient.
                        node.States.Add(state);
                        node.Unbroken = ++index;
                    }

                    if (isWritten)
                    {
                        node.Saves.Add(index);
                    }
                }
                else if (node.Parent is not null && node.IsJournalCut && node.Saves[^1] >= node.Unbroken)
                {// The latest file may be newer than the journal. It can also contain identifiers of other points, which are not a part of the state, so an older file is not sufficient.
                    node.States.Add(state);
                    node.Unbroken = ++index;
                    node.Saves.Add(index);
                }

                node.IsJournalCut = false;
                if (node.IsJournalDamaged)
                {// New changes can be restored only after the next save. The files before and after the loss must be distinguished.
                    node.IsJournalDamaged = false;
                    node.States.Add(state);
                    node.Unbroken = ++index;
                }
                else
                {
                    node.Unbroken = Math.Min(node.Unbroken, index);
                }

                node.Journaled = index;
                node.Floor = index;
                foreach (var x in node.Generations[^1].Children)
                {
                    if (!points.Contains(x.Key))
                    {
                        x.Value.Attached = int.MaxValue;
                        x.Value.Floor = 0;
                    }
                }

                foreach (var x in points)
                {
                    var child = node.GetChild(x.Member, x.Id);
                    this.Verify(child, live?.Children[x], isEnforced && child.Attached <= minimum, true);
                    child.Attached = child.States[^1].Length == 0 || this.isStorageAdded ? int.MaxValue : Math.Min(child.Attached, index);
                    if (child.States[^1].Length > 0)
                    {// The data may have been moved from the parent to the storage just now, which changes the parent.
                        child.Attach();
                    }
                }
            }
        }

        #endregion

        #region Session

        private CrystalConfiguration GetConfiguration<TData>(string name)
        {
            var configuration = this.scope.GetConfiguration<TData>(name);
            if (name == "Extra" && !this.isExtraShared && this.scope.HasStorage)
            {
                configuration = configuration with
                {
                    StorageConfiguration = new SimpleStorageConfiguration(
                        new LocalDirectoryConfiguration("storage-extra"),
                        this.hasBackup ? new LocalDirectoryConfiguration("backup/storage-extra") : null)
                    {
                        NumberOfHistoryFiles = this.scope.StorageHistoryFiles,
                    },
                };
            }

            return configuration;
        }

        private void Register(RecoveryScope.Registration registration)
        {
            registration.Context.AddCrystal<ModelDocument>(this.GetConfiguration<ModelDocument>("Main"));
            registration.Context.AddCrystal<ModelRecord.GoshujinClass>(this.GetConfiguration<ModelRecord.GoshujinClass>("Records"));
            if (this.scope.HasStorage)
            {// Without a storage, the data of derived storage points is not saved.
                registration.Context.AddCrystal<ModelPoint.GoshujinClass>(this.GetConfiguration<ModelPoint.GoshujinClass>("Points"));
            }
        }

        private async Task Start(bool isFirst)
        {
            this.extraCrystal = default;
            foreach (var x in this.Roots)
            {
                x.IsLoaded = false;
                x.HasStorage = this.scope.HasStorage;
            }

            this.isMoving = this.isStorageAdded && this.scope.HasStorage;

            while (!isFirst && !this.isDamaged && this.random.Next(6) == 0)
            {
                if (await this.StartWithLockedFiles())
                {
                    break;
                }
            }

            if (this.scope.HasStarted)
            {
                Assert.Equal(CrystalResult.Success, await this.scope.Control.PrepareAndLoad(false));
            }
            else
            {
                await this.scope.Start(this.Register);
            }

            this.control = this.scope.Control;
            await this.VerifyRestored(this.main);
            await this.VerifyRestored(this.records);
            if (this.scope.HasStorage)
            {
                await this.VerifyRestored(this.points);
            }

            if (isFirst || this.random.Next(4) != 0)
            {
                await this.LoadExtra();
            }
        }

        /// <summary>
        /// Starts the session while other programs use some files.
        /// </summary>
        /// <returns><see langword="true"/> if the session has started, or can be started again.</returns>
        private async Task<bool> StartWithLockedFiles()
        {
            var files = Directory.GetFiles(this.scope.RootDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
            var rate = this.random.Next(1, 8);
            var locks = files.Where(x => this.random.Next(rate) == 0).Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
            var method = this.random.Next(4);
            CrystalResult result;
            try
            {
                result = await this.scope.TryStart(this.Register);
                this.operations.Add($"Locked({string.Join(' ', locks.Select(x => Path.GetRelativePath(this.scope.RootDirectory, x.Name)))}, {result}, {method})");
                switch (method)
                {
                    case 0:
                        await this.scope.Control.StoreJournal();
                        break;
                    case 1:
                        try
                        {
                            await this.scope.Control.Store(TestContext.Current.CancellationToken);
                        }
                        catch (IOException)
                        {
                        }

                        break;
                }
            }
            finally
            {
                Array.ForEach(locks, x => x.Dispose());
            }

            if (method == 2)
            {
                await this.scope.Crash(false);
                return false;
            }

            return true;
        }

        private async Task LoadExtra()
        {
            this.ReturnDirectory(); // The crystal cannot be loaded while one of its directories is missing.
            this.operations.Add("LoadExtra");
            this.extraCrystal = this.control.CreateCrystal<ModelDocument>(this.GetConfiguration<ModelDocument>("Extra"), this.isExtraUnmanaged);
            Assert.Equal(CrystalResult.Success, await this.extraCrystal.PrepareAndLoad(false));
            await this.VerifyRestored(this.extra);
        }

        private void SetSaved(IEnumerable<(Node Node, int Index)> nodes)
        {
            this.numberOfStores = 0;
            this.isMoving = false;
            this.isSupplementLost = false;
            foreach (var (node, index) in nodes)
            {
                node.UnlistedSave = -1;
                node.Saves.Add(index);
                node.ListedSave = index;
                node.Journaled = Math.Max(node.Journaled, index);
            }
        }

        private void SetJournaled(IEnumerable<(Node Node, int Index)> nodes)
        {
            foreach (var (node, index) in nodes)
            {
                node.Journaled = Math.Max(node.Journaled, index);
                if (node.UnlistedSave >= 0)
                {
                    node.Saves.Add(node.UnlistedSave);
                    node.UnlistedSave = -1;
                }
            }
        }

        private (Node Node, int Index)[] GetIndexes()
            => this.Roots.Where(x => x.IsLoaded).SelectMany(x => x.GetCurrent()).Select(x => (x, x.Last)).ToArray();

        /// <summary>
        /// Gets the nodes that are saved by <see cref="CrystalControl.Store(CancellationToken)"/>.
        /// </summary>
        private (Node Node, int Index)[] GetManagedIndexes()
            => this.GetIndexes().Where(x => !this.isExtraUnmanaged || (this.extra.HasStorage ? x.Node : x.Node.GetRoot()) != this.extra).ToArray();

        private bool HasJournalLocation => this.movedDirectory is null || this.hasBackup;

        private async Task StoreJournal()
        {
            var nodes = this.GetIndexes();
            await this.control.StoreJournal();
            if (!this.filer.IsDead && this.HasJournalLocation)
            {// The changes of data that is being moved to the storage are lost if its first file has not been written.
                this.SetJournaled(this.isMoving ? nodes.Where(x => x.Node.Parent is null) : nodes);
            }
        }

        private async Task Store(bool isReleased, Func<Task>? action = default)
        {
            this.operations.Add(isReleased ? "StoreAndRelease" : "Store");
            this.numberOfStores++;
            var nodes = this.GetIndexes();
            var managedNodes = this.GetManagedIndexes();
            var task = isReleased ? this.control.StoreAndRelease(TestContext.Current.CancellationToken) : this.control.Store(TestContext.Current.CancellationToken);
            if (action is not null)
            {
                await action();
            }

            try
            {
                await task;
                Assert.Null(this.movedDirectory);
                if (!this.filer.IsDead)
                {
                    this.SetJournaled(nodes);
                    this.SetSaved(managedNodes);
                    this.isCrystalRedundant = this.extra.IsLoaded && !this.isExtraUnmanaged;
                    this.isJournalRedundant = true;
                    this.isStorageRedundant = !this.isStorageLost;
                }
            }
            catch (IOException) when (this.movedDirectory is not null)
            {
                this.operations.Add("(failed)");
                if (this.HasJournalLocation && !this.filer.IsDead)
                {
                    await this.StoreJournal();
                }
            }
        }

        private async Task Restart(string operation)
        {
            this.operations.Add(operation);
            this.ReturnDirectory();
            (Node Node, string Latest, string Previous)? damagedPoint = default;
            if (operation == "Stop")
            {
                if (this.extra.IsLoaded && this.isExtraUnmanaged && this.random.Next(2) == 0)
                {
                    await this.StoreCrystal(this.extra, StoreMode.StoreOnly);
                }

                var nodes = this.GetIndexes();
                var managedNodes = this.GetManagedIndexes();
                await this.scope.Stop(default);
                if (!this.filer.IsDead)
                {
                    this.SetJournaled(nodes);
                    this.SetSaved(managedNodes);
                    this.isCrystalRedundant = this.extra.IsLoaded && !this.isExtraUnmanaged;
                    this.isJournalRedundant = true;
                    this.isStorageRedundant = !this.isStorageLost;
                }

                if (!this.extra.IsLoaded)
                {// The changes in the journal are lost if they were not applied before the clean shutdown.
                    foreach (var x in this.extra.GetAll())
                    {
                        if (x.Parent is null)
                        {// If the latest snapshot was damaged later, these changes would be applied to the previous one.
                            x.Journaled = Math.Min(x.Journaled, x.Saves[^1]);
                            x.Floor = 0;
                            this.isExtraGivenUp = true;
                        }
                        else if (!this.isExtraShared || this.isStorageAdded)
                        {// The files listed in the storage map may have been replaced, or the crystal still contains the data that has been moved.
                            x.Saves.Clear();
                            x.Saves.Add(0);
                            x.ListedSave = x.Journaled = x.Floor = 0;
                        }
                    }
                }
            }
            else
            {
                if (operation == "Crash")
                {
                    await this.scope.StopBackgroundTask();
                    await this.StoreJournal();
                    if (!this.isDamaged && !this.isSupplementLost && this.random.Next(6) == 0)
                    {
                        damagedPoint = await this.SelectFiles();
                    }
                }

                await this.scope.Crash(false);
            }

            if (operation != "Crash" || this.filer.IsDead)
            {
                if (operation != "Stop" || this.filer.IsDead)
                {// The records after the last save of the journal have been lost, but newer files can exist. The backup can be older than the main files until the background task of the next session has written it.
                    this.isJournalLost = true;
                    this.isJournalRedundant = false;
                    if (this.filer.IsDead)
                    {
                        this.isCrystalRedundant = this.isStorageRedundant = false;
                    }

                    foreach (var x in this.Roots.SelectMany(x => x.GetAll()))
                    {
                        x.UnlistedSave = -1;
                        x.Unbroken = Math.Max(x.Unbroken, x.Saves[^1]);
                        x.IsJournalCut = true;
                        x.IsJournalDamaged |= this.filer.DamagedFile?.Contains("journal") == true;
                    }
                }
            }

            this.isDamaged |= this.filer.DamagedFile?.Contains("journal") == true;
            if (this.filer.DamagedFile?.Contains("Supplement") == true)
            {
                this.isSupplementLost = true;
                if (this.isExtraGivenUp)
                {// It is no longer known that the changes in the journal are not necessary.
                    this.isFinished = true;
                    return;
                }
            }

            if (this.random.Next(2) == 0)
            {
                this.scope.AgeFiles();
            }

            if (damagedPoint is { } point)
            {
                await this.DamagePoint(point.Node, point.Latest, point.Previous);
            }
            else if (!this.filer.IsDead)
            {
                await this.DamageFiles();
            }

            if (this.random.Next(4) == 0)
            {
                this.scope.NumberOfHistoryFiles = this.random.Next(1, 4);
                this.operations.Add($"Histories({this.scope.NumberOfHistoryFiles})");
            }

            this.scope.SaveFormat = this.random.Next(2) == 0 ? SaveFormat.Utf8 : SaveFormat.Binary;
            await this.Start(false);
            if (damagedPoint is not null)
            {// If the data was restored from the journal, the damaged file has not been read, and has not been replaced.
                this.isFinished = true;
            }
            else if (this.random.Next(4) == 0)
            {// Directly after the recovery
                await this.Restart(this.random.Next(3) switch { 0 => "Stop", 1 => "Crash", _ => "CrashWithoutJournal", });
            }
        }

        private async Task DamageFiles()
        {
            // The supplement does not exist until the data has been saved for the first time.
            this.isSupplementLost |= !File.Exists(Path.Combine(this.scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName)) &&
                !File.Exists(Path.Combine(this.scope.BackupDirectory, "Supplement"));
            var n = this.isSupplementLost ? 3 : this.random.Next(12);
            switch (n)
            {
                case 0:
                case 1:
                    await this.DamageSnapshot();
                    break;
                case 2:
                    await this.DamageJournal();
                    break;
                case 3 when this.hasBackup:
                    this.LoseLocation();
                    break;
                case 4 when !this.isExtraGivenUp && !this.isDamaged:
                    this.operations.Add("LoseSupplement");
                    this.isSupplementLost = true;
                    foreach (var x in Directory.GetFiles(this.scope.RootDirectory, "CrystalData.Supplement*"))
                    {
                        File.Delete(x);
                    }

                    break;
            }
        }

        private async Task DamageSnapshot()
        {
            var node = this.Roots.ElementAt(this.random.Next(4));
            var name = node == this.extra ? "Extra" : node.Name;
            var files = this.scope.GetSnapshots(this.scope.DataDirectory, name);
            if (files.Length < 2 || this.isJournalDamaged || this.isStorageAdded || (node == this.extra && (this.isExtraGivenUp || this.isJournalLost)))
            {// The older snapshots of a crystal that is loaded later can be ahead of the journal, which has lost its latest records.
                return;
            }

            await this.Damage(files[^1]);
            if (this.hasBackup)
            {
                var backupFiles = this.scope.GetSnapshots(this.scope.BackupDirectory, name);
                if (this.isCrystalRedundant && this.random.Next(2) == 0)
                {// The backup is used.
                    return;
                }

                foreach (var x in backupFiles.Where(x => string.CompareOrdinal(Path.GetFileName(x), Path.GetFileName(files[^1])) >= 0))
                {
                    await this.Damage(x);
                }
            }

            this.UsePreviousSave(node, await ReadSnapshot(files[^2]));
        }

        /// <summary>
        /// Selects a storage point with several files.
        /// </summary>
        private async Task<(Node Node, string Latest, string Previous)?> SelectFiles()
        {
            if (this.isStorageAdded)
            {
                return default;
            }

            var nodes = this.Roots.Where(x => x.IsLoaded).SelectMany(x => x.GetCurrent()).Where(x => x.Parent is not null && !x.IsDeleted).ToArray();
            for (var i = 0; i < 10 && nodes.Length > 0; i++)
            {
                var node = nodes[this.random.Next(nodes.Length)];
                var point = await this.GetData(node.Parent!) is { } parent ? GetPoint(node, parent) : null;
                var type = point is ModelPoint ? typeof(StoragePoint<ModelDocument>) : point?.GetType();
                if (type?.GetField("storageObject", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(point) is { } storageObject &&
                    GetPath("storageId0") is { } latest &&
                    GetPath("storageId1") is { } previous)
                {
                    return (node, latest, previous);
                }

                string? GetPath(string name)
                {
                    var storageId = (StorageId)storageObject.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storageObject)!;
                    var file = (uint)(storageId.FileId >> 32);
                    var directory = node.GetRoot() == this.extra && !this.isExtraShared ? "storage-extra" : "storage";
                    return storageId.IsValid ? Path.Combine(this.scope.RootDirectory, directory, (file >> 24).ToString("x2"), (file & 0xFF_FFFF).ToString("x6")) : null;
                }
            }

            return default;
        }

        private async Task DamagePoint(Node node, string latest, string previous)
        {
            this.operations.Add($"DamagePoint({node.Name})");
            var state = File.Exists(previous) ? await ReadFile() : string.Empty;
            await this.Damage(latest);
            var backupPath = Path.Combine(this.scope.BackupDirectory, Path.GetRelativePath(this.scope.RootDirectory, latest));
            if (File.Exists(backupPath))
            {
                await this.Damage(backupPath);
            }

            this.UsePreviousSave(node, state);

            async Task<string> ReadFile()
            {
                var bytes = await File.ReadAllBytesAsync(previous, TestContext.Current.CancellationToken);
                object? data = node.Kind switch
                {
                    Kind.Text => TinyhandSerializer.Deserialize<string>(bytes),
                    Kind.Records => TinyhandSerializer.DeserializeObject<ModelRecord.GoshujinClass>(bytes),
                    _ => TinyhandSerializer.DeserializeObject<ModelDocument>(bytes),
                };
                return Content.From(data).ToString();
            }
        }

        private void UsePreviousSave(Node node, string state)
        {
            node.UsePreviousSave(state);
            if (this.isLimited || node.Saves[^1] < node.Unbroken)
            {// The records after the older file may have been deleted, so the changes are lost. New ones require another file.
                node.Unbroken = Math.Max(node.Unbroken, node.Saves[^1] + 1);
                node.IsJournalDamaged = true;
            }
        }

        private async Task DamageJournal()
        {
            var files = Directory.GetFiles(this.scope.JournalDirectory).Order(StringComparer.Ordinal).ToArray();
            if (files.Length == 0)
            {
                return;
            }

            this.isJournalLost = this.isJournalDamaged = true;
            var path = files[this.random.Next(files.Length)];
            await this.Damage(path);
            var backupPath = Path.Combine(this.scope.JournalBackupDirectory, Path.GetFileName(path));
            if (File.Exists(backupPath))
            {
                await this.Damage(backupPath);
            }

            foreach (var x in this.Roots.SelectMany(x => x.GetAll()))
            {
                if (x.Parent is not null)
                {
                    if (this.isBusy || this.isStorageAdded || this.numberOfStores >= this.scope.StorageHistoryFiles || x.Gaps.Exists(y => y > x.ListedSave))
                    {// The file in the storage map has been replaced, or the crystal still contains the data that has been moved.
                        x.ListedSave = 0;
                    }

                    x.Saves.RemoveAll(y => y > x.ListedSave);
                }

                x.Journaled = x.Saves[^1];
                x.Floor = 0;
                x.Unbroken = int.MaxValue;
                x.IsJournalDamaged = true;
            }
        }

        private async Task Damage(string path)
        {
            this.isDamaged = true;
            var n = this.random.Next(3);
            this.operations.Add($"Damage({Path.GetRelativePath(this.scope.RootDirectory, path)}, {n})");
            switch (n)
            {
                case 0:
                    File.Delete(path);
                    break;
                case 1:
                    await File.WriteAllTextAsync(path, "Damaged", TestContext.Current.CancellationToken);
                    break;
                default:
                    using (var stream = new FileStream(path, FileMode.Open))
                    {
                        stream.SetLength(stream.Length / 2);
                    }

                    break;
            }
        }

        /// <summary>
        /// Deletes one of two locations that contain the same data.
        /// </summary>
        private void LoseLocation()
        {
            var isMain = this.random.Next(2) == 0;
            var n = this.random.Next(3);
            if (n == 0 && this.isCrystalRedundant)
            {
                this.isCrystalRedundant = false;
                Delete(isMain ? this.scope.DataDirectory : this.scope.BackupDirectory, SearchOption.TopDirectoryOnly);
            }
            else if (n == 1 && this.isJournalRedundant)
            {
                this.isJournalRedundant = false;
                Delete(isMain ? this.scope.JournalDirectory : this.scope.JournalBackupDirectory, SearchOption.AllDirectories);
            }
            else if (n == 2 && this.isStorageRedundant)
            {
                this.isStorageRedundant = false;
                this.isStorageLost = true;
                Delete(isMain ? this.scope.StorageDirectory : Path.Combine(this.scope.BackupDirectory, "storage"), SearchOption.AllDirectories);
            }

            void Delete(string directory, SearchOption option)
            {
                this.operations.Add($"Lose({Path.GetRelativePath(this.scope.RootDirectory, directory)})");
                foreach (var x in Directory.Exists(directory) ? Directory.GetFiles(directory, "*", option) : [])
                {
                    if (Path.GetFileName(x) != "Supplement")
                    {
                        File.Delete(x);
                    }
                }
            }
        }

        private void ReturnDirectory()
        {
            if (this.movedDirectory is { } directory)
            {
                this.operations.Add("Return");
                Directory.Move(directory + "-moved", directory);
                this.movedDirectory = default;
            }
        }

        #endregion

        #region Operation

        private string CreateText(out bool isLarge)
        {
            var n = this.random.Next(12);
            isLarge = n == 0;
            return $"{++this.counter}{new string('a', n == 0 ? LargeLength : (n == 1 ? MediumLength : 0))}";
        }

        private Node SelectNode()
        {
            var roots = this.Roots.Where(x => x.IsLoaded).ToArray();
            var node = roots[this.random.Next(roots.Length)];
            while (this.random.Next(5) < 3)
            {
                var points = node.IsDeleted ? [] : node.GetPoints().ToArray();
                if (points.Length == 0)
                {
                    break;
                }

                var (member, id) = points[this.random.Next(points.Length)];
                node = node.GetChild(member, id);
            }

            return node;
        }

        private async Task RunSteps()
        {
            try
            {
                await this.Start(true);
                for (var i = 0; i < this.numberOfSteps && !this.isFinished; i++)
                {
                    if (!this.scope.HasStorage && i == this.numberOfSteps / 3)
                    {
                        this.operations.Add("AddStorage");
                        this.scope.HasStorage = true;
                        await this.Restart("Stop");
                    }

                    if (this.skippedSteps.Contains(i))
                    {
                        continue;
                    }

                    this.random = new((this.seed * 1_000) + i); // A step can be skipped without changing the others.
                    this.operations.Add($"#{i}");
                    await this.Operate();
                }

                if (this.isFinished)
                {
                    return;
                }

                this.operations.Add("End");
                this.random = new(this.seed);
                await this.VerifyMemory();
                await this.Restart("Crash");
                if (!this.isFinished)
                {
                    await this.Restart("Stop");
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Seed: {this.seed}, Histories: {this.scope.NumberOfHistoryFiles}/{this.scope.StorageHistoryFiles}, Backup: {this.hasBackup}, Limited: {this.isLimited}, FileLength: {this.scope.JournalFileLength}, Interval: {this.scope.JournalSaveInterval}, Extra: {this.isExtraUnmanaged}/{this.isExtraShared}, Steps: {this.numberOfSteps}, Operations: {string.Join(" ", this.operations)}", ex);
            }
        }

        private async Task Operate()
        {
            var n = this.random.Next(100);
            if (n < 60)
            {
                await this.Change(this.SelectNode());
            }
            else if (n < 66)
            {
                await this.DeletePoint(this.SelectNode());
            }
            else if (n < 72)
            {
                await this.StorePoint(this.SelectNode(), (StoreMode)this.random.Next(3));
            }
            else if (n < 76)
            {
                await this.StoreCrystal(this.Roots.ElementAt(this.random.Next(4)), this.random.Next(2) == 0 ? StoreMode.StoreOnly : StoreMode.TryRelease);
            }
            else if (n < 80)
            {
                await this.Store(this.random.Next(2) == 0);
            }
            else if (n < 82)
            {
                this.operations.Add("StoreJournal");
                await this.StoreJournal();
                if (this.isLimited && this.scope.JournalSaveInterval == int.MaxValue)
                {
                    this.operations.Add("Limit");
                    await this.scope.LimitJournal();
                }
            }
            else if (n < 84)
            {
                await this.CancelStore();
            }
            else if (n < 86)
            {
                await this.StoreWithWriter();
            }
            else if (n < 87)
            {
                this.operations.Add("Merge");
                await this.control.MergeJournalForTest();
            }
            else if (n < 88)
            {
                if (!this.isJournalLost && this.movedDirectory is null && !this.isExtraUnmanaged && !this.isExtraGivenUp && !this.isStorageAdded && !this.isItemDeleted)
                {
                    this.operations.Add("TestJournal");
                    Assert.True(await this.control.TestAllJournals());
                }
            }
            else if (n < 89)
            {
                if (!this.extra.IsLoaded)
                {
                    await this.LoadExtra();
                }
                else if (!this.isExtraShared && this.movedDirectory is null)
                {
                    this.operations.Add("DeleteExtra");
                    Assert.Equal(CrystalResult.Success, await this.extraCrystal!.Delete());
                    this.extra = new(Kind.Document, null, ' ', 0) { Name = $"Extra{++this.counter}", HasStorage = this.extra.HasStorage, };
                    this.isExtraGivenUp = false;
                    await this.LoadExtra();
                }
            }
            else if (n < 91)
            {
                await this.VerifyMemory();
                if (this.movedDirectory is null && this.Roots.FirstOrDefault(x => x.IsLoaded && x.LastLargeChange > x.Saves[^1]) is { } node)
                {
                    await this.WaitForSave(node);
                }
            }
            else if (n < 93)
            {
                if (this.movedDirectory is not null)
                {
                    this.ReturnDirectory();
                }
                else if (this.hasBackup)
                {
                    await this.scope.WaitForFiler();
                    string[] directories = [this.scope.DataDirectory, this.scope.BackupDirectory, this.scope.JournalDirectory, this.scope.StorageDirectory,];
                    var directory = directories[this.random.Next(directories.Length)];
                    if (this.isStorageLost && (directory == this.scope.StorageDirectory || directory == this.scope.BackupDirectory))
                    {// The remaining location may contain the only copy of a storage file.
                    }
                    else if (Directory.Exists(directory))
                    {
                        this.operations.Add($"Move({Path.GetRelativePath(this.scope.RootDirectory, directory)})");
                        try
                        {
                            await this.filer.RunExclusively(() => Directory.Move(directory, directory + "-moved"));
                            this.movedDirectory = directory;
                            this.isCrystalRedundant = this.isJournalRedundant = this.isStorageRedundant = false;
                        }
                        catch (IOException)
                        {// The background task uses it.
                        }
                    }
                }
            }
            else if (n < 95)
            {
                await this.Die();
            }
            else
            {
                await this.Restart(this.random.Next(5) switch { 0 => "Stop", 1 => "CrashWithoutJournal", _ => "Crash", });
            }
        }

        /// <summary>
        /// Terminates the process at a random file operation.
        /// </summary>
        private async Task Die()
        {
            this.ReturnDirectory();
            var count = this.random.Next(12);
            var isTorn = this.random.Next(2) == 0;
            this.operations.Add($"Die({count}, {isTorn})");
            this.filer.Die(count, isTorn);
            for (var i = this.random.Next(3); i >= 0; i--)
            {
                switch (this.random.Next(8))
                {
                    case 0:
                        this.operations.Add("StoreJournal");
                        await this.StoreJournal();
                        break;
                    case 1:
                        await this.StorePoint(this.SelectNode(), (StoreMode)this.random.Next(3));
                        break;
                    case 2:
                        await this.StoreCrystal(this.Roots.ElementAt(this.random.Next(4)), StoreMode.StoreOnly);
                        break;
                    case 3:
                        await this.DeletePoint(this.SelectNode());
                        break;
                    case 4:
                        await this.Store(false);
                        break;
                    case 5:
                        this.operations.Add("Merge");
                        await this.control.MergeJournalForTest();
                        break;
                    case 6 when i == 0:
                        await this.Restart("Stop");
                        return;
                    default:
                        await this.Change(this.SelectNode());
                        break;
                }
            }

            await this.Restart("CrashWithoutJournal");
        }

        private async Task StorePoint(Node node, StoreMode mode)
        {
            if (node.Parent is null || !this.main.HasStorage)
            {
                return;
            }

            var parent = await this.GetData(node.Parent);
            if (parent is null)
            {
                return;
            }

            this.operations.Add($"StorePoint({node.Name}, {mode})");
            var index = node.Last;
            this.numberOfStores++;
            try
            {
                if (await ((IStructuralObject)GetPoint(node, parent)!).StoreData(mode) && !this.filer.IsDead)
                {
                    node.UnlistedSave = index;
                }
            }
            catch (IOException) when (this.movedDirectory is not null)
            {
                this.operations.Add("(failed)");
            }
        }

        private async Task<object?> GetData(Node node)
        {
            if (node.Parent is null)
            {
                return this.GetRootData(node);
            }

            return await this.GetData(node.Parent) is { } parent ? await TryGet(GetPoint(node, parent)) : default;
        }

        private async Task StoreCrystal(Node node, StoreMode mode)
        {
            if (!node.IsLoaded)
            {
                return;
            }

            this.operations.Add($"StoreCrystal({node.Name}, {mode})");
            this.numberOfStores++;
            var nodes = (node.HasStorage ? [node] : node.GetCurrent()).Select(x => (x, x.Last)).ToArray();
            _ = this.GetRootData(node);
            CrystalResult result;
            try
            {
                result = await this.GetCrystal(node).StoreData(mode, TestContext.Current.CancellationToken);
            }
            catch (IOException) when (this.movedDirectory is not null)
            {// A storage point cannot be saved.
                result = CrystalResult.FileOperationError;
            }

            if (this.movedDirectory is not null)
            {
                Assert.True(result is CrystalResult.Success or CrystalResult.FileOperationError);
            }
            else
            {// The background task may be saving a storage point.
                Assert.True(result == CrystalResult.Success || (result == CrystalResult.DataIsLocked && mode == StoreMode.TryRelease), result.ToString());
            }

            if (result == CrystalResult.Success && !this.filer.IsDead)
            {
                foreach (var (x, index) in nodes)
                {
                    if (x.States[index] != x.States[x.Saves[^1]])
                    {// Data that is identical to the latest snapshot is not written. If it was changed in the meantime, the journal must also be saved.
                        x.Saves.Add(index);
                        x.ListedSave = index;
                    }
                }
            }
        }

        /// <summary>
        /// Waits until a crystal has been saved in the background, because a change was too large for the journal. Later changes are saved after the normal delay.
        /// </summary>
        private async Task WaitForSave(Node node)
        {
            this.operations.Add($"Wait({node.Name})");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30)); // The save delay is 1 minute.
            var crystal = this.GetCrystal(node);
            while (GetValue<Waypoint>("waypoint").JournalPosition < GetValue<ulong>("gapPosition"))
            {
                await Task.Delay(20, timeout.Token);
            }

            node.Saves.Add(node.LastLargeChange);
            node.ListedSave = node.LastLargeChange;

            TValue GetValue<TValue>(string name)
                => (TValue)crystal.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(crystal)!;
        }

        /// <summary>
        /// Cancels a save while a storage point or a record is locked.
        /// </summary>
        private async Task CancelStore()
        {
            var isReleased = this.random.Next(2) == 0;
            var node = this.SelectNode();
            if (!this.main.HasStorage)
            {// The data of the storage points is a part of the crystal.
                node = node.GetRoot();
            }

            this.operations.Add($"Cancel({isReleased}, {node.Name})");
            this.numberOfStores++;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var (scopes, _, _) = await this.Lock(node);
            Task task;
            try
            {
                task = isReleased ? this.control.StoreAndRelease(cancellation.Token) : this.control.Store(cancellation.Token);
                await Task.WhenAny(task, Task.Delay(this.random.Next(20), TestContext.Current.CancellationToken));
                cancellation.Cancel();
                try
                {
                    await task;
                }
                catch (OperationCanceledException)
                {
                    this.operations.Add("(canceled)");
                }
                catch (IOException) when (this.movedDirectory is not null)
                {
                    this.operations.Add("(failed)");
                }
            }
            finally
            {
                Unlock(scopes);
            }
        }

        /// <summary>
        /// Saves everything while a record is being changed.
        /// </summary>
        private async Task StoreWithWriter()
        {
            Node node;
            do
            {
                node = this.SelectNode();
            }
            while (node.Kind is Kind.Text or Kind.Points || (node.Parent is not null && !this.main.HasStorage));

            if (this.movedDirectory is not null)
            {
                return;
            }

            var (scopes, data, _) = await this.Lock(node);
            Unlock(scopes);
            if (data is null)
            {
                return;
            }

            // The scopes are not held, so the data can be released as soon as the writer has finished.
            var records = data as ModelRecord.GoshujinClass ?? ((ModelDocument)data).Records;
            var id = this.random.Next(1, 4);
            using var writer = records.TryLock(id, AcquisitionMode.GetOrCreate);
            if (writer is null)
            {
                return;
            }

            node.CreateRecord(id);
            this.operations.Add($"Writer({node.Name}, {id})");
            writer.Text = this.CreateText(out var isLarge);
            var text = writer.Text;
            await this.Store(this.random.Next(4) != 0, async () =>
            {
                await Task.Delay(this.random.Next(10), TestContext.Current.CancellationToken);
                Assert.NotNull(writer.Commit());
                writer.Dispose();
                node.Content.Records[id] = text;
                node.Change(isLarge);
            });
        }

        private async Task DeletePoint(Node node)
        {
            if (node.Parent is null)
            {
                return;
            }

            if (node.Member == 's')
            {
                this.operations.Add($"DeleteKey({node.Name})");
                await this.DeleteDescendants(node);
                var points = (ModelPoint.GoshujinClass)this.GetRootData(this.points);
                Assert.Equal(DataScopeResult.Deleted, await points.Delete(node.Id));
                this.isItemDeleted = true;
                SetDeleted(node);
                node.Parent.Content.Items.Remove(node.Id);
                node.Parent.Change(false);
                return;
            }

            this.operations.Add($"DeletePoint({node.Name})");
            await this.DeleteDescendants(node);
            await this.DeleteData(node);
            if (node.Member is 'i' or 'b' && this.random.Next(2) == 0)
            {
                await this.RemoveItem(node.Parent, node.Id);
            }
        }

        private async Task RemoveItem(Node node, int id)
        {
            this.operations.Add($"RemoveItem({node.Name}, {id})");
            foreach (var x in "ib")
            {
                var child = node.GetChild(x, id);
                if (!child.IsDeleted)
                {
                    await this.DeleteDescendants(child);
                    await this.DeleteData(child);
                }
            }

            var (scopes, data, _) = await this.Lock(node);
            var document = (ModelDocument)data!;
            using (document.Items.LockObject.EnterScope())
            {
                document.Items.IdChain.FindFirst(id)!.Goshujin = default;
            }

            node.Content.Items.Remove(id);
            node.Change(false);
            Unlock(scopes);
        }

        private async Task DeleteDescendants(Node node)
        {// Collections with IsolationLevel.Serializable do not delete the data of their items.
            foreach (var x in node.GetCurrentChildren())
            {
                await this.DeleteDescendants(x);
                if (x.Member is 'i' or 'b' && !x.IsDeleted)
                {
                    await this.DeleteData(x);
                }
            }
        }

        private async Task DeleteData(Node node)
        {
            var parent = await this.GetData(node.Parent!);
            switch (parent is null ? null : GetPoint(node, parent))
            {
                case StoragePoint<ModelDocument> x:
                    await x.DeleteData();
                    break;
                case StoragePoint<ModelRecord.GoshujinClass> x:
                    await x.DeleteData();
                    break;
                case StoragePoint<string> x:
                    await x.DeleteData();
                    break;
            }

            SetDeleted(node);
        }

        private async Task Change(Node node)
        {
            if (node.Kind == Kind.Points)
            {
                var pointId = ++this.counter;
                this.operations.Add($"AddPoint({pointId})");
                var points = (ModelPoint.GoshujinClass)this.GetRootData(node);
                using var dataScope = await points.TryLock(pointId, AcquisitionMode.GetOrCreate, Timeout);
                Assert.True(dataScope.IsValid);
                Assert.Equal(DataScopeResult.Created, dataScope.Result);
                node.Content.Items.Add(pointId, 0);
                node.Change(false);
                var child = node.GetChild('s', pointId);
                child.Attach();
                dataScope.Data.Value = child.Content.Value = ++this.counter;
                child.Change(false);
                return;
            }

            if (node.Parent is not null && this.random.Next(6) == 0)
            {
                await this.SetData(node);
                return;
            }

            for (var i = 0; true; i++)
            {
                object? newData = default;
                var isNewLarge = false;
                var (scopes, data, result) = await this.Lock(node, this.random.Next(3) == 0 || node.Kind == Kind.Text ? () => newData = this.CreateData(node.Kind, out isNewLarge) : null);
                try
                {
                    if (data is null)
                    {
                        return;
                    }

                    if (newData is not null)
                    {
                        this.operations.Add($"Create({node.Name}{(isNewLarge ? ", Large" : string.Empty)})");
                        Assert.Equal(DataScopeResult.Created, result);
                        node.Replace(Content.From(newData), isNewLarge);
                    }

                    if (data is string || this.TryChange(node, data))
                    {
                        return;
                    }
                }
                finally
                {
                    Unlock(scopes);
                }

                // A collection does not accept writers until the release is completed in the background.
                Assert.True(i < 1_000, $"{node.Name} does not accept writers.");
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        private object CreateData(Kind kind, out bool isLarge)
        {
            var text = this.CreateText(out isLarge);
            if (kind == Kind.Text)
            {
                return text;
            }
            else if (kind == Kind.Records)
            {
                var records = new ModelRecord.GoshujinClass();
                AddRecord(records);
                return records;
            }
            else
            {
                var document = new ModelDocument { Value = ++this.counter, };
                if (this.random.Next(2) == 0)
                {
                    document.Text = text;
                }
                else
                {
                    AddRecord(document.Records);
                }

                return document;
            }

            void AddRecord(ModelRecord.GoshujinClass records)
            {
                using var writer = records.TryLock(1, AcquisitionMode.GetOrCreate);
                writer!.Text = text;
                writer.Commit();
            }
        }

        private async Task SetData(Node node)
        {
            var (scopes, parent, _) = await this.Lock(node.Parent!);
            if (parent is not null && !node.IsDeleted)
            {
                var data = this.CreateData(node.Kind, out var isLarge);
                this.operations.Add($"Set({node.Name}{(isLarge ? ", Large" : string.Empty)})");
                switch (GetPoint(node, parent))
                {
                    case StoragePoint<ModelDocument> x:
                        x.Set((ModelDocument)data);
                        break;
                    case StoragePoint<ModelRecord.GoshujinClass> x:
                        x.Set((ModelRecord.GoshujinClass)data);
                        break;
                    case StoragePoint<string> x:
                        x.Set((string)data);
                        break;
                }

                node.Attach();
                node.Replace(Content.From(data), isLarge);
            }

            Unlock(scopes);
        }

        private bool TryChange(Node node, object data)
        {
            var records = data as ModelRecord.GoshujinClass;
            var n = this.random.Next(10);
            if (records is not null || n < 3)
            {
                records ??= ((ModelDocument)data).Records;
                var id = this.random.Next(1, 4);
                using var writer = records.TryLock(id, AcquisitionMode.GetOrCreate);
                if (writer is null)
                {
                    return false;
                }

                var isCreated = node.CreateRecord(id);
                if (this.random.Next(5) == 0)
                {
                    this.operations.Add($"DeleteRecord({node.Name}, {id})");
                    writer.Delete();
                    writer.Commit();
                    this.isItemDeleted = true;
                    node.Content.Records.Remove(id);
                    node.Change(false);
                    return true;
                }

                writer.Text = this.CreateText(out var isLarge);
                var text = writer.Text;
                if (this.random.Next(5) == 0)
                {
                    this.operations.Add($"Discard({node.Name}, {id})");
                    if (isCreated)
                    {
                        node.Content.Records.Remove(id);
                        node.Change(false);
                        this.isItemDeleted = true;
                    }

                    return true;
                }

                this.operations.Add($"Record({node.Name}, {id}{(isLarge ? ", Large" : string.Empty)})");
                Assert.NotNull(writer.Commit());
                node.Content.Records[id] = text;
                node.Change(isLarge);
                node.LastLargeChange = isLarge ? node.Last : node.LastLargeChange;
                return true;
            }

            var document = (ModelDocument)data;
            if (n < 5)
            {
                this.operations.Add($"Value({node.Name})");
                document.Value = node.Content.Value = ++this.counter;
                node.Change(false);
            }
            else if (n < 7)
            {
                node.Content.Text = this.CreateText(out var isLarge);
                this.operations.Add($"Text({node.Name}{(isLarge ? ", Large" : string.Empty)})");
                document.Text = node.Content.Text;
                node.Change(isLarge);
                node.LastLargeChange = isLarge ? node.Last : node.LastLargeChange;
            }
            else if (n < 9 || node.Content.Items.Count == 0)
            {
                this.AddItem(node, document);
            }
            else
            {
                var id = node.Content.Items.Keys.ElementAt(this.random.Next(node.Content.Items.Count));
                this.operations.Add($"ItemValue({node.Name}, {id})");
                var item = FindItem(document, id);
                Assert.NotNull(item);
                using (document.Items.LockObject.EnterScope())
                {
                    item.Value = node.Content.Items[id] = ++this.counter;
                }

                node.Change(false);
            }

            return true;
        }

        private void AddItem(Node node, ModelDocument document)
        {
            var item = new ModelItem(++this.counter);
            string? blob = default;
            ModelDocument? child = default;
            var (isLarge, isBlobLarge, isChildLarge) = (false, false, false);
            if (this.random.Next(2) == 0)
            {// The data is stored in the item until it belongs to a crystal.
                blob = this.CreateText(out isBlobLarge);
                item.Blob.Set(blob);
            }

            if (this.random.Next(2) == 0)
            {
                child = (ModelDocument)this.CreateData(Kind.Document, out isChildLarge);
                item.Point.Set(child);
            }

            isLarge = isBlobLarge || isChildLarge;

            this.operations.Add($"AddItem({node.Name}, {item.Id}{(blob is null ? string.Empty : ", Blob")}{(child is null ? string.Empty : ", Point")}{(isLarge ? ", Large" : string.Empty)})");
            using (document.Items.LockObject.EnterScope())
            {
                document.Items.Add(item);
            }

            node.Content.Items.Add(item.Id, 0);
            node.Change(isLarge);
            if (blob is not null)
            {
                node.GetChild('b', item.Id).Attached = node.Last;
                node.GetChild('b', item.Id).Replace(Content.From(blob), isBlobLarge);
            }

            if (child is not null)
            {
                node.GetChild('i', item.Id).Attached = node.Last;
                node.GetChild('i', item.Id).Replace(Content.From(child), isChildLarge);
            }
        }

        #endregion
    }
}
