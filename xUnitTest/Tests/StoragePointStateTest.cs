// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Collections;
using CrystalData;
using Tinyhand;
using ValueLink;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject(Structural = true)]
public partial class OptionalPointRoot
{
    [Key(0)]
    public partial StoragePoint<RecoveryData>? Point { get; set; }
}

/// <summary>
/// Verifies storage points in less common states: missing, deleted, with data of another type, or in a storage that is used before its crystal.
/// </summary>
public class StoragePointStateTest
{
    [Theory]
    [InlineData(SaveFormat.Utf8)]
    [InlineData(SaveFormat.Binary)]
    public async Task PointCanBeNull(SaveFormat format)
    {
        await using var scope = new RecoveryScope { SaveFormat = format, };
        var control = await scope.Start(x => x.Add<OptionalPointRoot>());
        Assert.Null(control.GetCrystal<OptionalPointRoot>().Data.Point);
        await scope.Stop();
        control = await scope.Start(x => x.Add<OptionalPointRoot>());
        var data = control.GetCrystal<OptionalPointRoot>().Data;
        Assert.Null(data.Point);

        // The assignment is only in the journal.
        data.Point = new();
        await Change(data.Point, 1);
        await scope.Crash();
        control = await scope.Start(x => x.Add<OptionalPointRoot>());
        data = control.GetCrystal<OptionalPointRoot>().Data;
        Assert.Equal(1, (await data.Point!.TryGet())?.First);
        await control.Store(TestContext.Current.CancellationToken);
        Assert.Single(scope.GetStorageFiles());

        await data.Point.DeleteData();
        data.Point = null;
        await scope.Crash();
        control = await scope.Start(x => x.Add<OptionalPointRoot>());
        Assert.Null(control.GetCrystal<OptionalPointRoot>().Data.Point);
        await control.Store(TestContext.Current.CancellationToken);
        await scope.WaitForFiler();
        Assert.Empty(scope.GetStorageFiles());
    }

    [Fact]
    public async Task ChangesOfADeletedPointAreNotRecorded()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        var point = control.GetCrystal<RecoveryPoints>().Data.PointA;
        await Change(point, 1);
        await control.Store(TestContext.Current.CancellationToken);
        var data = (await point.TryGet())!;
        await point.DeleteData();
        var position = control.Journal!.GetCurrentPosition();
        data.First = 2; // The application still has a reference.
        Assert.Equal(position, control.Journal.GetCurrentPosition());
        await scope.Crash();
        control = await scope.Start(x => x.Add<RecoveryPoints>());
        Assert.Null(await control.GetCrystal<RecoveryPoints>().Data.PointA.TryGet());
    }

    [Fact]
    public async Task DataOfAnotherTypeIsNotDeleted()
    {// The type of the point has been changed by mistake.
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => Register<string>(x));
        control.GetCrystal<MigrationParent<string>>().Data.Point.Set("text");
        await scope.Stop();
        var file = Assert.Single(scope.GetStorageFiles());

        control = await scope.Start(x => Register<RecoveryData>(x));
        Assert.Null(await control.GetCrystal<MigrationParent<RecoveryData>>().Data.Point.TryGet());
        Assert.Equal(DataScopeResult.NotFound, (await control.GetCrystal<MigrationParent<RecoveryData>>().Data.Point.TryLock(AcquisitionMode.GetOnly)).Result);
        await scope.Stop();
        Assert.Equal(file, Assert.Single(scope.GetStorageFiles()));

        control = await scope.Start(x => Register<string>(x));
        Assert.Equal("text", await control.GetCrystal<MigrationParent<string>>().Data.Point.TryGet());

        void Register<TData>(RecoveryScope.Registration registration)
            where TData : class
            => registration.Context.AddCrystal<MigrationParent<TData>>(scope.GetConfiguration<RecoveryPoints>("Parent"));
    }

    [Fact]
    public async Task FileStoredBeforeTheCrystalIsLoadedIsKept()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(x => x.Add<RecoveryPoints>());
        await Change(control.GetCrystal<RecoveryPoints>().Data.PointA, 1);
        await control.Store(TestContext.Current.CancellationToken);
        await Change(control.GetCrystal<RecoveryPoints>().Data.PointA, 2);
        await scope.Crash();

        // The storage is prepared by the first access, before the journal is applied to its metadata.
        control = await scope.Start(_ => { });
        var crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        ulong fileId = 0;
        byte[] content = [1, 2, 3,];
        Assert.Equal(CrystalResult.Success, await crystal.Storage.PutAsync(ref fileId, BytePool.RentedReadOnlyMemory.CreateFrom(content)));
        Assert.Equal(CrystalState.Initial, crystal.State);
        Assert.Equal(2, (await crystal.Data.PointA.TryGet())?.First);
        await AssertContent();
        await scope.Crash();

        control = await scope.Start(_ => { });
        crystal = control.CreateCrystal<RecoveryPoints>(scope.GetConfiguration<RecoveryPoints>());
        Assert.Equal(2, (await crystal.Data.PointA.TryGet())?.First);
        await AssertContent();

        async Task AssertContent()
        {
            var result = await crystal.Storage.GetAsync(ref fileId);
            Assert.True(result.IsSuccess);
            Assert.Equal(content, result.Data.Span.ToArray());
            result.Return();
        }
    }

    private static async Task Change(StoragePoint<RecoveryData> point, int value)
    {
        using var dataScope = await point.TryLock();
        Assert.True(dataScope.IsValid);
        dataScope.Data.First = value;
    }
}
