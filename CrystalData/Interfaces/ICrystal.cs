// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// A crystal: the data of one type, and the files it is saved in. <see cref="ICrystal{TData}"/> is the same interface with typed data.
/// </summary>
public interface ICrystal : IStructuralObject, IStructuralRoot, IPersistable
{
    /// <summary>
    /// Gets the control that this crystal belongs to.
    /// </summary>
    CrystalControl CrystalControl { get; }

    /// <summary>
    /// Gets the settings in use, including the file name and the values of <see cref="CrystalOptions"/>, such as the backup location, that are used if they are not set.
    /// </summary>
    CrystalConfiguration CrystalConfiguration { get; }

    /// <summary>
    /// Gets the journal, or <see langword="null"/> if no journal is configured.
    /// </summary>
    IJournal? Journal { get; }

    /// <summary>
    /// Gets the storage for the data of storage points. It is an empty storage without <see cref="CrystalConfiguration.StorageConfiguration"/>.
    /// </summary>
    IStorage Storage { get; }

    /// <summary>
    /// Gets the state of the crystal.
    /// </summary>
    CrystalState State { get; }

    /// <summary>
    /// Gets the data. If it is not in memory, it is loaded synchronously.
    /// </summary>
    /// <remarks>
    /// To load the data asynchronously and to handle failures, call <see cref="PrepareAndLoad(bool)"/> before. If it has failed, do not use this property: it loads the data without a query, and saves new data if there is no valid file.<br/>
    /// This property does not lock the data. If several threads use it, protect your changes with the lock of the data, see <c>LockMemberName</c> of <c>[TinyhandObject]</c>.<br/>
    /// Do not keep the object after <see cref="CrystalControl.StoreAndRelease(CancellationToken)"/>: get it again from this property.
    /// After <see cref="Delete"/>, this property returns an object with default values that is not saved until the crystal is configured again.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="CrystalControl.PrepareAndLoad(bool, bool)"/> has not been called.</exception>
    /// <exception cref="IOException">The data cannot be loaded, for example because the file is locked.</exception>
    object Data { get; }

    /// <summary>
    /// Replaces the settings, for example to save the data to another location. The data in memory is kept.
    /// </summary>
    /// <param name="configuration">The new settings.</param>
    /// <remarks>
    /// Call <see cref="PrepareAndLoad(bool)"/> afterwards. Until then, the data is not saved, and <see cref="IPersistable.StoreData(StoreMode, CancellationToken)"/> returns <see cref="CrystalResult.NotPrepared"/>.<br/>
    /// If the file has changed, call <c>StoreData()</c>, too: until the new file has been written, a crash loses the data, also with a journal. The old files are not moved or deleted.<br/>
    /// A deleted crystal can be used again after this method.
    /// </remarks>
    void Configure(CrystalConfiguration configuration);

    /// <summary>
    /// Changes the file. The data in memory is kept, and the other settings are not changed.
    /// </summary>
    /// <param name="configuration">The new file.</param>
    /// <remarks>
    /// Call <see cref="PrepareAndLoad(bool)"/>, and then <see cref="IPersistable.StoreData(StoreMode, CancellationToken)"/> to write the new file. Before this, a crash loses the data, also with a journal.<br/>
    /// The old files are not moved or deleted.
    /// </remarks>
    /// <example>
    /// <code>
    /// crystal.ConfigureFile(new LocalFileConfiguration("New/App.th"));
    /// var result = await crystal.PrepareAndLoad(useQuery: false);
    /// if (result.IsSuccess())
    /// {
    ///     result = await crystal.StoreData(StoreMode.StoreOnly, CancellationToken.None);
    /// }
    /// </code>
    /// </example>
    void ConfigureFile(FileConfiguration configuration);

    /// <summary>
    /// Changes the storage. The data of the crystal in memory is kept, and the other settings are not changed.
    /// </summary>
    /// <param name="configuration">The new storage.</param>
    /// <remarks>
    /// Call <see cref="PrepareAndLoad(bool)"/> afterwards. <b>The files of the storage points are not moved</b>: copy the storage directory before you change it.
    /// </remarks>
    void ConfigureStorage(StorageConfiguration configuration);

