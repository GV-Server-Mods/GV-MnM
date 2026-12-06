using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using Sandbox.Definitions;
using VRageMath;
using Sandbox.Game.EntityComponents;
using VRage.Utils;
using SpaceEngineers.Game.ModAPI;


namespace AutoRepair
{

    public class InventoryHelper
    {
        List<IMyTerminalBlock> myInventoryBlocks = new List<IMyTerminalBlock>();
        List<VRage.Game.ModAPI.Ingame.MyInventoryItem> myTempItems = new List<VRage.Game.ModAPI.Ingame.MyInventoryItem>();
        private readonly Func<IMyTerminalBlock, bool> myIsValidInventoryBlock;

        // The projector this helper works for. Its owner decides which inventories count.
        public IMyTerminalBlock Owner;

        // The component counts of each usable inventory, read again only when its volume, mass or item count changed, or
        // once a minute in case items were swapped for others of the same volume and mass. The inventory list is collected
        // once per tick, so a search through a long queue reads each container's contents at most once.
        private class CachedInventory
        {
            public IMyInventory Inventory;
            public MyFixedPoint Volume;
            public MyFixedPoint Mass;
            public int ItemCount = -1;
            public int ReadFrame;
            public Dictionary<string, int> Components = new Dictionary<string, int>();
        }
        private List<CachedInventory> mySnapshot = new List<CachedInventory>();
        private Dictionary<IMyInventory, CachedInventory> myCache = new Dictionary<IMyInventory, CachedInventory>();
        private int mySnapshotFrame = -1;
        private IMyCubeGrid mySnapshotGrid;
        private const int FullRereadFrames = 3600;

        public InventoryHelper()
        {
            myIsValidInventoryBlock = IsValidInventoryBlock;
        }

        private void TakeSnapshot(IMyCubeGrid aSearchGrid)
        {
            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            if (frame == mySnapshotFrame && aSearchGrid == mySnapshotGrid)
                return;

            mySnapshotFrame = frame;
            mySnapshotGrid = aSearchGrid;
            CollectInventoryBlocks(aSearchGrid);

            mySnapshot.Clear();
            foreach (var block in myInventoryBlocks)
            {
                IMyInventory inventory = block.GetInventory(block.InventoryCount - 1);
                if (inventory == null)
                    continue;

                CachedInventory cached;
                if (!myCache.TryGetValue(inventory, out cached))
                {
                    cached = new CachedInventory() { Inventory = inventory };
                    myCache[inventory] = cached;
                }
                mySnapshot.Add(cached);
            }
            myInventoryBlocks.Clear();

            // Forget inventories of blocks no longer on the grid.
            if (myCache.Count > mySnapshot.Count + 64)
            {
                myCache.Clear();
                foreach (var cached in mySnapshot)
                    myCache[cached.Inventory] = cached;
            }
        }

        private Dictionary<string, int> ComponentsIn(CachedInventory cached)
        {
            IMyInventory inventory = cached.Inventory;
            MyFixedPoint volume = inventory.CurrentVolume;
            MyFixedPoint mass = inventory.CurrentMass;
            int itemCount = inventory.ItemCount;
            int frame = MyAPIGateway.Session.GameplayFrameCounter;

            if (volume == cached.Volume && mass == cached.Mass && itemCount == cached.ItemCount && frame - cached.ReadFrame < FullRereadFrames)
                return cached.Components;

            cached.Volume = volume;
            cached.Mass = mass;
            cached.ItemCount = itemCount;
            cached.ReadFrame = frame;
            cached.Components.Clear();

            myTempItems.Clear();
            inventory.GetItems(myTempItems);
            foreach (var item in myTempItems)
            {
                // Components only: an ore or ingot with a component's subtype name is not that component.
                if (item.Type.TypeId != ComponentTypeId)
                    continue;

                int amount = item.Amount.ToIntSafe();
                int had;
                cached.Components.TryGetValue(item.Type.SubtypeId, out had);
                cached.Components[item.Type.SubtypeId] = had + amount;
            }
            myTempItems.Clear();
            return cached.Components;
        }

        private bool IsValidInventoryBlock(IMyTerminalBlock block)
        {
            if (!block.HasInventory)
                return false;

            // Same rule as vanilla conveyors: never pull from blocks owned by an enemy (for example across a connector).
            if (Owner != null && block.GetUserRelationToOwner(Owner.OwnerId) == MyRelationsBetweenPlayerAndBlock.Enemies)
                return false;

            if (block is IMyRefinery ||
                block is IMyGasGenerator ||
                block is IMyGasTank ||
                block is IMyPowerProducer ||
                block is IMyShipDrill)
                return false;

            return true;
        }

