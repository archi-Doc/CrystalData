// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Filer;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// A filer that calls functions immediately before and after the operations that write a storage file, as if the thread was interrupted there.
/// </summary>
public class InterceptedFiler : DispatchProxy
{
    private IFiler filer = default!;

    /// <summary>
    /// Gets or sets the action that is called before a write operation is added to the queue.
    /// </summary>
    public Action? Writing { get; set; }

    /// <summary>
    /// Gets or sets the function that is called when a write operation has been completed, before the caller is notified.
    /// </summary>
    public Func<Task>? Written { get; set; }

    /// <summary>
    /// Replaces the filer of the main directory of a storage.
    /// </summary>
    /// <param name="storage">The storage.</param>
    /// <returns>The new filer.</returns>
    public static InterceptedFiler Insert(IStorage storage)
    {
        var field = storage.GetType().GetField("mainFiler", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var proxy = Create<IFiler, InterceptedFiler>();
        var filer = (InterceptedFiler)(object)proxy;
        filer.filer = (IFiler)field.GetValue(storage)!;
        field.SetValue(storage, proxy);
        return filer;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name != nameof(IFiler.WriteAsync))
        {
            return targetMethod.Invoke(this.filer, args);
        }

        this.Writing?.Invoke();
        var task = (Task<CrystalResult>)targetMethod.Invoke(this.filer, args)!;
        return this.Written is { } written ? Wait(task, written) : task;
    }

    private static async Task<CrystalResult> Wait(Task<CrystalResult> task, Func<Task> written)
    {
        var result = await task;
        await written();
        return result;
    }
}
