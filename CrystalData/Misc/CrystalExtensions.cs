// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand.IO;

/// <summary>
/// Contains extension methods for the DI container and for <see cref="CrystalResult"/>. No <c>using</c> directive is needed.
/// </summary>
public static class CrystalExtensions
{
    /// <summary>
    /// Indicates that the background tasks of CrystalData run in an independent group.
    /// </summary>
    public const bool GroupIndependence = true;

    /// <summary>
    /// The name of the group of the background tasks.
    /// </summary>
    public const string GroupName = "CrystalData";

    /// <summary>
    /// Gets the file extension of a format.
    /// </summary>
    /// <param name="saveFormat">The format.</param>
    /// <returns><c>.tinyhand</c> for <see cref="SaveFormat.Utf8"/>; otherwise, <c>.th</c>.</returns>
    public static string ToExtension(this SaveFormat saveFormat)
        => saveFormat switch
        {
            SaveFormat.Binary => CrystalControl.BinaryExtension,
            SaveFormat.Utf8 => CrystalControl.Utf8Extension,
            _ => CrystalControl.BinaryExtension,
        };

    /// <summary>
    /// Gets the data of a registered crystal. Call <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/> before.
    /// </summary>
    /// <typeparam name="TData">The data type.</typeparam>
    /// <param name="provider">The DI container.</param>
    /// <returns>The current data, the same object as <see cref="ICrystal{TData}.Data"/>.</returns>
    /// <exception cref="InvalidOperationException">The type is not registered, or <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/> has not been called.</exception>
    /// <exception cref="IOException">The data cannot be loaded.</exception>
    /// <example>
    /// <code>
    /// var data = services.GetRequiredData&lt;AppData&gt;();
    /// data.Count++;
    /// </code>
    /// </example>
    public static TData GetRequiredData<TData>(this IServiceProvider provider)
        where TData : class, ITinyhandSerializable<TData>, ITinyhandReconstructable<TData>
    {
        return ((ICrystal<TData>)provider.GetRequiredService(typeof(ICrystal<TData>))).Data;
    }

    /// <summary>
    /// Gets a writer to add a record to the journal. It is used by generated code and by implementations of custom journal records.
    /// </summary>
    /// <param name="obj">The structural object that has changed.</param>
    /// <param name="writer">When this method returns <see langword="true"/>, the writer. Pass it to <c>AddJournalAndDispose()</c> of the root.</param>
    /// <returns><see langword="true"/> if the object belongs to a crystal with a journal; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetJournalWriter(this IStructuralObject obj, out TinyhandWriter writer)
    {
        if (obj.StructuralRoot is not null)
        {
            return obj.StructuralRoot.TryGetJournalWriter(JournalType.Record, out writer);
        }
        else
        {
            writer = default;
            return false;
        }
    }

    /// <summary>
    /// Determines whether an operation has succeeded.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns><see langword="true"/> if the result is <see cref="CrystalResult.Success"/>; otherwise, <see langword="false"/>.</returns>
    public static bool IsSuccess(this CrystalResult result)
        => result == CrystalResult.Success;

    /// <summary>
    /// Determines whether an operation has not succeeded.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns><see langword="true"/> if the result is not <see cref="CrystalResult.Success"/>; otherwise, <see langword="false"/>. It is also <see langword="true"/> for <see cref="CrystalResult.Started"/>.</returns>
    public static bool IsFailure(this CrystalResult result)
        => result != CrystalResult.Success;

    /// <summary>
    /// Determines whether data that may exist could not be read, as opposed to missing or invalid data.
    /// </summary>
    /// <param name="result">The result to check.</param>
    /// <returns><c>true</c> if reading failed for a possibly temporary reason (e.g. a locked file); otherwise, <c>false</c>.</returns>
    internal static bool IsUnreadable(this CrystalResult result)
        => result is not (CrystalResult.Success or CrystalResult.NotFound or CrystalResult.CorruptedData or CrystalResult.DeserializationFailed);

    internal static ExecutionGroup GetCrystalDataGroup(this ExecutionRoot root)
        => root.IndependentGroup.GetOrAddGroup(GroupIndependence, GroupName);
}
