// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text.RegularExpressions;
using Arc.Threading;
using CrystalData;
using CrystalData.Filer;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// A local filer that delays, rejects, or loses the writes of some files, e.g. because the device is slow or full, or the process ends in the meantime.<br/>
/// It can also reject deletions, as Windows does for a file that is in use. Other systems delete such files.
/// </summary>
public sealed class ControlledFiler : LocalFiler
{
    public enum WriteMode
    {
        /// <summary>
        /// The file is written.
        /// </summary>
        Write,

        /// <summary>
        /// The operation fails, and the file is not written.
        /// </summary>
        Reject,

        /// <summary>
        /// The operation succeeds, but the file is not written. Use it only if the process is terminated without saving anything afterwards.
        /// </summary>
        Lose,
    }

    private readonly Func<FilerWork, bool> predicate;
    private readonly bool controlsDeletions;
    private readonly TaskCompletionSource writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile TaskCompletionSource? gate;
    private volatile WriteMode mode;
    private int numberOfBlockedWrites;

    /// <summary>
    /// Initializes a new instance of the <see cref="ControlledFiler"/> class, and replaces the filer for local files. Call it before the control is prepared.
    /// </summary>
    /// <param name="control">The control.</param>
    /// <param name="predicate">Returns whether an operation is controlled.</param>
    /// <param name="controlsDeletions">Whether the deletions of files and directories are controlled instead of the writes.</param>
    public ControlledFiler(CrystalControl control, Func<FilerWork, bool> predicate, bool controlsDeletions = false)
        : base(control.Root)
    {
        this.predicate = predicate;
        this.controlsDeletions = controlsDeletions;
        this.MaxConcurrentTasks = 100; // The suspended writes must not prevent other operations, e.g. of the journal.
        typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);
    }

    /// <summary>
    /// Gets a task that ends when the first controlled write has started.
    /// </summary>
    public Task WriteStarted => this.writeStarted.Task;

    /// <summary>
    /// Gets the number of writes that have been suspended by <see cref="Block"/>.
    /// </summary>
    public int NumberOfBlockedWrites => Volatile.Read(ref this.numberOfBlockedWrites);

    /// <summary>
    /// Determines whether the data of a storage point is written.
    /// </summary>
    /// <param name="work">The operation.</param>
    /// <returns><see langword="true"/> if the file belongs to a storage point.</returns>
    public static bool IsStorageFile(FilerWork work)
        => Regex.IsMatch(work.Path, @"[/\\][0-9a-f]{2}[/\\][0-9a-f]{6}$");

    /// <summary>
    /// Replaces the filer for local files, and rejects the deletion of a file or a directory until <see cref="Continue(WriteMode)"/> is called.
    /// </summary>
    /// <param name="control">The control.</param>
    /// <param name="path">The path.</param>
    /// <returns>The filer.</returns>
    public static ControlledFiler RejectDeletion(CrystalControl control, string path)
    {
        var name = Path.GetFileName(path);
        var filer = new ControlledFiler(control, x => Path.GetFileName(Path.TrimEndingDirectorySeparator(x.Path)) == name, true);
        filer.Continue(WriteMode.Reject);
        return filer;
    }

    /// <summary>
    /// Suspends the controlled writes.
    /// </summary>
    public void Block()
        => this.gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Sets the result of the controlled writes, and continues the suspended ones.
    /// </summary>
    /// <param name="mode">The result.</param>
    public void Continue(WriteMode mode)
    {
        this.mode = mode;
        this.gate?.TrySetResult();
    }

    protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
    {
        var isControlled = this.controlsDeletions
            ? work.Type is FilerWork.WorkType.Delete or FilerWork.WorkType.DeleteDirectory or FilerWork.WorkType.DeleteEmptyDirectory
            : work.Type == FilerWork.WorkType.Write;
        if (isControlled && this.predicate(work))
        {
            this.writeStarted.TrySetResult();
            if (this.gate is { } gate)
            {
                Interlocked.Increment(ref this.numberOfBlockedWrites);
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (this.mode != WriteMode.Write)
            {
                typeof(FilerWork).GetProperty(nameof(FilerWork.Result))!.SetValue(work, this.mode == WriteMode.Reject ? CrystalResult.FileOperationError : CrystalResult.Success);
                return;
            }
        }

        await base.ProcessJobAsync(work, cancellationToken);
    }
}
