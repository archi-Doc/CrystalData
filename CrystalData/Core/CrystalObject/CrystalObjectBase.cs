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

    [Link(Unique = true, Type = ChainType.Unordered, AutoLink = false, GenerateValue = true)]
    public uint Plane { get; set; }

    [Link(Type = ChainType.Ordered, AutoLink = false, GenerateValue = true)]
    public int TimeForDataSaving { get; set; }

    [Link(Primary = true, Name = "List", Type = ChainType.LinkedList)]
    public CrystalObjectBase()
    {
    }
}
