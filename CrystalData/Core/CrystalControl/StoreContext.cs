// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Describes the operation that saves data.<br/>
/// It reaches the storage points in the data with the execution context, since <see cref="IStructuralObject.StoreData(StoreMode)"/> has no parameter for it.
/// </summary>
internal sealed class StoreContext
{
    private static readonly AsyncLocal<StoreContext?> CurrentContext = new();
    private static readonly StoreContext UserContext = new(); // Used instead of null while data is being released.

    /// <summary>
    /// Gets a context that does not wait for locks held by users.
    /// </summary>
    public static StoreContext Background { get; } = new() { IsBackground = true, };

    private StoreContext? origin; // The same operation without a release, or null if this object is the origin.
    private StoreContext? tryReleaseContext;
    private StoreContext? forceReleaseContext;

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
    /// Gets the token of the current operation, which ends the wait for a lock.
    /// </summary>
    /// <returns>The token.</returns>
    public static CancellationToken GetCancellationToken()
        => Current is { } context ? context.CancellationToken : default;

    /// <summary>
    /// Sets <see cref="ReleaseMode"/> for the storage points in the data that is about to be stored.<br/>
    /// Call it in an asynchronous method: the previous mode is restored when the method returns.
    /// </summary>
    /// <param name="releaseMode">The mode with which the data is released, or <see cref="StoreMode.StoreOnly"/> if it stays in memory.</param>
    public static void SetReleaseMode(StoreMode releaseMode)
    {
        var context = Current;
        if ((context?.ReleaseMode ?? StoreMode.StoreOnly) != releaseMode)
        {
            Current = (context ?? UserContext).GetContext(releaseMode);
        }
    }

    /// <summary>
    /// Gets a value indicating whether the data is saved by the background task, which must not wait for locks held by users.
    /// </summary>
    public bool IsBackground { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="StorageControl"/> saves or releases all storage objects in memory in the same operation, or saves the changed ones with its save queue, so that this is not done with their parents.
    /// </summary>
    public bool IncludesStorageObjects { get; init; }

    /// <summary>
    /// Gets the context with which a crystal is saved once per <see cref="CrystalConfiguration.SaveInterval"/>, or <see langword="null"/> if this is not the context of the save queues.<br/>
    /// It includes all storage points in the data, because some of their changes may not have been detected.
    /// </summary>
    public StoreContext? FullSaveContext { get; init; }

    /// <summary>
    /// Gets the mode with which the data that contains the storage points is being released, or <see cref="StoreMode.StoreOnly"/> if it stays in memory.<br/>
    /// The data is released in two steps, since a <c>RepeatableRead</c> collection that is a member of the data cannot be opened again:<br/>
    /// 1. <c>StoreData(StoreMode.StoreOnly)</c> does not affect the collections, and the storage points are released with this mode. It fails if one of them is locked.<br/>
    /// 2. <c>StoreData(ReleaseMode)</c> closes the collections. It only fails if a collection has a writer.
    /// </summary>
    public StoreMode ReleaseMode { get; private init; }

    /// <summary>
    /// Gets the token that ends the wait for a lock.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }

    private StoreContext GetContext(StoreMode releaseMode)
    {
        var origin = this.origin ?? this;
        return releaseMode switch
        {
            StoreMode.StoreOnly => origin,
            StoreMode.TryRelease => origin.tryReleaseContext ??= Create(),
            _ => origin.forceReleaseContext ??= Create(),
        };

        StoreContext Create()
            => new()
            {
                origin = origin,
                ReleaseMode = releaseMode,
                IsBackground = origin.IsBackground,
                IncludesStorageObjects = origin.IncludesStorageObjects,
                CancellationToken = origin.CancellationToken,
            };
    }
}
