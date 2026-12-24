// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// Registers the crystals, the options, and the journal in <see cref="CrystalUnit.Builder.ConfigureCrystal(Action{ICrystalConfigurationContext})"/>.
/// </summary>
public interface ICrystalConfigurationContext
{
    /// <summary>
    /// Sets the options for all crystals.
    /// </summary>
    /// <param name="options">The options. They replace all previous options, including <see cref="CrystalOptions.DataDirectory"/>.</param>
    void SetCrystalOptions(CrystalOptions options);

    /// <summary>
    /// Registers a data type and the location of its data. If a type is registered twice, the last configuration is used.
    /// </summary>
    /// <typeparam name="TData">
    /// A class with <c>[TinyhandObject]</c>, or the <c>GoshujinClass</c> of a ValueLink collection. Use <c>[TinyhandObject(Structural = true)]</c>, so that changes are detected.
    /// </typeparam>
    /// <param name="configuration">The settings of the crystal.</param>
    /// <remarks>
    /// After <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>, the DI container provides <see cref="ICrystal{TData}"/>, and <typeparamref name="TData"/> itself.
    /// To save several files of the same type, use <see cref="CrystalControl.CreateCrystal{TData}(CrystalConfiguration, bool)"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// context.AddCrystal&lt;AppData&gt;(new CrystalConfiguration(new LocalFileConfiguration("Data/App.th")));
    /// context.AddCrystal&lt;Item.GoshujinClass&gt;(new CrystalConfiguration(new LocalFileConfiguration("Data/Items.th")));
    /// </code>
    /// </example>
    void AddCrystal<TData>(CrystalConfiguration configuration)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>;

    /*bool TryAddCrystal<TData>(CrystalConfiguration configuration)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>;*/

    /// <summary>
    /// Sets the journal for all crystals. It replaces a journal that was set before.
    /// </summary>
    /// <param name="configuration">The journal, usually a <see cref="SimpleJournalConfiguration"/>.</param>
    void SetJournal(JournalConfiguration configuration);

    /// <summary>
    /// Sets the journal for all crystals, unless a journal has already been set.
    /// </summary>
    /// <param name="configuration">The journal, usually a <see cref="SimpleJournalConfiguration"/>.</param>
    /// <returns><see langword="true"/> if the journal was set; <see langword="false"/> if another journal had been set.</returns>
    bool TrySetJournal(JournalConfiguration configuration);
}
