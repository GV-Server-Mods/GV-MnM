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

        // The projector this helper works for. Its owner decides which inventories count.
        public IMyTerminalBlock Owner;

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
                MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(aSearchGrid).SearchBlocksOfName(Session.Instance.config.containerTag, myInventoryBlocks, IsValidInventoryBlock);
            else
                MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(aSearchGrid).GetBlocksOfType(myInventoryBlocks, IsValidInventoryBlock);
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

            CollectInventoryBlocks(aSearchGrid);

            foreach (var block in myInventoryBlocks)
            {
                if (!block.HasInventory)
                    continue;

                IMyInventory inventory = block.GetInventory(block.InventoryCount - 1);

                if (inventory == null)
                    continue;

                bool inventoryAddedToList = false;
                myTempItems.Clear();
                inventory.GetItems(myTempItems);
                foreach (var item in myTempItems)
                {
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

                    if (someSourceInventories != null && !inventoryAddedToList)
                    {
                        someSourceInventories.Add(inventory);
                        inventoryAddedToList = true;
                    }

                    if (someMissingComponents.Count == 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
