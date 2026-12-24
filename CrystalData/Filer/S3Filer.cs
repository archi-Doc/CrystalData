// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using Amazon.S3;
using Amazon.S3.Model;
using CrystalData.Results;

#pragma warning disable SA1124 // Do not use regions

namespace CrystalData.Filer;

/// <summary>
/// The filer for one bucket of Amazon S3. Use <see cref="CrystalControl.ResolveFiler(FileConfiguration)"/> to get the shared instance of a bucket.
/// </summary>
/// <remarks>
/// The access key comes from <see cref="IStorageKey"/>, and the region and the endpoint from the settings of the AWS SDK.<br/>
/// Only whole objects can be written. To check the access, an empty object named <c>Write.test</c> is written to each directory.
/// </remarks>
public class S3Filer : FilerBase, IFiler
{// Vault: S3Bucket/BucketName "AccessKeyId=SecretAccessKey"
    private const string WriteTestFile = "Write.test";
    private const int MaxWriteAttempts = 2;

    /// <summary>
    /// Initializes a new instance of the <see cref="S3Filer"/> class without a bucket.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    public S3Filer(ExecutionRoot root)
        : base(root)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="S3Filer"/> class. It is called by <see cref="CrystalControl"/>.
    /// </summary>
    /// <param name="root">The root of the background tasks.</param>
    /// <param name="bucket">The name of the bucket.</param>
    public S3Filer(ExecutionRoot root, string bucket)
        : this(root)
    {
        this.bucket = bucket;
    }

    /*public static AddStorageResult Check(GroupStorage storageGroup, string bucket, string path)
    {
        if (!storageGroup.CrystalControl.StorageKey.TryGetKey(bucket, out var accessKeyPair))
        {
            return AddStorageResult.NoStorageKey;
        }

        return AddStorageResult.Success;
    }*/

    /// <inheritdoc/>
    public override string ToString()
        => $"S3Filer Bucket: {this.bucket}";

    #region FieldAndProperty

    private ILogger? logger;
    private string bucket = string.Empty;
    private AmazonS3Client? client;
    private ConcurrentDictionary<string, bool> checkedPath = new();

    #endregion

    async Task<CrystalResult> IFiler.PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
    {
        var directoryPath = string.Empty;
        this.CrystalControl = param.CrystalControl;
        if (this.CrystalControl.Options.EnableFilerLogger)
        {
            this.logger ??= this.CrystalControl.LogUnit.RootLogService.GetLogger<S3Filer>();
        }

        if (!this.CrystalControl.StorageKey.TryGetKey(this.bucket, out var accessKeyPair))
        {// No access key
            this.logger?.GetWriter(LogLevel.Fatal)?.Write(CrystalDataHashed.S3Filer.NoAccessKey, this.bucket);
            return CrystalResult.NoAccess;
        }

        if (this.client == null)
        {
            try
            {
                this.client = new AmazonS3Client(accessKeyPair.AccessKeyId, accessKeyPair.SecretAccessKey);
            }
            catch
            {
                goto NoAccess;
            }
        }

        // Write test.
        directoryPath = configuration is FileConfiguration ? StorageHelper.PathToDirectoryAndFile(configuration.Path).Directory : configuration.Path;
        if (!this.checkedPath.ContainsKey(directoryPath))
        {// Only successful checks are cached, so a failed check is retried.
            try
            {
                var path = StorageHelper.CombineWithSlash(directoryPath, WriteTestFile);
                using (var ms = new MemoryStream())
                {
                    var request = new Amazon.S3.Model.PutObjectRequest() { BucketName = this.bucket, Key = path, InputStream = ms, };
                    var response = await this.client.PutObjectAsync(request).ConfigureAwait(false);
                    if (response.HttpStatusCode != System.Net.HttpStatusCode.OK)
                    {
                        goto NoAccess;
                    }
                }
            }
            catch
            {
                goto NoAccess;
            }

            this.checkedPath.TryAdd(directoryPath, true);
        }

        return CrystalResult.Success;

NoAccess:
        this.logger?.GetWriter(LogLevel.Fatal)?.Write(CrystalDataHashed.S3Filer.FailedToAccess, this.bucket, directoryPath);
        return CrystalResult.NoAccess;
    }

