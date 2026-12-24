// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies the format of saved data.
/// </summary>
public enum SaveFormat
{
    /// <summary>
    /// Uses <see cref="CrystalOptions.DefaultSaveFormat"/>, which is <see cref="Binary"/> unless it is changed.
    /// </summary>
    Default,

    /// <summary>
    /// The binary format of Tinyhand, which is small and fast. The extension is <c>.th</c>.
    /// </summary>
    Binary,

    /// <summary>
    /// The text format of Tinyhand (UTF-8), which can be read and edited. The extension is <c>.tinyhand</c>.
    /// </summary>
    Utf8,
}
