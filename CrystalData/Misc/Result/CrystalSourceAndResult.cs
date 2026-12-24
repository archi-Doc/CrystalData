// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The result of loading data, with the location it was loaded from.
/// </summary>
public readonly struct CrystalSourceAndResult
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalSourceAndResult"/> struct.
    /// </summary>
    /// <param name="source">The location of the data.</param>
    /// <param name="result">The result.</param>
    public CrystalSourceAndResult(CrystalSource source, CrystalResult result)
    {
        this.Source = source;
        this.Result = result;
    }

    /// <summary>
    /// Gets a value indicating whether the data was loaded.
    /// </summary>
    public bool IsSuccess => this.Result == CrystalResult.Success;

    /// <summary>
    /// The location of the data.
    /// </summary>
    public readonly CrystalSource Source;

    /// <summary>
    /// The result of the operation.
    /// </summary>
    public readonly CrystalResult Result;
}
