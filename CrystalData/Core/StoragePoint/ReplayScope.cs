// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Internal;

/// <summary>
/// Indicates that the current thread is applying journal records or comparing the restored data.<br/>
/// Storage points must not change the actual storage or the journal in the meantime.
/// </summary>
internal ref struct ReplayScope
{
    [ThreadStatic]
    private static int depth;

    /// <summary>
    /// Gets a value indicating whether the current thread is in a replay scope.
    /// </summary>
    public static bool IsActive => depth != 0;

    /// <summary>
    /// Enters a replay scope. The scope must be disposed on the same thread.
    /// </summary>
    /// <returns>The scope to dispose.</returns>
    public static ReplayScope Enter()
    {
        depth++;
        return default;
    }

    public readonly void Dispose()
        => depth--;
}
