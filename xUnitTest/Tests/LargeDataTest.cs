// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData;
using Tinyhand;
using Tinyhand.IO;
using Xunit;

namespace xUnitTest.CrystalDataTest;

[TinyhandObject]
public partial class LargeArray
{
    [Key(0)]
    public int[] Values { get; set; } = [];
}

[TinyhandObject]
public partial class ManyElementsItem
{
    [Key(0)]
    public int Id { get; set; }

    [Key(1)]
    public int Value { get; set; }
}

[TinyhandObject]
public partial class LargeCollections
{
    [Key(0)]
    public ManyElementsItem[] Items { get; set; } = [];

    [Key(1)]
    public byte[][] Blocks { get; set; } = [];
}

[TinyhandObject]
public partial class DeepNode
{
    [Key(0)]
    public DeepNode? Child { get; set; }
}

[TinyhandObject(Structural = true)]
public partial class LargePointRoot
{
    [Key(0, PropertyName = "Point", PropertyAccessibility = PropertyAccessibility.GetterOnly)]
    private StoragePoint<LargeArray> point = new();
}

/// <summary>
/// Verifies that data which exceeds the default read limits of Tinyhand (<see cref="TinyhandSecurity.TrustedData"/>) is loaded, since it is saved without a limit.
/// </summary>
public class LargeDataTest
{
    private const int MaximumLength = 2_097_152; // TinyhandDeserializationLimits.TrustedData.MaximumCollectionLength

    [Theory]
    [InlineData(SaveFormat.Binary)]
    [InlineData(SaveFormat.Utf8)]
    public async Task LargeCrystalIsLoaded(SaveFormat saveFormat)
    {
        await using var scope = new RecoveryScope { HasStorage = false, SaveFormat = saveFormat, };
        var control = await scope.Start(Register);
        control.GetCrystal<LargeArray>().Data.Values = CreateValues();
        await scope.Stop();
        var snapshots = scope.GetSnapshots(scope.DataDirectory, nameof(LargeArray));

        control = await scope.Start(Register);
        AssertValues(control.GetCrystal<LargeArray>().Data);
        await scope.WaitForFiler();
        Assert.Equal(snapshots, scope.GetSnapshots(scope.DataDirectory, nameof(LargeArray))); // The snapshot has not been deleted.

        static void Register(RecoveryScope.Registration registration)
            => registration.Add<LargeArray>();
    }

    [Fact]
    public async Task LargeStoragePointIsLoaded()
    {
        await using var scope = new RecoveryScope();
        var control = await scope.Start(Register);
        using (var dataScope = await control.GetCrystal<LargePointRoot>().Data.Point.TryLock())
        {
            Assert.True(dataScope.IsValid);
            dataScope.Data.Values = CreateValues();
        }

        await scope.Stop();
        control = await scope.Start(Register);
        AssertValues(await control.GetCrystal<LargePointRoot>().Data.Point.TryGet());

        static void Register(RecoveryScope.Registration registration)
            => registration.Add<LargePointRoot>();
    }

    [Fact]
    public async Task NestedDataIsLoaded()
    {
        const int Depth = 1_000; // TinyhandSecurity.TrustedData.MaximumObjectGraphDepth: 256
        await using var scope = new RecoveryScope { HasStorage = false, SaveFormat = SaveFormat.Binary, };
        var control = await scope.Start(Register);
        var data = control.GetCrystal<DeepNode>().Data;
        for (var i = 0; i < Depth; i++)
        {
            data = data.Child = new();
        }

        await scope.Stop();
        control = await scope.Start(Register);
        var depth = 0;
        for (var x = control.GetCrystal<DeepNode>().Data.Child; x is not null; x = x.Child)
        {
            depth++;
        }

        Assert.Equal(Depth, depth);

        static void Register(RecoveryScope.Registration registration)
            => registration.Add<DeepNode>();
    }

    [Theory]
    [InlineData(1_400_000, 0)] // 1,400,000 + 1,400,000 * 2 elements. The limit is 4,194,304.
    [InlineData(0, 65)] // 65 MiB. The limit is 64 MiB.
    public void TotalSizeIsNotLimited(int items, int blocks)
    {
        var source = new LargeCollections { Items = new ManyElementsItem[items], Blocks = new byte[blocks][], };
        for (var i = 0; i < items; i++)
        {
            source.Items[i] = new() { Id = i, };
        }

        Array.Fill(source.Blocks, new byte[1024 * 1024]);
        var data = SerializeHelper.TryDeserialize<LargeCollections>(TinyhandSerializer.SerializeObject(source), SaveFormat.Binary, true, default).Data;
        Assert.NotNull(data);
        Assert.Equal((items, blocks), (data.Items.Length, data.Blocks.Length));
        Assert.Equal(items - 1, items == 0 ? -1 : data.Items[^1].Id);
    }

    [Fact]
    public void StorageMapWithManyPointsIsLoaded()
    {// Each storage point has 16 elements, so 262,144 points exceed the limit of 4,194,304 elements.
        const int Count = 263_000;
        var writer = TinyhandWriter.CreateFromBytePool();
        writer.WriteArrayHeader(2); // StorageMap
        writer.WriteArrayHeader(2); // StorageObject.GoshujinClass
        writer.WriteMapHeader(1);
        writer.Write("PointIdChain");
        writer.WriteArrayHeader(Count);
        for (var i = 0; i < Count; i++)
        {
            writer.Write(i);
        }

        writer.WriteArrayHeader(Count);
        for (var i = 1; i <= Count; i++)
        {
            writer.WriteArrayHeader(5); // StorageObject: the point identifier, the type identifier, and the storage identifiers of three versions
            writer.Write(i);
            writer.Write(0x1234_5678u);
            for (var j = 0; j < 3; j++)
            {
                writer.WriteArrayHeader(3);
                writer.Write(j == 0 ? i : 0);
                writer.Write(j == 0 ? i : 0);
                writer.Write(j == 0 ? i : 0);
            }
        }

        writer.Write(0); // The unsaved position
        var bytes = writer.FlushAndGetArray();
        writer.Dispose();

        var map = SerializeHelper.TryDeserialize<StorageMap>(bytes, SaveFormat.Binary, true, default).Data;
        Assert.NotNull(map);
        Assert.Equal(bytes, TinyhandSerializer.SerializeObject(map));
    }

    private static int[] CreateValues()
    {
        var values = new int[MaximumLength + 1];
        values[^1] = 7;
        return values;
    }

    private static void AssertValues(LargeArray? data)
    {
        Assert.NotNull(data);
        Assert.Equal(MaximumLength + 1, data.Values.Length);
        Assert.Equal(7, data.Values[^1]);
    }
}