    /// <inheritdoc/>
    protected override async Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
    {
        if (this.client is not { } client)
        {
            work.Result = CrystalResult.NotPrepared;
            return;
        }

        var tryCount = 0;
        work.Result = CrystalResult.Started;
        var filePath = work.Path;
        if (work.Type == FilerWork.WorkType.Write)
        {// Write
            try
            {
TryWrite:
                tryCount++;
                if (tryCount > MaxWriteAttempts)
                {
                    work.Result = CrystalResult.FileOperationError;
                    return;
                }

                try
                {
                    using (var ms = new ReadOnlyMemoryStream(work.WriteData.Memory))
                    {
                        var request = new Amazon.S3.Model.PutObjectRequest() { BucketName = this.bucket, Key = filePath, InputStream = ms, };
                        var response = await client.PutObjectAsync(request, this.CancellationToken).ConfigureAwait(false);
                        if (response.HttpStatusCode == System.Net.HttpStatusCode.OK)
                        {
                            this.logger?.GetWriter(LogLevel.Debug)?.Write($"Written {filePath}, {work.WriteData.Memory.Length}");
                            work.Result = CrystalResult.Success;
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    work.Result = CrystalResult.Aborted;
                    return;
                }
                catch
                {
                }

                // Retry
                this.logger?.GetWriter(LogLevel.Warning)?.Write($"Retry {filePath}");
                goto TryWrite;
            }
            finally
            {
                work.ReturnWriteData();
            }
        }
        else if (work.Type == FilerWork.WorkType.Read)
        {// Read
            if (work.Length == 0)
            {
                work.ReadData = BytePool.RentedMemory.Empty;
                work.Result = CrystalResult.Success;
                return;
            }

            try
            {
                var request = new Amazon.S3.Model.GetObjectRequest() { BucketName = this.bucket, Key = filePath, };
                if (work.Length > 0)
                {
                    request.ByteRange = new(work.Offset, checked(work.Offset + work.Length - 1));
                }

                using var response = await client.GetObjectAsync(request, this.CancellationToken).ConfigureAwait(false);
                if (response.HttpStatusCode == System.Net.HttpStatusCode.OK ||
                    response.HttpStatusCode == System.Net.HttpStatusCode.PartialContent)
                {
                    long? contentLength = response.ContentLength;
                    if (contentLength is null or < 0 or > int.MaxValue ||
                        (work.Length > 0 && contentLength != work.Length))
                    {
                        work.Result = CrystalResult.FileOperationError;
                        return;
                    }

                    var memoryOwner = BytePool.Default.Rent((int)contentLength.Value).AsMemory(0, (int)contentLength.Value);
                    try
                    {
                        await response.ResponseStream.ReadExactlyAsync(memoryOwner.Memory, cancellationToken).ConfigureAwait(false);
                        work.Result = CrystalResult.Success;
                        work.ReadData = memoryOwner;
                        memoryOwner = default;
                        this.logger?.GetWriter(LogLevel.Debug)?.Write($"Read {filePath}, {work.ReadData.Memory.Length}");
                        return;
                    }
                    finally
                    {
                        memoryOwner.Return();
                    }
                }
            }
            catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchKey" ||
                (ex.StatusCode == System.Net.HttpStatusCode.NotFound && ex.ErrorCode != "NoSuchBucket"))
            {
                work.Result = CrystalResult.NotFound;
                return;
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
                return;
            }
            catch
            {
            }

            work.Result = CrystalResult.FileOperationError;
            this.logger?.GetWriter(LogLevel.Error)?.Write($"Read exception {filePath}");
        }
        else if (work.Type == FilerWork.WorkType.Delete)
        {// Delete
            try
            {
                var request = new Amazon.S3.Model.DeleteObjectRequest() { BucketName = this.bucket, Key = filePath, };
                var response = await client.DeleteObjectAsync(request, this.CancellationToken).ConfigureAwait(false);
                if (IsSuccessStatusCode(response.HttpStatusCode))
                {// DeleteObject returns 204 No Content.
                    work.Result = CrystalResult.Success;
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
                return;
            }
            catch
            {
            }

            work.Result = CrystalResult.FileOperationError;
        }
        else if (work.Type == FilerWork.WorkType.DeleteEmptyDirectory)
        {// Delete empty directory
            work.Result = CrystalResult.Success;
        }
        else if (work.Type == FilerWork.WorkType.DeleteDirectory)
        {// Delete directory recursively
            if (!filePath.EndsWith(StorageHelper.Slash))
            {
                filePath += StorageHelper.Slash;
            }

            try
            {
                while (true)
                {
                    var listRequest = new ListObjectsV2Request() { BucketName = this.bucket, Prefix = filePath, };
                    var listResponse = await client.ListObjectsV2Async(listRequest, this.CancellationToken).ConfigureAwait(false);
                    if (listResponse.HttpStatusCode != System.Net.HttpStatusCode.OK)
                    {
                        work.Result = CrystalResult.FileOperationError;
                        return;
                    }

                    if (listResponse.S3Objects is not { Count: > 0 } objects)
                    {// No file left (collections are null by default in AWS SDK v4)
                        work.Result = CrystalResult.Success;
                        return;
                    }

                    var deleteRequest = new DeleteObjectsRequest() { BucketName = this.bucket, };
                    foreach (var x in objects)
                    {
                        deleteRequest.AddKey(x.Key);
                    }

                    var deleteResponse = await client.DeleteObjectsAsync(deleteRequest, this.CancellationToken).ConfigureAwait(false);
                    if (deleteResponse.HttpStatusCode != System.Net.HttpStatusCode.OK ||
                        deleteResponse.DeleteErrors is { Count: > 0 })
                    {
                        work.Result = CrystalResult.FileOperationError;
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
            }
        }
        else if (work.Type == FilerWork.WorkType.List)
        {// List
            var list = new List<PathInformation>();
            /*if (!filePath.EndsWith(PathHelper.Slash) && !string.IsNullOrEmpty(filePath))
            {
                filePath += PathHelper.Slash;
            }*/

            try
            {
                string? continuationToken = null;
RepeatList:
                var request = new Amazon.S3.Model.ListObjectsV2Request() { BucketName = this.bucket, Prefix = filePath, Delimiter = StorageHelper.SlashString, ContinuationToken = continuationToken, };

                var response = await client.ListObjectsV2Async(request, this.CancellationToken).ConfigureAwait(false);
                if (response.S3Objects is { } objects)
                {// Collections are null by default in AWS SDK v4.
                    foreach (var x in objects)
                    {
                        list.Add(new(x.Key, x.Size ?? 0, x.LastModified?.ToUniversalTime() ?? default));
                    }
                }

                if (response.CommonPrefixes is { } prefixes)
                {
                    foreach (var x in prefixes)
                    {
                        list.Add(new(x));
                    }
                }

                if (response.IsTruncated == true)
                {
                    continuationToken = response.NextContinuationToken;
                    goto RepeatList;
                }

                work.Result = CrystalResult.Success;
            }
            catch (OperationCanceledException)
            {
                work.Result = CrystalResult.Aborted;
            }
            catch
            {
                work.Result = CrystalResult.FileOperationError;
                this.logger?.GetWriter(LogLevel.Error)?.Write($"List exception {filePath}");
            }

            work.OutputObject = list;
        }
    }

    bool IFiler.SupportsPartialWrite => false;

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.client?.Dispose();
            this.client = null;
        }

        base.Dispose(disposing);
    }

    private static bool IsSuccessStatusCode(System.Net.HttpStatusCode statusCode)
        => (int)statusCode is >= 200 and < 300;
}
