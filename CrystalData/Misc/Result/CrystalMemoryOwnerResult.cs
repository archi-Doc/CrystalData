// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The result of reading a file, with the data in pooled memory. Call <see cref="Return"/> exactly once when the data is no longer needed.
/// </summary>
public readonly struct CrystalMemoryOwnerResult
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalMemoryOwnerResult"/> struct with data.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="data">The data. The new instance takes over the ownership.</param>
    public CrystalMemoryOwnerResult(CrystalResult result, BytePool.RentedReadOnlyMemory data)
    {
        this.Result = result;
        this.Data = data;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalMemoryOwnerResult"/> struct without data.
    /// </summary>
    /// <param name="result">The result.</param>
    public CrystalMemoryOwnerResult(CrystalResult result)
    {
        this.Result = result;
        this.Data = default;
    }

    /// <summary>
    /// Returns the memory to the pool. Do not use <see cref="Data"/> afterwards, and do not call this method twice.
    /// </summary>
    public void Return() => this.Data.Return();

    /// <summary>
    /// Gets a value indicating whether the data was read.
    /// </summary>
    public bool IsSuccess => this.Result == CrystalResult.Success;

    /// <summary>
    /// Gets a value indicating whether the data was not read, see <see cref="Result"/>.
    /// </summary>
    public bool IsFailure => this.Result != CrystalResult.Success;

    /// <summary>
    /// The result of the operation.
    /// </summary>
    public readonly CrystalResult Result;

    /// <summary>
    /// The data, which is empty after a failure. Use <c>Data.Span</c> or <c>Data.Memory</c> to read it.
    /// </summary>
    public readonly BytePool.RentedReadOnlyMemory Data;

    /// <summary>
    /// Returns the result and the length of the data as text.
    /// </summary>
    /// <returns>The text for logs and messages.</returns>
    public override string ToString()
        => $"{this.Result} Data[{this.Data.Memory.Length}]";
}
