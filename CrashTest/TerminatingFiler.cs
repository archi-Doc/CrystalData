// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Reflection;
using CrystalData;
using CrystalData.Filer;

namespace CrashTest;

/// <summary>
/// Describes the file operation at which a process terminates itself.
/// </summary>
/// <param name="Phase">The phase of the session, see <see cref="Worker"/>.</param>
/// <param name="Number">The number of the operation since the start of the phase.</param>
/// <param name="Moment">The moment.</param>
/// <param name="IsKilled"><see langword="true"/> to use <see cref="Process.Kill()"/>, or <see langword="false"/> to use <see cref="Environment.FailFast(string)"/>.</param>
public sealed record Termination(string Phase, int Number, TerminationMoment Moment, bool IsKilled)
{
    /// <summary>
    /// Converts the text of <see cref="ToString"/> to a termination.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The termination, or <see langword="null"/> if the text is empty.</returns>
    public static Termination? Parse(string text)
        => text.Split(':') is [var phase, var number, var moment, var isKilled] ? new(phase, int.Parse(number), Enum.Parse<TerminationMoment>(moment), bool.Parse(isKilled)) : default;

    /// <inheritdoc/>
    public override string ToString()
        => $"{this.Phase}:{this.Number}:{this.Moment}:{this.IsKilled}";
}

/// <summary>
/// The moment of a file operation at which a process terminates itself.
/// </summary>
public enum TerminationMoment
{
    /// <summary>
    /// Nothing has been done.
    /// </summary>
    Before,

    /// <summary>
    /// The file has been created, but is empty.
    /// </summary>
    Created,

    /// <summary>
    /// A part of the data has been written.
    /// </summary>
    Written,

    /// <summary>
    /// The operation has been completed, but the caller has not been notified.
    /// </summary>
    Completed,
}

/// <summary>
/// The filer for local files. It writes all operations that change files to the log, and can terminate the process at one of them.
/// </summary>
public sealed class TerminatingFiler : LocalFiler
{
    private readonly Func<string> getPhase;
    private int remaining = int.MaxValue;
    private Termination? termination;

    /// <summary>
    /// Initializes a new instance of the <see cref="TerminatingFiler"/> class, and replaces the filer for local files. Call it before the control is prepared.
    /// </summary>
    /// <param name="control">The control.</param>
    /// <param name="getPhase">Gets the present phase for the log.</param>
    public TerminatingFiler(CrystalControl control, Func<string> getPhase)
        : base(control.Root)
    {
        this.getPhase = getPhase;
        typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);
    }

    /// <summary>
    /// Terminates the process at a later operation.
    /// </summary>
    /// <param name="termination">The operation.</param>
    public void Set(Termination termination)
    {
        this.termination = termination;
        Volatile.Write(ref this.remaining, termination.Number);
    }

    /// <inheritdoc/>
    protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref this.remaining) != int.MaxValue && Interlocked.Decrement(ref this.remaining) == 0)
        {
            await this.Terminate(work, cancellationToken);
        }

        await base.ProcessJobAsync(work, cancellationToken);
        if (work.Type is not FilerWork.WorkType.Read and not FilerWork.WorkType.List)
        {
            SessionLog.Write(SessionLog.FileOperation, $"{work.Type} {work.Path} {work.WriteData.Memory.Length} {work.Result}");
        }
    }

    private async Task Terminate(FilerWork work, CancellationToken cancellationToken)
    {
        var moment = this.termination!.Moment;
        if (moment == TerminationMoment.Completed)
        {
            await base.ProcessJobAsync(work, cancellationToken);
        }
        else if (moment != TerminationMoment.Before && work.Type == FilerWork.WorkType.Write)
        {
            try
            {
                using var handle = File.OpenHandle(this.GetQueuePath(work.Path), FileMode.OpenOrCreate, FileAccess.Write);
                if (moment == TerminationMoment.Written)
                {
                    var length = work.WriteData.Memory.Length / 2;
                    if (work.Path.Contains("journal"))
                    {// Linux leaves complete pages. Other incomplete journal files are regarded as damaged.
                        length -= length % 4_096;
                    }

                    RandomAccess.Write(handle, work.WriteData.Memory.Span[..length], work.Offset);
                }
            }
            catch (IOException)
            {// The directory does not exist yet.
            }
        }

        SessionLog.Write(SessionLog.Terminated, $"{this.getPhase()} {work.Type} {work.Path} {moment}");
        if (this.termination.IsKilled)
        {
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
        }

        Environment.FailFast(null);
    }
}
