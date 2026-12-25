// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace CrystalData;

[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
internal abstract partial class CrystalObjectBase
{
    #region Goshujin

    /// <summary>
    /// Maintains the indexed collection of crystal registrations owned by a control instance.
    /// </summary>
    public partial class GoshujinClass
    {
        public ICrystalInternal[] GetCrystals(bool includeUnmanaged)
        {
            using (this.LockObject.EnterScope())
            {
                var count = this.ListChain.Count;
                if (!includeUnmanaged)
                {
                    foreach (var crystal in this.ListChain)
                    {
                        if (crystal.IsUnmanaged)
                        {
                            count--;
                        }
                    }
                }

                if (count == 0)
                {
                    return [];
                }

                var result = new ICrystalInternal[count];
                var index = 0;
                foreach (var crystal in this.ListChain)
                {
                    if (includeUnmanaged || !crystal.IsUnmanaged)
                    {
                        result[index++] = (ICrystalInternal)crystal;
                    }
                }

                return result;
            }
        }
    }

    #endregion

    /// <summary>
    /// Gets or sets a value indicating whether this crystal is registered by type with its control.
    /// </summary>
    public bool IsRegistered { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this crystal object is unmanaged.<br/>
    /// Unmanaged crystals are excluded from bulk saves and deletion, but are included when loading for recovery.
    /// </summary>
    public bool IsUnmanaged { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the loaded data includes the changes in the journal after an unclean shutdown. Otherwise, the data must not be used or saved.<br/>
    /// <see cref="CrystalResult.Success"/>: the data is up-to-date. <see cref="CrystalResult.NotStarted"/>: the journal has not been applied. Others: the reason why the journal cannot be read.
    /// </summary>
    public CrystalResult ReplayResult
    {
        get => this.replayResult;
        set => this.replayResult = value;
    }

    private volatile CrystalResult replayResult;

    /// <summary>
    /// Gets or sets the function that is called if the latest data has been lost, and cannot be restored completely. It is called before the remaining or new data is used.
    /// </summary>
    public Func<Task>? DataLossHandler { get; set; }

    public Task ReportDataLoss()
        => this.DataLossHandler?.Invoke() ?? Task.CompletedTask;

    /// <summary>
    /// Waits until the first snapshot of a new crystal has been written. The journal cannot be applied without a snapshot.
    /// </summary>
    /// <returns><see langword="true"/> if there is a snapshot; <see langword="false"/> if it could not be written.</returns>
    public abstract Task<bool> WaitForFirstSnapshot();

    /// <summary>
    /// Adds the crystal to the list again if it was removed when it was deleted. Otherwise, new data is not saved by the control.
    /// </summary>
    protected void AddToList()
    {
        if (this.Goshujin is { } goshujin)
        {
            using (goshujin.LockObject.EnterScope())
            {
                if (!this.ListLink.IsLinked)
                {
                    goshujin.ListChain.AddLast(this);
                }
            }
        }
    }

    [Link(Unique = true, Type = ChainType.Unordered, AutoLink = false, GenerateValue = true)]
    public uint Plane { get; set; }

    [Link(Type = ChainType.Ordered, AutoLink = false, GenerateValue = true)]
    public int TimeForDataSaving { get; set; }

    [Link(Primary = true, Name = "List", Type = ChainType.LinkedList)]
    public CrystalObjectBase()
    {
    }
}