    /// <summary>
    /// Prepares the files and loads the data. If there is no file, the data is created with default values.
    /// </summary>
    /// <param name="useQuery">
    /// <see langword="true"/> to ask the registered <see cref="UserInterface.ICrystalDataQuery"/> if data cannot be loaded. The default implementation waits for an input on the console.
    /// <see langword="false"/> to continue without a question. Use it in services and tests.
    /// </param>
    /// <returns>
    /// <see cref="CrystalResult.Success"/> if the data was loaded or created, or had been loaded before; <see cref="CrystalResult.Deleted"/> after <see cref="Delete"/>, until the crystal is configured again; otherwise, the reason of the failure.
    /// After a failure, the files are not replaced, and this method can be called again.
    /// </returns>
    /// <remarks>
    /// Crystals that were registered with the builder are loaded by <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.
    /// Call this method for crystals from <see cref="CrystalControl.CreateCrystal{TData}(CrystalConfiguration, bool)"/>, and after the settings have been changed.<br/>
    /// Snapshots that are damaged or cannot be deserialized are deleted, and logged as errors.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="CrystalControl.PrepareAndLoad(bool, bool)"/> has not been called.</exception>
    Task<CrystalResult> PrepareAndLoad(bool useQuery);

    /// <summary>
    /// Deletes the data and all files of the crystal: the snapshots, the backups, and the <b>whole storage directory</b>.
    /// </summary>
    /// <returns><see cref="CrystalResult.Success"/> if the crystal was deleted, or had been deleted before; otherwise, the reason of the failure. This method can be called again.</returns>
    /// <remarks>
    /// If other crystals use the same storage directory, their storage points are deleted, too: only their data that is in memory is saved again. To keep them, delete only the data of the storage points with <see cref="StoragePoint{TData}.DeleteData(DateTime, bool)"/>.<br/>
    /// If the storage directory is <see cref="CrystalOptions.DataDirectory"/> (e.g. an empty path) or contains it, only the files of the storage are deleted.<br/>
    /// The data is loaded before, if necessary. To use the crystal again, call <see cref="Configure(CrystalConfiguration)"/>, <see cref="PrepareAndLoad(bool)"/>, and <c>StoreData()</c>.<br/>
    /// Save the metadata with <see cref="CrystalControl.Store(CancellationToken)"/> or <see cref="CrystalControl.StoreAndRip(CancellationToken)"/>. Otherwise, the next start can regard the files as lost, see <see cref="CrystalConfiguration.RequiredForLoading"/>.
    /// </remarks>
    Task<CrystalResult> Delete();
}

/// <summary>
/// A crystal: data of type <typeparamref name="TData"/>, and the files it is saved in. Get it from the DI container, or from <see cref="CrystalControl"/>.
/// </summary>
/// <typeparam name="TData">The data type, a class with <c>[TinyhandObject]</c>, or the <c>GoshujinClass</c> of a ValueLink collection.</typeparam>
/// <remarks>
/// A background task saves the data after changes. To save it now, call <c>crystal.StoreData()</c>, which returns a <see cref="CrystalResult"/>.
/// If you pass a <see cref="StoreMode"/>, pass a <see cref="CancellationToken"/>, too: with only a <see cref="StoreMode"/>, the method of <see cref="IStructuralObject"/> is called, which returns a <see cref="bool"/>.<br/>
/// If <typeparamref name="TData"/> is not structural, call <c>AddToSaveQueue()</c> after a change.
/// </remarks>
/// <example>
/// <code>
/// public class MyService(ICrystal&lt;AppData&gt; crystal)
/// {
///     public async Task Increment()
///     {
///         crystal.Data.Count++;
///
///         var result = await crystal.StoreData(); // Optional: the change is also saved automatically.
///         if (result.IsFailure())
///         {
///             Console.WriteLine($"Not saved: {result}");
///         }
///     }
/// }
/// </code>
/// </example>
public interface ICrystal<TData> : ICrystal
    where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
{
    /// <inheritdoc cref="ICrystal.Data"/>
    public new TData Data { get; }
}
