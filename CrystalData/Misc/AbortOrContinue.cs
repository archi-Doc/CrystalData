// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The answer of <see cref="UserInterface.ICrystalDataQuery"/>.
/// </summary>
public enum AbortOrContinue
{
    /// <summary>
    /// Stop loading, and report the failure.
    /// </summary>
    Abort,

    /// <summary>
    /// Continue without the old data.
    /// </summary>
    Continue,
}
