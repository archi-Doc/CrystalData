// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Arc.Unit;
using CrystalData;
using CrystalData.Filer;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;
using ValueLink;

namespace Benchmark;

/// <summary>
/// Measures the main operations of CrystalData with <see cref="Stopwatch"/>, to compare versions of the library quickly.<br/>
/// Run it with <c>dotnet run -c Release --project Benchmark/Benchmark.csproj -- quick</c>. Add <c>runs</c> to write the values of all runs.
/// </summary>
/// <remarks>
/// The data is 2,000 storage points in a collection and a small crystal, with a journal, in a temporary local directory.<br/>
/// Each operation is measured in 6 runs after a warm-up. A line shows the shortest time and the smallest allocation per operation.<br/>
/// Background work is switched off, so that the runs are comparable: data is not saved automatically (<see cref="CrystalOptions.SaveDelay"/>),
/// the journal is only written between the measured sections and by the measured operations, and its size is not limited.
/// </remarks>
public sealed class QuickMeasure
{
    private const int NumberOfPoints = 2_000;
    private const int NumberOfRuns = 6;
    private const int FileOperations = 500; // The file operations of one run.
    private const int ChangesPerBatch = 1_000;
    private const int PointsPerStore = 100;
    private const int StoresPerRun = 10;
    private const int InitialValue = 100_000; // Integers from 65,536 have the same serialized length, so all records of a property have the same size.

    private static readonly string Text = new('a', 100);

    private readonly string directory;
    private readonly bool showRuns;
    private CrystalControl control = default!;
    private IFiler filer = default!;
    private ICrystal<QuickMeasureRoot> rootCrystal = default!;
    private QuickMeasureRoot root = default!;
    private QuickMeasurePoint.GoshujinClass goshujin = default!;
    private QuickMeasurePoint[] points = [];
    private int storeOffset;

    private QuickMeasure(string directory, bool showRuns)
    {
        this.directory = directory;
        this.showRuns = showRuns;
    }

