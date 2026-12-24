// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

/// <summary>
/// The result of an operation. Check it with <c>IsSuccess()</c> or <c>IsFailure()</c>.
/// </summary>
public enum CrystalResult
{
    /// <summary>
    /// The operation has succeeded.
    /// </summary>
    Success,

    /// <summary>
    /// The operation has not started.
    /// </summary>
    NotStarted,

    /// <summary>
    /// The operation has been queued by a method that does not wait, such as <see cref="ISingleFiler.WriteAndForget(long, BytePool.RentedReadOnlyMemory, bool)"/>. This does not mean that it has succeeded.
    /// </summary>
    Started,

    /// <summary>
    /// The object has not been prepared. For a crystal, the data has not been loaded, so there is nothing to save.
    /// </summary>
    NotPrepared,

    /// <summary>
    /// The operation was canceled, or its timeout has expired. A file operation can still be completed in the background.
    /// </summary>
    Aborted,

    /// <summary>
    /// The crystal or the storage point has been deleted.
    /// </summary>
    Deleted, // Checked

    /// <summary>
    /// The file or the data does not exist.
    /// </summary>
    NotFound, // Checked

    /// <summary>
    /// The file is damaged: the hash or the length of the data is wrong.
    /// </summary>
    CorruptedData, // Checked

    /// <summary>
    /// The file does not contain an object of the data type.
    /// </summary>
    DeserializationFailed, // Checked

    /// <summary>
    /// The data cannot be serialized, for example because another thread has changed it at the same time.
    /// </summary>
    SerializationFailed, // Checked

    /// <summary>
    /// A file cannot be read or written, for example because it is locked or the disk is full.
    /// </summary>
    FileOperationError, // Checked

    /// <summary>
    /// The location can only write whole files, as Amazon S3 does.
    /// </summary>
    NoPartialWriteSupport, // Checked

    /// <summary>
    /// The directory or the bucket cannot be used: it is not writable, or the access key is missing or not accepted.
    /// </summary>
    NoAccess, // Checked

    /// <summary>
    /// The data cannot be released, because it is in use. It stays in memory.
    /// </summary>
    DataIsLocked,

    /// <summary>
    /// The data cannot be released, because it has been replaced or released before.
    /// </summary>
    DataIsObsolete,
}
