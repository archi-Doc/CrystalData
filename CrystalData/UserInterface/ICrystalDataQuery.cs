// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData.UserInterface;

/// <summary>
/// Decides what happens if data cannot be loaded. It is used by <c>PrepareAndLoad(useQuery: true)</c>.
/// </summary>
/// <remarks>
/// The default implementation asks on the console. To use your own, register it: <c>context.AddSingleton&lt;ICrystalDataQuery, MyQuery&gt;()</c>.<br/>
/// With <c>useQuery: false</c>, this interface is not used: loading continues if there is no valid data, fails if a file cannot be read, and a newer backup is loaded.
/// </remarks>
public interface ICrystalDataQuery
{
    /// <summary>
    /// Called if a snapshot exists but cannot be read, or if a crystal with <see cref="CrystalConfiguration.RequiredForLoading"/> was saved before but has no valid data.
    /// </summary>
    /// <param name="configuration">The file.</param>
    /// <param name="result">The reason, for example <see cref="CrystalResult.FileOperationError"/>, <see cref="CrystalResult.NotFound"/>, or <see cref="CrystalResult.CorruptedData"/>.</param>
    /// <returns>
    /// <see cref="AbortOrContinue.Abort"/> to let <c>PrepareAndLoad</c> return <paramref name="result"/>;
    /// <see cref="AbortOrContinue.Continue"/> to use an older snapshot if there is one, or to create new data with default values, which <b>replaces the old data</b>.
    /// </returns>
    Task<AbortOrContinue> FailedToLoad(FileConfiguration configuration, CrystalResult result);

    /// <summary>
    /// Called if the backup is newer than the main file.
    /// </summary>
    /// <param name="path">The path of the backup.</param>
    /// <returns><see cref="YesOrNo.Yes"/> to load the backup, and to copy it to the main location; otherwise, the main file is loaded if it is valid.</returns>
    Task<YesOrNo> LoadBackup(string path);
}