    /// <summary>
    /// Creates the data in a temporary directory, measures the operations, writes the results to the console, and deletes the directory.
    /// </summary>
    /// <param name="showRuns">Whether to write the values of all runs, in addition to the best ones.</param>
    /// <returns>A task that represents the measurement.</returns>
    public static async Task Run(bool showRuns)
    {
        try
        {// Other processes disturb the measurement less.
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
        }

        var directory = Directory.CreateTempSubdirectory("CrystalData-QuickMeasure-").FullName;
        var completed = false;
        try
        {
            var measure = new QuickMeasure(directory, showRuns);
            await measure.Start().ConfigureAwait(false);
            await measure.Measure().ConfigureAwait(false);
            await measure.control.StoreAndRip().ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (!completed)
            {// File operations that have not been completed can still create files.
                await Task.Delay(1_000).ConfigureAwait(false);
            }

            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Could not delete {directory}: {ex.Message}");
            }
        }
    }

    [DoesNotReturn]
    private static void ThrowFailed(string operation)
        => throw new InvalidOperationException($"The measurement is invalid: {operation} failed.");

    private static string Format(double value, string format)
        => value.ToString(format, CultureInfo.InvariantCulture);

    private async Task Start()
    {
        var product = new CrystalUnit.Builder()
            .Configure(context =>
            {// Only errors are written to the console.
                context.ClearLogOutputResolvers();
                context.AddLogOutputResolver(x =>
                {
                    if (x.LogLevel >= LogLevel.Error)
                    {
                        x.SetOutput<ConsoleLogOutput>();
                    }
                });
            })
            .ConfigureCrystal(context =>
            {
                context.SetCrystalOptions(new CrystalOptions
                {
                    DataDirectory = this.directory,
                    SaveDelay = TimeSpan.FromHours(1),
                });
                context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("Journal"), int.MaxValue, int.MaxValue));
                context.AddCrystal<QuickMeasureRoot>(new CrystalConfiguration(new LocalFileConfiguration("Root.th")));
                context.AddCrystal<QuickMeasurePoint.GoshujinClass>(new CrystalConfiguration(new LocalFileConfiguration("Points.th"))
                {
                    StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Storage")),
                });
            })
            .Build();

        this.control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
        var result = await this.control.PrepareAndLoad(false).ConfigureAwait(false);
        if (result.IsFailure())
        {
            ThrowFailed($"PrepareAndLoad ({result})");
        }

        this.filer = this.control.ResolveFiler(new LocalDirectoryConfiguration(this.directory)).RawFiler;
        this.rootCrystal = this.control.GetCrystal<QuickMeasureRoot>();
        this.root = this.rootCrystal.Data;
        this.root.Count = InitialValue;
        this.root.Name = Text;

        this.goshujin = this.control.GetCrystal<QuickMeasurePoint.GoshujinClass>().Data;
        for (var i = 1; i <= NumberOfPoints; i++)
        {
            await this.CreatePoint(i).ConfigureAwait(false);
        }

        this.points = this.goshujin.GetArray().OrderBy(x => x.Id).ToArray();
        if (this.points.Length != NumberOfPoints)
        {
            ThrowFailed("the creation of the storage points");
        }

        await this.control.Store().ConfigureAwait(false);
    }

    private async Task Measure()
    {
        Console.WriteLine($"CrystalData quick measurement | .NET {Environment.Version} | {NumberOfPoints:#,0} storage points, a journal, local files | best of {NumberOfRuns} runs | us = microseconds");

        // Data in memory: 2,000,000, 5,000,000, and 1,000,000 operations in a run. The records of a section need about 0.5 MB.
        await this.MeasureInMemory("Change a journaled property", 80, 25, ChangesPerBatch, this.ChangeProperty).ConfigureAwait(false);
        await this.MeasureInMemory("Get the data of a storage point in memory", 25, 100, NumberOfPoints, this.GetPoints).ConfigureAwait(false);
        await this.MeasureInMemory("Lock a storage point in memory and change it", 50, 10, NumberOfPoints, this.LockAndChangePoints).ConfigureAwait(false);
        await this.control.Store().ConfigureAwait(false);

        // Files
        await this.MeasureFiles("Load a storage point from its file", 1, NumberOfPoints, this.ReleasePoints, this.LoadPoints).ConfigureAwait(false);
        await this.MeasureFiles("Save a changed storage point", 1, FileOperations, this.ChangePoints, this.SavePoints).ConfigureAwait(false);
        await this.MeasureFiles("Save a new storage point", 1, FileOperations, this.DeleteNewPoints, this.CreateAndSavePoints).ConfigureAwait(false);
        await this.DeleteNewPoints().ConfigureAwait(false);
        await this.MeasureFiles("Save a small crystal after a change", 1, FileOperations, default, this.ChangeAndSaveCrystal).ConfigureAwait(false);
        await this.control.Store().ConfigureAwait(false);
        await this.MeasureFiles($"Save everything after changing {PointsPerStore} storage points", StoresPerRun, 1, this.ChangePointsForStore, this.StoreAll).ConfigureAwait(false);
        await this.MeasureFiles($"Record {ChangesPerBatch:#,0} changes and flush the journal", 1, FileOperations, default, this.RecordAndFlush).ConfigureAwait(false);
    }

    #region Measurement

    /// <summary>
    /// Measures an operation that completes synchronously, on one thread, with the allocation of this thread.
    /// </summary>
    /// <param name="name">The name of the operation.</param>
    /// <param name="sections">
    /// The number of measured sections in a run. The journal is written between the sections, which is not measured:
    /// the records of a section must fit in the buffer of the journal (1 MB), as with the default settings, which write the journal every second.
    /// Otherwise, the measured thread also creates the journal files in memory, and allocates their buffers if more than 16 MB are written at once.
    /// </param>
    /// <param name="batchesPerSection">The number of times that the batch is executed in a section.</param>
    /// <param name="operationsPerBatch">The number of operations that the batch executes.</param>
    /// <param name="batch">The measured operations.</param>
    private Task MeasureInMemory(string name, int sections, int batchesPerSection, int operationsPerBatch, Action batch)
        => Task.Factory.StartNew(() => this.MeasureInMemoryCore(name, sections, batchesPerSection, operationsPerBatch, batch), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void MeasureInMemoryCore(string name, int sections, int batchesPerSection, int operationsPerBatch, Action batch)
    {
        var operations = (double)sections * batchesPerSection * operationsPerBatch;
        var times = new double[NumberOfRuns];
        var allocations = new double[NumberOfRuns];
        for (var run = -1; run < NumberOfRuns; run++)
        {// The first run is the warm-up.
            this.Settle().GetAwaiter().GetResult();
            var ticks = 0L;
            var bytes = 0L;
            for (var section = 0; section < sections; section++)
            {
                this.StoreJournalAndSpin();

                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < batchesPerSection; i++)
                {
                    batch();
                }

                ticks += Stopwatch.GetTimestamp() - start;
                bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            }

            if (run >= 0)
            {
                times[run] = Stopwatch.GetElapsedTime(0, ticks).TotalNanoseconds / operations;
                allocations[run] = bytes / operations;
            }
        }

        this.StoreJournalAndSpin();
        this.Report(name, "ns", 1d, times, allocations);
    }

    /// <summary>
    /// Measures an asynchronous operation, with the allocation of the whole process, since continuations run on other threads.
    /// </summary>
    /// <param name="name">The name of the operation.</param>
    /// <param name="repetitions">The number of times that the preparation and the body are executed in a run.</param>
    /// <param name="operationsPerRepetition">The number of operations that the body executes.</param>
    /// <param name="prepare">The preparation, which is not measured.</param>
    /// <param name="body">The measured operations.</param>
    private async Task MeasureFiles(string name, int repetitions, int operationsPerRepetition, Func<Task>? prepare, Func<Task> body)
    {
        var operations = (double)repetitions * operationsPerRepetition;
        var times = new double[NumberOfRuns];
        var allocations = new double[NumberOfRuns];
        for (var run = -1; run < NumberOfRuns; run++)
        {// The first run is the warm-up.
            var ticks = 0L;
            var bytes = 0L;
            for (var i = 0; i < repetitions; i++)
            {
                // The old files of storage points are deleted when the journal is written. They are not included in the measurement.
                await this.StoreJournal().ConfigureAwait(false);
                if (prepare is not null)
                {
                    await prepare().ConfigureAwait(false);
                }

                await this.Settle().ConfigureAwait(false);

                var allocated = GC.GetTotalAllocatedBytes(true);
                var start = Stopwatch.GetTimestamp();
                await body().ConfigureAwait(false);
                ticks += Stopwatch.GetTimestamp() - start;
                bytes += GC.GetTotalAllocatedBytes(true) - allocated;
            }

            if (run >= 0)
            {
                times[run] = Stopwatch.GetElapsedTime(0, ticks).TotalNanoseconds / operations;
                allocations[run] = bytes / operations;
            }
        }

        this.Report(name, "us", 1_000d, times, allocations);
    }

    /// <summary>
    /// Waits for the queued file operations (e.g. the deletion of old files), and collects the garbage.
    /// </summary>
    private async Task Settle()
    {
        await this.filer.FlushAsync(false).ConfigureAwait(false);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private async Task StoreJournal()
    {
        var result = await this.control.Journal!.StoreData().ConfigureAwait(false);
        if (result.IsFailure())
        {
            ThrowFailed($"the save of the journal ({result})");
        }
    }

    /// <summary>
    /// Writes the journal, and spins until the files have been written, so that the measuring thread does not sleep between the sections.
    /// </summary>
    private void StoreJournalAndSpin()
    {
        var task = this.StoreJournal();
        while (!task.IsCompleted)
        {
            Thread.SpinWait(50);
        }

        task.GetAwaiter().GetResult();
    }

    private void Report(string name, string unit, double nanosecondsPerUnit, double[] times, double[] allocations)
    {
        var line = $"{name} | {Format(times.Min() / nanosecondsPerUnit, "#,0.0")} {unit} | {Format(allocations.Min(), "#,0")} B";
        if (this.showRuns)
        {
            line += $" | {string.Join(", ", times.Select(x => Format(x / nanosecondsPerUnit, "#,0.0")))} {unit} | {string.Join(", ", allocations.Select(x => Format(x, "#,0.0")))} B";
        }

        Console.WriteLine(line);
    }

    #endregion

    #region Operations

    private void ChangeProperty()
    {
        var root = this.root;
        for (var i = 0; i < ChangesPerBatch; i++)
        {
            root.Count++;
        }
    }

    private void GetPoints()
    {
        foreach (var x in this.points)
        {
            var task = x.TryGet();
            var data = task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
            if (data is null)
            {
                ThrowFailed("TryGet");
            }
        }
    }

    private void LockAndChangePoints()
    {
        foreach (var x in this.points)
        {
            var task = x.TryLock();
            using (var scope = task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult())
            {
                if (!scope.IsValid)
                {
                    ThrowFailed($"TryLock ({scope.Result})");
                }

                scope.Data.Value++;
            }
        }
    }

    private async Task ReleasePoints()
    {
        foreach (var x in this.points)
        {
            if (!await x.StoreData(StoreMode.ForceRelease).ConfigureAwait(false))
            {
                ThrowFailed("the release of a storage point");
            }
        }

        if (this.control.StorageControl.MemoryUsage != 0)
        {
            ThrowFailed("the release of the storage points");
        }
    }

    private async Task LoadPoints()
    {
        foreach (var x in this.points)
        {
            if (await x.TryGet().ConfigureAwait(false) is null)
            {
                ThrowFailed("the load of a storage point");
            }
        }
    }

    private Task ChangePoints()
        => this.ChangePoints(0, FileOperations);

    private async Task ChangePoints(int start, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using (var scope = await this.points[(start + i) % NumberOfPoints].TryLock().ConfigureAwait(false))
            {
                if (!scope.IsValid)
                {
                    ThrowFailed($"TryLock ({scope.Result})");
                }

                scope.Data.Value++;
            }
        }
    }

    private async Task SavePoints()
    {
        for (var i = 0; i < FileOperations; i++)
        {
            if (!await this.points[i].StoreData(StoreMode.StoreOnly).ConfigureAwait(false))
            {
                ThrowFailed("the save of a storage point");
            }
        }
    }

    private async Task CreateAndSavePoints()
    {
        for (var i = 1; i <= FileOperations; i++)
        {
            var point = await this.CreatePoint(NumberOfPoints + i).ConfigureAwait(false);
            if (!await point.StoreData(StoreMode.StoreOnly).ConfigureAwait(false))
            {
                ThrowFailed("the save of a new storage point");
            }
        }
    }

    private async Task<QuickMeasurePoint> CreatePoint(int id)
    {
        using (var scope = await this.goshujin.TryLock(id, AcquisitionMode.CreateOnly).ConfigureAwait(false))
        {
            if (!scope.IsValid)
            {
                ThrowFailed($"the creation of a storage point ({scope.Result})");
            }

            scope.Data.Value = InitialValue;
            scope.Data.Text = Text;
        }

        QuickMeasurePoint? point;
        using (this.goshujin.LockObject.EnterScope())
        {
            point = this.goshujin.IdChain.FindFirst(id);
        }

        if (point is null)
        {
            ThrowFailed("the creation of a storage point");
        }

        return point;
    }

    private async Task DeleteNewPoints()
    {
        for (var i = 1; i <= FileOperations; i++)
        {
            await this.goshujin.Delete(NumberOfPoints + i).ConfigureAwait(false);
        }
    }

    private async Task ChangeAndSaveCrystal()
    {
        for (var i = 0; i < FileOperations; i++)
        {
            this.root.Count++;
            var result = await this.rootCrystal.StoreData().ConfigureAwait(false);
            if (result.IsFailure())
            {
                ThrowFailed($"the save of the crystal ({result})");
            }
        }
    }

    private async Task ChangePointsForStore()
    {
        await this.ChangePoints(this.storeOffset, PointsPerStore).ConfigureAwait(false);
        this.storeOffset = (this.storeOffset + PointsPerStore) % NumberOfPoints;
    }

    private Task StoreAll()
        => this.control.Store();

    private async Task RecordAndFlush()
    {
        for (var i = 0; i < FileOperations; i++)
        {
            this.ChangeProperty();
            await this.StoreJournal().ConfigureAwait(false);
        }
    }

    #endregion
}

/// <summary>
/// The data of the small crystal of <see cref="QuickMeasure"/>.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class QuickMeasureRoot
{
    [Key(0)]
    public partial int Count { get; set; }

    [Key(1)]
    public partial string Name { get; set; } = string.Empty;
}

/// <summary>
/// The data of a storage point of <see cref="QuickMeasure"/>.
/// </summary>
[TinyhandObject(Structural = true)]
public partial class QuickMeasureData
{
    [Key(0)]
    public partial int Value { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;
}

/// <summary>
/// A storage point of <see cref="QuickMeasure"/> in a collection.
/// </summary>
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.ReadCommitted)]
public partial class QuickMeasurePoint : StoragePoint<QuickMeasureData>
{
    [Key(1)] // Key 0 is reserved for StoragePoint.
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered)]
    public int Id { get; private set; }
}
