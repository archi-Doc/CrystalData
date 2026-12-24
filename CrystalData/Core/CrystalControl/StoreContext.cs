// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Describes the operation that saves data.<br/>
/// It reaches the storage points in the data with the execution context, since <see cref="IStructuralObject.StoreData(StoreMode)"/> has no parameter for it.
/// </summary>
internal sealed class StoreContext
{
    private static readonly AsyncLocal<StoreContext?> CurrentContext = new();

    /// <summary>
    /// Gets or sets the operation that calls the current method, or <see langword="null"/> if a user saves the data directly.<br/>
    /// Set it in an asynchronous method: it is restored when the method returns.
    /// </summary>
    public static StoreContext? Current
    {
        get => CurrentContext.Value;
        set => CurrentContext.Value = value;
    }

    /// <summary>
    /// Gets the token of the current operation. A release cannot be canceled, since some collections would not accept new writers afterwards.
    /// </summary>
    /// <param name="storeMode">The persistence and release mode.</param>
    /// <returns>The token that ends a wait.</returns>
    public static CancellationToken GetCancellationToken(StoreMode storeMode)
        => storeMode == StoreMode.StoreOnly && Current is { } context ? context.CancellationToken : default;

    /// <summary>
    /// Gets a value indicating whether the data is saved by the background task, which must not wait for locks held by users.
    /// </summary>
    public bool IsBackground { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="StorageControl"/> saves or releases all storage objects in memory in the same operation, so that this is not done with their parents.
    /// </summary>
    public bool IncludesStorageObjects { get; init; }

    /// <summary>
    /// Gets the token that ends the wait for a lock.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }
}
