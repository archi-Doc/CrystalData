// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Arc.Unit;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Journal;
using CrystalData.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using ValueLink;

namespace CrashTest;

/// <summary>
/// Determines what a session does after the data has been loaded.
/// </summary>
public enum SessionEnd
{
    /// <summary>
    /// The data is changed until the process is terminated.
    /// </summary>
    None,

    /// <summary>
    /// The data is changed for some time, and saved with <see cref="CrystalControl.StoreAndRip(CancellationToken)"/>.
    /// </summary>
    Rip,

    /// <summary>
    /// The whole data is verified, and saved with <see cref="CrystalControl.StoreAndRip(CancellationToken)"/>.
    /// </summary>
    Verify,

    /// <summary>
    /// The whole data is verified, and the process terminates itself.
    /// </summary>
    VerifyAndTerminate,
}

/// <summary>
/// Executes one session in a process: loads the data, writes the restored states to the log, and changes the data with several threads.
/// </summary>
/// <remarks>The process writes the name of each phase to the standard output: load, verify, work, rip, end.</remarks>
public sealed class Worker
{
    /// <summary>
    /// The first argument that starts a session instead of the driver.
    /// </summary>
    public const string Command = "session";

    /// <summary>
    /// The time to wait for a storage point.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    #region FieldAndProperty

    private readonly string root;
    private readonly Random random;
    private readonly Configuration configuration;
    private readonly Termination? termination;
    private readonly int duration;
    private readonly SessionEnd end;
    private readonly List<Target> targets = new();
    private readonly SemaphoreSlim[] threadGates; // Held while a thread changes data.
    private readonly Lock replaceLock = new();
    private CrystalControl control = default!;
    private TerminatingFiler filer = default!;
    private ICrystal<RunTimeData> runTimeData = default!;
    private ICrystal<RunTimeHolder> runTimeHolder = default!;
    private string phase = "start";
    private int version;
    private int storeId;
    private volatile bool isStopping;
    private volatile bool isRunTimeLoaded;

    private bool IsVerification => this.end is SessionEnd.Verify or SessionEnd.VerifyAndTerminate;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="Worker"/> class.
    /// </summary>
    /// <param name="args">The arguments, see <see cref="GetArguments"/>.</param>
    public Worker(string[] args)
    {
        this.root = args[1];
        SessionLog.Open(args[2]);
        this.version = int.Parse(args[3]) * 100_000;
        this.random = new(int.Parse(args[4]));
        this.configuration = Configuration.Parse(args[5]);
        this.termination = Termination.Parse(args[6]);
        this.duration = int.Parse(args[7]);
        this.end = Enum.Parse<SessionEnd>(args[8]);
        this.threadGates = Enumerable.Range(0, this.configuration.Threads).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    }

    /// <summary>
    /// Gets the arguments that start a session.
    /// </summary>
    /// <param name="root">The directory of the data.</param>
    /// <param name="log">The path of the log.</param>
    /// <param name="session">The number of the session. The versions of the data are derived from it.</param>
    /// <param name="seed">The seed of the random operations.</param>
    /// <param name="configuration">The configuration.</param>
    /// <param name="termination">The file operation at which the process terminates itself, or <see langword="null"/>.</param>
    /// <param name="duration">The time in milliseconds during which the data is changed.</param>
    /// <param name="end">What the session does after the data has been loaded.</param>
    /// <returns>The arguments.</returns>
    public static string[] GetArguments(string root, string log, int session, int seed, Configuration configuration, Termination? termination, int duration, SessionEnd end)
        => [Command, root, log, session.ToString(), seed.ToString(), configuration.ToString(), termination?.ToString() ?? string.Empty, duration.ToString(), end.ToString(),];

    /// <summary>
    /// Executes the session.
    /// </summary>
    /// <returns>0 after a clean shutdown; otherwise, 1.</returns>
    public async Task<int> Run()
    {
        var parentMonitor = new Thread(TerminateWithParent) { IsBackground = true, };
        parentMonitor.Start();
        try
        {
            return await this.RunCore() ? 0 : 1;
        }
        catch (Exception ex)
        {
            SessionLog.Write(SessionLog.Error, $"{this.phase}: {ex}");
            return 1;
        }

        static void TerminateWithParent()
        {// The input ends if the driver has ended. Otherwise, the process would write files forever.
            while (Console.In.Read() >= 0)
            {
            }

            Process.GetCurrentProcess().Kill();
        }
    }

