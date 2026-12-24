// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Specifies the state of a crystal, see <see cref="ICrystal.State"/>.
/// </summary>
public enum CrystalState
{
    /// <summary>
    /// The crystal has not been prepared, or its settings have been changed. The data is not saved in this state.
    /// </summary>
    Initial,

    /// <summary>
    /// The crystal has been prepared. The data is saved automatically.
    /// </summary>
    Prepared,

    /// <summary>
    /// The crystal has been deleted, see <see cref="ICrystal.Delete"/>.
    /// </summary>
    Deleted,
}
