using System;
using System.Linq;
using UnityEngine;

namespace CraftFrom;

// Capture only at the transaction boundary, never for a hover/count query.
// Native Inventory.Load replaces ItemData instances; source and serialized item
// values distinguish choices without rejecting that legitimate recreation.
internal sealed class SourceChoice
{
    private Inventory inventory;
    private Container chest;
    private ZDOID sourceId;
    private string inputName;
    private int amount;
    private byte[] itemState;
    private ItemDrop.ItemData parent;
    private Component extraTarget;

    internal static SourceChoice Capture(Inventory inventory, Container chest, ItemDrop.ItemData item, int amount, string inputName)
    {
        var copy = item.Clone();
        // A freshly loaded owner snapshot may correct the replica's total stock.
        // The plan and payment validate availability; retain only the quantity
        // this transaction chose, so sufficient corrected stock stays usable.
        copy.m_stack = amount;
        copy.m_customData = item.m_customData.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var data = new ZPackage();
        copy.Save(data);
        var extra = MaterialSources.Find(inventory);
        var view = chest ? chest.GetComponent<ZNetView>() : extra?.Target ? extra.Target.GetComponent<ZNetView>() : null;
        return new SourceChoice
        {
            inventory = inventory, chest = chest, amount = amount, inputName = inputName,
            sourceId = view && view.IsValid() ? view.GetZDO().m_uid : ZDOID.None,
            parent = extra?.Parent, extraTarget = extra?.Target,
            itemState = data.GetArray()
        };
    }

    internal bool Matches(SourceChoice other) => other != null &&
        (ReferenceEquals(inventory, other.inventory) || parent != null && ReferenceEquals(parent, other.parent)) &&
        ReferenceEquals(parent, other.parent) && ReferenceEquals(extraTarget, other.extraTarget) &&
        ReferenceEquals(chest, other.chest) && sourceId == other.sourceId &&
        amount == other.amount && inputName == other.inputName && itemState.SequenceEqual(other.itemState);
}