    /// <summary>
    /// Replaces a storage point in a crystal.
    /// </summary>
    /// <param name="action">The action.</param>
    public void Replace(Action action)
    {
        using (this.replaceLock.EnterScope())
        {
            action();
        }
    }

    private static TValue GetValue<TValue>(object obj, string name)
        => (TValue)(obj.GetType().GetField(name, AnyFlags) is { } field ? field.GetValue(obj) : obj.GetType().GetProperty(name, AnyFlags)!.GetValue(obj))!;

    private async Task<bool> RunCore()
    {
        this.BuildControl();
        this.SetPhase("load");
        var stopwatch = Stopwatch.StartNew();
        var result = await this.control.PrepareAndLoad(false);
        SessionLog.Write(SessionLog.Loaded, $"{result} {this.control.CrystalSupplement.IsRip} {stopwatch.ElapsedMilliseconds}");
        if (result != CrystalResult.Success)
        {
            SessionLog.Write(SessionLog.Error, $"PrepareAndLoad: {result}");
            return false;
        }

        this.runTimeData = this.control.CreateCrystal<RunTimeData>(this.GetConfiguration("RunTime", false));
        this.runTimeHolder = this.control.CreateCrystal<RunTimeHolder>(this.GetConfiguration("RunTimeHolder", false, "storage-run-time"));
        this.CreateTargets();
        var numberOfQuarters = this.IsVerification ? 4 : this.random.Next(4) switch { 0 => 0, 1 => 2, _ => 4, }; // The data that is read before it is changed. The other data is only loaded when it is changed.
        if (this.IsVerification || this.random.Next(2) == 0)
        {
            await this.LoadRunTimeCrystals();
        }

        this.SetPhase("verify");
        foreach (var x in this.targets.OrderBy(_ => this.random.Next()).ToArray())
        {
            if (this.random.Next(4) < numberOfQuarters && (this.isRunTimeLoaded || !x.IsRunTime))
            {
                await this.Verify(x);
            }
        }

        this.SetPhase("work");
        List<Task> tasks = [this.Guard(this.ReportMemory)];
        if (!this.IsVerification)
        {
            for (var i = 0; i < this.configuration.Threads; i++)
            {
                var (number, seed) = (i, this.random.Next());
                tasks.Add(this.Guard(() => this.ChangeData(number, new(seed))));
            }

            var storeSeed = this.random.Next();
            tasks.Add(this.Guard(() => this.StoreData(new(storeSeed))));
        }

        await Task.Delay(this.duration);
        if (this.IsVerification && this.duration > 0)
        {
            await this.ExamineStorages();
        }

        if (this.end == SessionEnd.VerifyAndTerminate)
        {
            SessionLog.Write(SessionLog.Terminated, this.phase);
            Process.GetCurrentProcess().Kill();
        }
        else if (this.end == SessionEnd.None)
        {// The driver terminates the process.
            await Task.Delay(System.Threading.Timeout.Infinite);
        }

        this.isStopping = true;
        await Task.WhenAll(tasks);
        await this.LoadRunTimeCrystals(); // Otherwise, their changes in the journal would be given up.
        SessionLog.Write(SessionLog.RipStarted);
        this.SetPhase("rip");
        await this.control.StoreAndRip();
        SessionLog.Write(SessionLog.RipCompleted);
        this.SetPhase("end");
        return true;
    }

    private void BuildControl()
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
                context.SetCrystalOptions(new CrystalOptions
                {
                    DataDirectory = Path.Combine(this.root, "data"),
                    SaveDelay = TimeSpan.FromSeconds(this.configuration.SaveDelay),
                    MemoryUsageLimit = this.configuration.HasLowMemory ? 60_000 : CrystalOptions.DefaultMemoryUsageLimit,
                    DefaultBackupDirectory = this.configuration.HasBackup ? new LocalDirectoryConfiguration(Path.Combine(this.root, "backup")) : null,
                    BackupSupplementFile = this.configuration.HasBackup ? new LocalFileConfiguration(Path.Combine(this.root, "backup", "Supplement")) : null,
                    FilerTimeout = TimeSpan.FromSeconds(60),
                });

                if (this.configuration.HasJournal)
                {
                    context.SetJournal(new JournalSettings(this.configuration));
                }

