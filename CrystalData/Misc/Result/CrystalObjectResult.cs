// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// A result with an object.
/// </summary>
/// <typeparam name="T">The type of the object.</typeparam>
public readonly struct CrystalObjectResult<T>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalObjectResult{T}"/> struct with an object.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="data">The object.</param>
    public CrystalObjectResult(CrystalResult result, T? data)
    {
        this.Result = result;
        this.Data = data;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalObjectResult{T}"/> struct without an object.
    /// </summary>
    /// <param name="result">The result.</param>
    public CrystalObjectResult(CrystalResult result)
    {
        this.Result = result;
        this.Data = default;
    }

    /// <summary>
    /// Gets a value indicating whether the operation has succeeded.
    /// </summary>
    public bool IsSuccess => this.Result == CrystalResult.Success;

    /// <summary>
    /// Gets a value indicating whether the operation has not succeeded, see <see cref="Result"/>.
    /// </summary>
    public bool IsFailure => this.Result != CrystalResult.Success;

    /// <summary>
    /// The result of the operation.
    /// </summary>
    public readonly CrystalResult Result;

    /// <summary>
    /// The object, or the default value after a failure.
    /// </summary>
    public readonly T? Data;
}
