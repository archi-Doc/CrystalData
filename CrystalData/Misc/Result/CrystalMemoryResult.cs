// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// A result with data in memory that does not have to be returned.
/// </summary>
public readonly struct CrystalMemoryResult
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalMemoryResult"/> struct with data.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="data">The data.</param>
    public CrystalMemoryResult(CrystalResult result, ReadOnlyMemory<byte> data)
    {
        this.Result = result;
        this.Data = data;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalMemoryResult"/> struct without data.
    /// </summary>
    /// <param name="result">The result.</param>
    public CrystalMemoryResult(CrystalResult result)
    {
        this.Result = result;
        this.Data = default;
    }

    /// <summary>
    /// Gets a value indicating whether the operation has succeeded.
    /// </summary>
    public bool IsSuccess => this.Result == CrystalResult.Success;

    /// <summary>
    /// The result of the operation.
    /// </summary>
    public readonly CrystalResult Result;

    /// <summary>
    /// The data, which is empty after a failure.
    /// </summary>
    public readonly ReadOnlyMemory<byte> Data;

    /// <summary>
    /// Returns the result and the length of the data as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"{this.Result} ReadOnlyMemory:{this.Data.Length}";
}