                context.AddCrystal<PlainData>(this.GetConfiguration("Plain", false));
                context.AddCrystal<OtherFormatData>(this.GetConfiguration("OtherFormat", true));
                context.AddCrystal<UnrecordedData>(this.GetConfiguration("Unrecorded", true));
                context.AddCrystal<Item.GoshujinClass>(this.GetConfiguration("Items", false, "storage"));
                context.AddCrystal<CommittedRecord.GoshujinClass>(this.GetConfiguration("Records", true));
                context.AddCrystal<NumberedPoint.GoshujinClass>(this.GetConfiguration("Points", false, "storage"));
                context.AddCrystal<Holder>(this.GetConfiguration("Holder", true, "storage"));
            }).Build();
        this.control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        this.filer = new(this.control, () => this.phase);
    }

    private CrystalConfiguration GetConfiguration(string name, bool isText, string? storage = default)
        => new(new LocalFileConfiguration($"files/{name}.dat"))
        {
            SaveFormat = isText != this.configuration.SwapsFormats ? SaveFormat.Utf8 : SaveFormat.Binary,
            NumberOfHistoryFiles = this.configuration.Histories,
            SaveInterval = TimeSpan.FromSeconds(5),
            RequiredForLoading = true,
            StorageConfiguration = storage is null
                ? EmptyStorageConfiguration.Default
                : new SimpleStorageConfiguration(new LocalDirectoryConfiguration(storage)) { NumberOfHistoryFiles = this.configuration.StorageHistories, },
        };

    private void SetPhase(string name)
    {
        this.phase = name;
        if (this.termination?.Phase == name)
        {
            this.filer.Set(this.termination);
        }

        SessionLog.Write(SessionLog.Phase, name);
        Console.Out.WriteLine(name);
        Console.Out.Flush();
    }

    private Task Guard(Func<Task> func)
        => Task.Run(async () =>
        {
            try
            {
                await func();
            }
            catch (Exception ex)
            {
                SessionLog.Write(SessionLog.Error, $"{this.phase}: {ex}");
                Process.GetCurrentProcess().Kill();
            }
        });

    private void CreateTargets()
    {
        var plain = this.control.GetCrystal<PlainData>();
        var other = this.control.GetCrystal<OtherFormatData>();
        var unrecorded = this.control.GetCrystal<UnrecordedData>();
        var items = this.control.GetCrystal<Item.GoshujinClass>();
        var records = this.control.GetCrystal<CommittedRecord.GoshujinClass>();
        var points = this.control.GetCrystal<NumberedPoint.GoshujinClass>();
        var holder = this.control.GetCrystal<Holder>();

        this.targets.Add(new ObjectTarget(this, "plain", () => plain.Data.Get(), (x, y) => plain.Data.Set(x, y)));
        this.targets.Add(new ObjectTarget(this, "other-format", () => other.Data.Get(), (x, y) => other.Data.Set(x, y)));
        this.targets.Add(new ObjectTarget(this, KeyHistory.Unrecorded, () => unrecorded.Data.Get(), (x, y) =>
        {
            unrecorded.Data.Set(x, y);
            unrecorded.AddToSaveQueue();
        }));
        this.targets.Add(new ObjectTarget(this, "run-time", () => this.runTimeData.Data.Get(), (x, y) => this.runTimeData.Data.Set(x, y)) { IsRunTime = true, });

        for (var i = 0; i < 12; i++)
        {
            var item = new ItemTarget(this, $"item:{i}", i, () => items.Data);
            item.Point = new PointTarget<Content>(this, $"item-point:{i}", item.GetPoint) { Gate = item.Gate, };
            this.targets.Add(item);
            this.targets.Add(item.Point);
        }

        for (var i = 0; i < 8; i++)
        {
            this.targets.Add(new RecordTarget(this, $"record:{i}", i, () => records.Data));
        }

        for (var i = 0; i < 20; i++)
        {
            this.targets.Add(new NumberedPointTarget(this, $"point:{i}", i, () => points.Data));
        }

        this.targets.Add(new PointTarget<Content>(this, "small", () => Get(holder.Data.Small), () => holder.Data.Small = new()));
        this.targets.Add(new PointTarget<Content>(this, "large", () => Get(holder.Data.Large), () => holder.Data.Large = new()));
        this.targets.Add(new TextTarget(this, "text", () => holder.Data.Text, () => holder.Data.Text = new()));
        this.targets.Add(new PointTarget<Folder>(this, "folder", () => Get(holder.Data.Folder)));
        this.targets.Add(new PointTarget<Content>(this, "child", async () => (await holder.Data.Folder.TryGet(Timeout, default))?.Child));
        for (var i = 0; i < 4; i++)
        {
            this.targets.Add(new StoredRecordTarget(this, $"stored-record:{i}", i, () => holder.Data.Records));
        }

        this.targets.Add(new PointTarget<Content>(this, "run-time-point", () => Get(this.runTimeHolder.Data.Point), () => this.runTimeHolder.Data.Point = new()) { IsRunTime = true, });

        static Task<StoragePoint<TData>?> Get<TData>(StoragePoint<TData> point)
            where TData : class
            => Task.FromResult<StoragePoint<TData>?>(point);
    }

    private async Task LoadRunTimeCrystals()
    {
        if (!this.isRunTimeLoaded)
        {
            foreach (var x in new ICrystal[] { this.runTimeData, this.runTimeHolder, })
            {
                if (await x.PrepareAndLoad(false) is var result && result != CrystalResult.Success)
                {
                    throw new InvalidOperationException($"{x.DataType.Name}: {result}");
                }
            }

            this.isRunTimeLoaded = true;
        }
    }

    /// <summary>
    /// Writes the restored state to the log, or verifies that no change has been lost in memory.
    /// </summary>
    private async Task Verify(Target target)
    {
        var state = await target.Read();
        if (target.Expected is null)
        {
            SessionLog.Write(SessionLog.Observed, $"{target.Key} {state}");
            target.Expected = state;
        }
        else if (target.Expected != state)
        {
            throw new InvalidOperationException($"Lost in memory: {target.Key}, expected {target.Expected}, actual {state}");
        }
    }

    private async Task ChangeData(int number, Random random)
    {
        var maximum = random.Next(3) == 0 ? 40 : 8;
        while (!this.isStopping)
        {
            for (var i = random.Next(1, maximum); i > 0 && !this.isStopping; i--)
            {
                await this.threadGates[number].WaitAsync();
                try
                {
                    var target = this.targets[random.Next(this.targets.Count)];
                    if (target.IsRunTime && !this.isRunTimeLoaded)
                    {
                        if (number == 0 && random.Next(3) == 0)
                        {
                            await this.LoadRunTimeCrystals();
                        }
                    }
                    else if (await target.Gate.WaitAsync(0))
                    {// Otherwise, another thread uses it.
                        try
                        {
                            await this.ExecuteOperation(target, random);
                        }
                        finally
                        {
                            target.Gate.Release();
                        }
                    }
                }
                finally
                {
                    this.threadGates[number].Release();
                }
            }

            await Task.Delay(random.Next(1, 30));
        }
    }

    private async Task ExecuteOperation(Target target, Random random)
    {
        if (target.Expected is null)
        {
            await this.Verify(target);
        }

        var n = random.Next(100);
        if (n < 10)
        {
            await this.Verify(target);
        }
        else if (n < 20 && target.Expected != Target.None)
        {
            if (target is not ObjectTarget)
            {
                await this.Delete(target);
            }
        }
        else if ((target.Key.StartsWith("item-point:") || target.Key == "child") && target.Expected == Target.None && random.Next(2) == 0)
        {// Some objects do not have the data.
        }
        else
        {
            var length = target.Key is "large" or "point:0" or "point:5" or "point:10"
                ? random.Next(17_000, 60_000)
                : random.Next(100) switch
                {
                    < 70 => random.Next(60),
                    < 92 => random.Next(200, 6_000),
                    _ => random.Next(17_000, 40_000), // Too large for the journal
                };
            if (!await this.Change(target, length) &&
                target.Key.StartsWith("item-point:") &&
                this.targets.OfType<ItemTarget>().First(x => x.Point == target) is var item &&
                await item.GetPoint() is not null)
            {// The previous process ended after the storage point of the object had been deleted, and before the object was removed.
                if (item.Expected is null)
                {
                    await this.Verify(item);
                }

                await this.Delete(item);
            }
        }
    }

    private async Task<bool> Change(Target target, int length)
    {
        length = this.configuration.HasLargeChanges ? length : Math.Min(length, 5_000);
        var version = Interlocked.Increment(ref this.version);
        SessionLog.Write(SessionLog.ChangeStarted, $"{target.Key} {version} {length}");
        if (!await target.Change(version, length))
        {
            SessionLog.Write(SessionLog.ChangeCanceled, target.Key);
            return false;
        }

        target.Expected = Target.ToState(version);
        SessionLog.Write(SessionLog.ChangeCompleted, target.Key);
        return true;
    }

    private async Task Delete(Target target)
    {
        SessionLog.Write(SessionLog.DeletionStarted, target.Key);
        if (await target.Delete())
        {
            target.Expected = Target.None;
            SessionLog.Write(SessionLog.DeletionCompleted, target.Key);
        }
        else
        {
            SessionLog.Write(SessionLog.DeletionCanceled, target.Key);
        }
    }

    /// <summary>
    /// Saves data in different ways while other threads change it.
    /// </summary>
    private async Task StoreData(Random random)
    {
        if (random.Next(4) == 0)
        {// Only the background task of the library saves data.
            return;
        }

        while (!this.isStopping)
        {
            await Task.Delay(random.Next(5, 500));
            var n = random.Next(10);
            var id = Interlocked.Increment(ref this.storeId);
            if (n < 3)
            {
                SessionLog.Write(SessionLog.StoreStarted, $"{id}");
                await this.control.Store();
                SessionLog.Write(SessionLog.StoreCompleted, $"{id}");
            }
            else if (n < 5)
            {
                await this.StoreAndRelease(random, id);
            }
            else
            {
                await this.StoreCrystal(random, id);
            }
        }
    }

    private async Task StoreAndRelease(Random random, int id)
    {
        foreach (var x in this.threadGates)
        {// A change of a crystal at the moment of its release can be lost.
            await x.WaitAsync();
        }

        // Changes of storage points and records continue.
        using var cancellation = new CancellationTokenSource();
        var tasks = random.Next(2) == 0 ? Enumerable.Range(0, 2).Select(_ => this.ChangePoints(new(random.Next()), cancellation.Token)).ToArray() : [];
        SessionLog.Write(SessionLog.StoreStarted, $"{id}");
        await this.control.StoreAndRelease();
        SessionLog.Write(SessionLog.StoreCompleted, $"{id}");
        cancellation.Cancel();
        await Task.WhenAll(tasks);
        foreach (var x in this.threadGates)
        {
            x.Release();
        }
    }

    private async Task StoreCrystal(Random random, int id)
    {
        var (crystal, unit) = random.Next(8) switch
        {
            0 => ((ICrystal)this.control.GetCrystal<PlainData>(), "plain"),
            1 => (this.control.GetCrystal<OtherFormatData>(), "other-format"),
            2 => (this.control.GetCrystal<UnrecordedData>(), KeyHistory.Unrecorded),
            3 => (this.control.GetCrystal<Item.GoshujinClass>(), "item"),
            4 => (this.control.GetCrystal<CommittedRecord.GoshujinClass>(), "record"),
            5 => (this.control.GetCrystal<NumberedPoint.GoshujinClass>(), "points"),
            6 => (this.control.GetCrystal<Holder>(), "holder"),
            _ => (this.runTimeData, "run-time"),
        };
        if (crystal == this.runTimeData && !this.isRunTimeLoaded)
        {
            return;
        }

        SessionLog.Write(SessionLog.StoreDataStarted, $"{id} {unit}");
        var mode = unit is "record" or "points" && random.Next(2) == 0 ? StoreMode.TryRelease : StoreMode.StoreOnly;
        var result = await crystal.StoreData(mode, default);
        if (result == CrystalResult.Success)
        {
            SessionLog.Write(SessionLog.StoreDataCompleted, $"{id}");
        }
        else if (result is not (CrystalResult.DataIsLocked or CrystalResult.NotPrepared))
        {
            throw new InvalidOperationException($"StoreData {unit}: {result}");
        }
    }

    /// <summary>
    /// Changes the data that does not belong to a crystal itself while all crystals are being released.
    /// </summary>
    private async Task ChangePoints(Random random, CancellationToken cancellationToken)
    {
        var points = this.targets.Where(x => !x.IsInCrystal && (this.isRunTimeLoaded || !x.IsRunTime)).ToArray();
        var stopwatch = Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested && stopwatch.ElapsedMilliseconds < 2_000)
        {
            var target = points[random.Next(points.Length)];
            if ((target.IsDeletedInCrystal && random.Next(3) != 0) || !await target.Gate.WaitAsync(0, default))
            {
                continue;
            }

            try
            {
                if (!target.IsDeletedInCrystal)
                {
                    await this.ExecuteOperation(target, random);
                    continue;
                }

                // It must not be deleted, since the storage point would be replaced in a crystal that is being released.
                if (target.Expected is null)
                {
                    await this.Verify(target);
                }

                if (target.Expected != Target.None)
                {
                    await this.Change(target, random.Next(8) == 0 ? 20_000 : 30);
                }
            }
            finally
            {
                target.Gate.Release();
            }

            if (random.Next(4) == 0)
            {
                await Task.Delay(1, default);
            }
        }
    }

    /// <summary>
    /// Compares the files in the storage directories with the metadata after the background task has deleted the unlisted files.
    /// </summary>
    private async Task ExamineStorages()
    {
        var storagesToClean = GetValue<ICollection>(this.control, "storagesToClean");
        var storages = GetValue<IDictionary>(this.control, "configurationToStorage");
        for (var i = 0; i < 2_000 && (storagesToClean.Count > 0 || storages.Values.Cast<object>().Any(x => GetValue<object?>(x, "cleaner") is not null)); i++)
        {
            await Task.Delay(30);
        }

        await Task.Delay(50);
        await this.control.Store();
        await this.control.ResolveFiler(new LocalDirectoryConfiguration(this.root)).RawFiler.FlushAsync(false);
        HashSet<ulong> usedPoints = new();
        foreach (var x in this.targets)
        {
            usedPoints.Add(await x.GetPointId());
        }

        List<string> texts = new();
        foreach (DictionaryEntry x in storages)
        {
            var name = Path.GetFileName(((StorageConfiguration)x.Key).DirectoryConfiguration.Path.TrimEnd('/', '\\')).ToLowerInvariant(); // The library normalizes the paths.
            var map = GetValue<object>(x.Value!, "storageMap");
            var mapped = ToNames((uint[])map.GetType().GetMethod("GetReferencedFiles", AnyFlags)!.Invoke(map, [null])!);
            var listed = ToNames(((SimpleStorageData)GetValue<ICrystal>(x.Value!, "storageCrystal").Data).GetFileArray());
            var files = GetFiles(Path.Combine(this.root, "data", name));
            files.UnionWith(GetFiles(Path.Combine(this.root, "backup", name)));

            var unlisted = files.Except(mapped).Except(listed).ToArray();
            var missing = mapped.Except(files).ToArray();
            var unusedFiles = files.Except(mapped).Count(listed.Contains);
            var unusedPoints = GetValue<IEnumerable>(map, "StorageObjects").Cast<object>().Count(y => !usedPoints.Contains(GetValue<ulong>(y, "PointId")));
            var text = $"{name}: {files.Count} files, unused: {unusedFiles} files and {unusedPoints} storage points";
            texts.Add(unlisted.Length + missing.Length == 0 ? text : $"{text}, {SessionLog.Inconsistent}: unlisted {string.Join(' ', unlisted.Take(5))}, missing {string.Join(' ', missing.Take(5))}");
        }

        SessionLog.Write(SessionLog.Storage, string.Join("; ", texts));

        static HashSet<string> ToNames(uint[] files)
            => files.Select(x => $"{x >> 24:x2}{x & 0xFF_FFFF:x6}").ToHashSet();

        static HashSet<string> GetFiles(string directory)
            => Directory.Exists(directory) ? Directory.GetDirectories(directory).SelectMany(Directory.GetFiles).Select(x => Path.GetFileName(Path.GetDirectoryName(x)) + Path.GetFileName(x)).ToHashSet() : new();
    }

    private async Task ReportMemory()
    {
        while (!this.isStopping)
        {
            await Task.Delay(Oracle.ReportInterval);
            SessionLog.Write(SessionLog.Memory, this.control.Journal is SimpleJournal journal ? $"{GetValue<int>(journal, "memoryUsage")} {GetValue<int>(GetValue<object>(journal, "books"), "Count")}" : "0 0");
        }
    }

    private sealed class LogOutput : ILogOutput
    {
        public void Output(LogEvent logEvent)
            => SessionLog.Write(logEvent.LogLevel >= LogLevel.Warning ? SessionLog.Message : SessionLog.Information, $"{logEvent.LogLevel} {logEvent.LogSourceType.Name}: {logEvent.Message}");
    }
}
