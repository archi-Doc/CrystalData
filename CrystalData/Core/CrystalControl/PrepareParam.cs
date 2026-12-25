// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using CrystalData.UserInterface;

namespace CrystalData;

/// <summary>
/// Contains the context of a preparation. CrystalData creates it and passes it to filers, journals, and storages.
/// </summary>
public readonly struct PrepareParam
{
    internal static PrepareParam NoQuery<TData>(CrystalControl crystalControl)
        => new(crystalControl, typeof(TData), false);

    internal static PrepareParam New<TData>(CrystalControl crystalControl, bool useQuery)
        => new(crystalControl, typeof(TData), useQuery);

    private PrepareParam(CrystalControl crystalControl, Type dataType, bool useQuery)
    {
        this.CrystalControl = crystalControl;
        this.DataType = dataType;
        this.UseQuery = useQuery;
    }

    /*public void RegisterConfiguration(PathConfiguration configuration, out bool newlyRegistered)
    {
        this.CrystalControl.CrystalCheck.RegisterDataAndConfiguration(
            new(this.DataTypeName, configuration),
            out newlyRegistered);
    }*/

    /// <summary>
    /// The control that prepares the object.
    /// </summary>
    public readonly CrystalControl CrystalControl;

    /// <summary>
    /// Indicates whether the registered <see cref="ICrystalDataQuery"/> is used.
    /// </summary>
    public readonly bool UseQuery;

    /// <summary>
    /// The data type for which the object is prepared. It is named in the log if a directory or a bucket cannot be used.
    /// </summary>
    public readonly Type DataType;

    /// <summary>
    /// Gets the registered query if <see cref="UseQuery"/> is <see langword="true"/>; otherwise, a query that always continues without waiting.
    /// </summary>
    public ICrystalDataQuery Query
        => this.UseQuery ? this.CrystalControl.Query : this.CrystalControl.QueryContinue;

    /// <summary>
    /// Gets the full name of <see cref="DataType"/>.
    /// </summary>
    public string DataTypeName
        => this.DataType.FullName ?? string.Empty;
}

/*public class PrepareParam
{
    internal static PrepareParam NoQuery<TData>(CrystalControl crystalControl)
        => new(crystalControl, typeof(TData), false);

    internal static PrepareParam New<TData>(CrystalControl crystalControl, bool useQuery)
        => new(crystalControl, typeof(TData), useQuery);

    private PrepareParam(CrystalControl crystalControl, Type dataType, bool useQuery)
    {
        this.CrystalControl = crystalControl;
        this.DataType = dataType;
        this.DataTypeName = this.DataType.FullName ?? string.Empty;
        this.UseQuery = useQuery;
    }

    public void RegisterConfiguration(PathConfiguration configuration, out bool newlyRegistered)
    {
        this.CrystalControl.CrystalCheck.RegisterDataAndConfiguration(
            new(this.DataTypeName, configuration),
            out newlyRegistered);
    }

    public CrystalControl CrystalControl { get; }

    public bool UseQuery { get; }

    public ICrystalDataQuery Query
        => this.UseQuery ? this.CrystalControl.Query : this.CrystalControl.QueryContinue;

    public Type DataType { get; }

    public string DataTypeName { get; }
}*/
