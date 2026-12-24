// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.Results;

/// <summary>
/// The result of checking a directory with <see cref="Filer.LocalFiler.CheckDirectory(CrystalControl, string)"/>.
/// </summary>
public enum AddStorageResult
{
    /// <summary>
    /// The directory can be used.
    /// </summary>
    Success,

    /// <summary>
    /// The path is already in use.
    /// </summary>
    DuplicatePath,

    /// <summary>
    /// The directory cannot be created.
    /// </summary>
    WriteError,

    /// <summary>
    /// The access key of the bucket is missing.
    /// </summary>
    NoStorageKey,
}
