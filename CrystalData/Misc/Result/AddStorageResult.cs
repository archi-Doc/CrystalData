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
    /// The directory cannot be created.
    /// </summary>
    WriteError,
}