        private void CollectInventoryBlocks(IMyCubeGrid aSearchGrid)
        {
            myInventoryBlocks.Clear();

            if (!string.IsNullOrEmpty(Session.Instance.config.containerTag))
                MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(aSearchGrid).SearchBlocksOfName(Session.Instance.config.containerTag, myInventoryBlocks, myIsValidInventoryBlock);
            else
                MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(aSearchGrid).GetBlocksOfType(myInventoryBlocks, myIsValidInventoryBlock);
        }

        // True when the grid has at least one container the MnM may use (tagged, if the config sets a tag).
        public bool HasContainers(IMyCubeGrid aSearchGrid)
        {
            CollectInventoryBlocks(aSearchGrid);
            return myInventoryBlocks.Count > 0;
        }

        public void GetGridInventoryItems(IMyCubeGrid aSearchGrid, Dictionary<string, MyFixedPoint> someItems)
        {
            CollectInventoryBlocks(aSearchGrid);

            someItems.Clear();

            foreach (var block in myInventoryBlocks)
            {
                IMyInventory inventory = block.GetInventory(block.InventoryCount - 1);
                if (inventory == null)
                    continue;

                myTempItems.Clear();

                inventory.GetItems(myTempItems);
                foreach (var item in myTempItems)
                {
                    MyDefinitionId def = item.Type;

                    MyFixedPoint amount;
                    if (!someItems.TryGetValue(def.SubtypeName, out amount))
                        someItems.Add(def.SubtypeName, item.Amount);
                    else
                        someItems[def.SubtypeName] += item.Amount;
                }
            }
        }

        private const string ComponentTypeId = "MyObjectBuilder_Component";

        // An inventory found earlier can belong to a block destroyed or removed since.
        public static bool IsUsable(IMyInventory inventory)
        {
            return inventory != null && inventory.Owner != null && !inventory.Owner.Closed && !inventory.Owner.MarkedForClose;
        }

        public bool HasItem(List<IMyInventory> someInventories, MyDefinitionId id)
        {
            foreach (var inventory in someInventories)
            {
                if (IsUsable(inventory) && inventory.GetItemAmount(id) >= 1)
                    return true;
            }
            return false;
        }

        public bool TakeOne(List<IMyInventory> someInventories, MyDefinitionId id)
        {
            foreach (var inventory in someInventories)
            {
                if (!IsUsable(inventory) || inventory.GetItemAmount(id) < 1)
                    continue;

                inventory.RemoveItemsOfType(1, id);
                return true;
            }
            return false;
        }

        public bool DoInventoriesContainMissingComponents(Dictionary<string, int> someMissingComponents, List<IMyInventory> someSourceInventories)
        {
            // Creative builds and repairs without components.
            if (someMissingComponents.Count == 0 || MyAPIGateway.Session.CreativeMode) {
                return true;
            }
            foreach (var inventory in someSourceInventories)
            {
                if (!IsUsable(inventory))
                    continue;

                // GetItems appends, so clear first or earlier inventories' items get counted again.
                myTempItems.Clear();
                inventory.GetItems(myTempItems);
                foreach (var item in myTempItems)
                {
                    // Components only: an ore or ingot with a component's subtype name is not that component.
                    if (item.Type.TypeId != ComponentTypeId)
                        continue;

                    MyDefinitionId def = item.Type;

                    int needed;
                    if (!someMissingComponents.TryGetValue(def.SubtypeName, out needed))
                        continue;

                    var amt = item.Amount.ToIntSafe();
                    if (amt == 0)
                        continue;
                    else if (amt >= needed)
                        someMissingComponents.Remove(def.SubtypeName);
                    else
                        someMissingComponents[def.SubtypeName] = needed - amt;

                    if (someMissingComponents.Count == 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public bool GetInventoriesContainingMissingComponents(IMyCubeGrid aSearchGrid, Dictionary<string, int> someMissingComponents, List<IMyInventory> someSourceInventories)
        {
            // Every caller wants the inventories for this one search, not a list carried over from earlier candidates.
            if (someSourceInventories != null)
                someSourceInventories.Clear();

            if (someMissingComponents.Count == 0 || MyAPIGateway.Session.CreativeMode)
                return true;

            TakeSnapshot(aSearchGrid);

            foreach (var cached in mySnapshot)
            {
                if (!IsUsable(cached.Inventory))
                    continue;

                Dictionary<string, int> components = ComponentsIn(cached);
                if (components.Count == 0)
                    continue;

                bool inventoryAddedToList = false;
                foreach (var pair in components)
                {
                    int needed;
                    if (pair.Value == 0 || !someMissingComponents.TryGetValue(pair.Key, out needed))
                        continue;

                    if (pair.Value >= needed)
                        someMissingComponents.Remove(pair.Key);
                    else
                        someMissingComponents[pair.Key] = needed - pair.Value;

                    if (someSourceInventories != null && !inventoryAddedToList)
                    {
                        someSourceInventories.Add(cached.Inventory);
                        inventoryAddedToList = true;
                    }

                    if (someMissingComponents.Count == 0)
                        return true;
                }
            }
            return false;
        }
    }
}
