// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using Arc.Collections;
using CrystalData;
using CrystalData.Filer;
using CrystalData.Supplement;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies the file that marks a clean shutdown after a shutdown has failed.
/// </summary>
public class ShutdownMarkerTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkerWrittenAfterItsTimeoutHasNoEffect(bool isRepeated)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        SlowMarkerFiler? filer = null;
        scope.Preparing = control => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(control, filer = new(control.ResolveFiler(new LocalDirectoryConfiguration()).RawFiler));
        var control = await scope.Start(x => x.Add<RecoveryData>());
        control.GetCrystal<RecoveryData>().Data.First = 1;
        filer!.IsSlow = true;
        await Assert.ThrowsAsync<IOException>(() => control.StoreAndRip(TestContext.Current.CancellationToken));

        // The application continues, and changes the data.
        filer.IsSlow = false;
        control.GetCrystal<RecoveryData>().Data.First = 2;
        if (isRepeated)
        {
            await scope.Stop(); // This time, the marker is kept.
        }
        else
        {// The change exists only in the journal.
            await scope.Crash();
            Assert.False(File.Exists(Path.Combine(scope.RootDirectory, CrystalSupplement.DefaultSupplementFileName + CrystalSupplement.RipSuffix)));
        }

        scope.Preparing = null;
        control = await scope.Start(x => x.Add<RecoveryData>());
        Assert.Equal(2, control.GetCrystal<RecoveryData>().Data.First);
    }

    /// <summary>
    /// Reports that the write of the marker has timed out. As with a real timeout, the operation is still executed.
    /// </summary>
    private sealed class SlowMarkerFiler(IFiler filer) : IFiler
    {
        public bool IsSlow { get; set; }

        public bool SupportsPartialWrite => filer.SupportsPartialWrite;

        public Task<CrystalResult> PrepareAndCheck(PrepareParam param, PathConfiguration configuration)
            => filer.PrepareAndCheck(param, configuration);

        public Task FlushAsync(bool terminate)
            => filer.FlushAsync(terminate);

        public Task<CrystalMemoryOwnerResult> ReadAsync(string path, long offset, int length, TimeSpan timeout)
            => filer.ReadAsync(path, offset, length, timeout);

        public CrystalResult WriteAndForget(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, bool truncate = true)
            => filer.WriteAndForget(path, offset, dataToBeShared, truncate);

        public Task<CrystalResult> WriteAsync(string path, long offset, BytePool.RentedReadOnlyMemory dataToBeShared, TimeSpan timeout, bool truncate = true)
        {
            if (!this.IsSlow || !path.EndsWith(CrystalSupplement.RipSuffix, StringComparison.Ordinal))
            {
                return filer.WriteAsync(path, offset, dataToBeShared, timeout, truncate);
            }

            filer.WriteAndForget(path, offset, dataToBeShared, truncate);
            return Task.FromResult(CrystalResult.Aborted);
        }

        public CrystalResult DeleteAndForget(string path)
            => filer.DeleteAndForget(path);

        public Task<CrystalResult> DeleteAsync(string path, TimeSpan timeout)
            => filer.DeleteAsync(path, timeout);

        public Task<CrystalResult> DeleteDirectoryAsync(string path, bool recursive, TimeSpan timeout)
            => filer.DeleteDirectoryAsync(path, recursive, timeout);

        public Task<List<PathInformation>> ListAsync(string path, TimeSpan timeout)
            => filer.ListAsync(path, timeout);

        public Task<(CrystalResult Result, List<PathInformation> List)> TryListAsync(string path, TimeSpan timeout)
            => filer.TryListAsync(path, timeout);
    }
}
