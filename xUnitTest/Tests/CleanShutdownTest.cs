// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using CrystalData;
using CrystalData.Filer;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

/// <summary>
/// Verifies that <see cref="CrystalControl.StoreAndRip(CancellationToken)"/> marks the shutdown as clean only if no change exists only in the journal.
/// </summary>
public class CleanShutdownTest
{
    [Fact]
    public async Task ChangesOfUnmanagedCrystalAreNotLost()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        for (var i = 0; i < 4; i++)
        {
            var control = await scope.Start(x => x.Add<RecoveryData2>());
            var crystal = control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("unmanaged"), true);
            Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
            Assert.Equal(i == 0 ? 0 : 1, crystal.Data.First);
            if (i == 0)
            {// StoreAndRip() does not save this crystal, so the change is only recorded in the journal.
                crystal.Data.First = 1;
            }
            else if (i == 2)
            {
                Assert.Equal(CrystalResult.Success, await crystal.StoreData(StoreMode.StoreOnly, TestContext.Current.CancellationToken));
            }

            await scope.Stop(i >= 2); // The restored change has not been saved in the second session.
        }
    }

    [Fact]
    public async Task ChangesOfCrystalThatCannotBeSavedAreNotLost()
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(x => x.Add<RecoveryData>());
        var crystal = control.GetCrystal<RecoveryData>();
        crystal.Data.First = 1;
        await control.Store(TestContext.Current.CancellationToken);

        // The new location cannot be used, and the application continues with the data in memory.
        var blocker = Path.Combine(scope.RootDirectory, "blocker");
        await File.WriteAllTextAsync(blocker, string.Empty, TestContext.Current.CancellationToken);
        crystal.ConfigureFile(new LocalFileConfiguration(Path.Combine(blocker, "data.tinyhand")));
        Assert.True((await crystal.PrepareAndLoad(false)).IsFailure());
        crystal.Data.Second = 2;
        await scope.Stop(false);

        control = await scope.Start(x => x.Add<RecoveryData>());
        var data = control.GetCrystal<RecoveryData>().Data;
        Assert.Equal((1, 2), (data.First, data.Second));
        await scope.Stop();
    }

    [Theory]
    [InlineData(nameof(RecoveryData))]
    [InlineData(nameof(RecoveryData2))]
    public async Task ChangesAreNotLostIfTheStartIsNotRepeated(string lockedCrystal)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var control = await scope.Start(Register);
        await control.Store(TestContext.Current.CancellationToken);
        control.GetCrystal<RecoveryData>().Data.First = 1;
        control.GetCrystal<RecoveryData2>().Data.Value = 2;
        await scope.Crash();
        using (new FileStream(Assert.Single(scope.GetSnapshots(scope.DataDirectory, lockedCrystal)), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(CrystalResult.FileOperationError, await scope.TryStart(Register));
        }

        // The application only loads this crystal, and exits. The other one may not have been loaded by the start.
        ICrystal crystal = lockedCrystal == nameof(RecoveryData) ? scope.Control.GetCrystal<RecoveryData>() : scope.Control.GetCrystal<RecoveryData2>();
        Assert.Equal(CrystalResult.Success, await crystal.PrepareAndLoad(false));
        await scope.Stop(false);
        control = await scope.Start(Register);
        Assert.Equal((1, 2), (control.GetCrystal<RecoveryData>().Data.First, control.GetCrystal<RecoveryData2>().Data.Value));

        static void Register(RecoveryScope.Registration registration)
        {
            registration.Add<RecoveryData>();
            registration.Add<RecoveryData2>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesOfCrystalThatCannotBeLoadedAreNotLost(bool isLoadedLater)
    {
        await using var scope = new RecoveryScope { HasStorage = false, };
        var crystal = Create(await scope.Start(x => { }));
        crystal.Data.First = 1;
        await scope.Control.Store(TestContext.Current.CancellationToken);
        crystal.Data.First = 2;
        await scope.Crash();

        crystal = Create(await scope.Start(x => { }));
        using (new FileStream(Assert.Single(scope.GetSnapshots(scope.DataDirectory, "dynamic")), FileMode.Open, FileAccess.Read, FileShare.None))
        {// Another program uses the file, so the application continues without this data.
            Assert.Equal(CrystalResult.FileOperationError, await crystal.PrepareAndLoad(false));
            if (!isLoadedLater)
            {
                await scope.Stop(false);
            }
        }

        if (isLoadedLater)
        {// Another object loads and saves the data.
            crystal = Create(scope.Control);
            Assert.Equal(2, crystal.Data.First);
            await scope.Stop();
        }

        crystal = Create(await scope.Start(x => { }));
        Assert.Equal(2, crystal.Data.First);

        ICrystal<RecoveryData> Create(CrystalControl control)
            => control.CreateCrystal<RecoveryData>(scope.GetConfiguration<RecoveryData>("dynamic"));
    }

    [Fact]
    public async Task PointCannotBeLockedIfTheShutdownStartsWhileItIsLoaded()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        control.GetCrystal<RecoveryPoints>().Data.PointA.Set(new() { First = 1, });
        await scope.Stop();

        ReadHookFiler? filer = default;
        scope.Preparing = x => filer = new(x);
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Task? stopTask = default;
        filer!.Reading = () =>
        {
            stopTask = Task.Run(() => scope.Stop());
            Assert.True(SpinWait.SpinUntil(() => control.StorageControl.IsDisposed, TimeSpan.FromSeconds(20)));
        };

        using (var dataScope = await control.GetCrystal<RecoveryPoints>().Data.PointA.TryLock())
        {// StoreAndRip() may already have saved all data in memory, so a change would be lost.
            Assert.Equal(DataScopeResult.Shutdown, dataScope.Result);
            Assert.False(dataScope.IsValid);
        }

        await stopTask!;
        scope.Preparing = default;
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Equal(1, (await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet())!.First);
    }

    /// <summary>
    /// Calls an action before the data of a storage point is read for the first time.
    /// </summary>
    private sealed class ReadHookFiler : LocalFiler
    {
        private int isCalled;

        public ReadHookFiler(CrystalControl control)
            : base(control.Root)
            => typeof(CrystalControl).GetField("localFiler", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, this);

        public Action? Reading { get; set; }

        protected override Task ProcessJobAsync(FilerWork work, CancellationToken cancellationToken)
        {
            if (this.Reading is { } reading && work.Type == FilerWork.WorkType.Read && ControlledFiler.IsStorageFile(work) && Interlocked.Exchange(ref this.isCalled, 1) == 0)
            {
                reading();
            }

            return base.ProcessJobAsync(work, cancellationToken);
        }
    }
}
