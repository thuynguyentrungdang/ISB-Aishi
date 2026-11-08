using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using HarmonyLib;
#if SPT41
using ItemContext = EFT.InventoryLogic.ItemContext;
using Interactions = EFT.UI.ContextInteractions<EFT.InventoryLogic.EItemInfoButton>;
using Controller = EFT.InventoryLogic.ItemController;
using NotificationManagerClass = EFT.Communications.NotificationManager;

#else
using ItemContext=ItemContextAbstractClass;
using Interactions=ItemInfoInteractionsAbstractClass<EFT.InventoryLogic.EItemInfoButton>;
using Controller=TraderControllerClass;
#endif
namespace AishiKeys
{
    [HarmonyPatch(typeof(ItemUiContext), "GetItemContextInteractions")]
    internal static class AishiTapeConversion
    {
        private static readonly FieldInfo ControllerField = AccessTools.Field(typeof(ItemUiContext), 
#if SPT41
        "_itemController");
#else
            "traderControllerClass");
#endif
        private static bool busy;
        private static readonly Lazy<Func<IEnumerable<Item>>> SelectedItems = new Lazy<Func<IEnumerable<Item>>>(() =>
        {
            var method = Type.GetType("UIFixes.MultiSelectController, Tyfon.UIFixes")?.GetMethod("GetItems", BindingFlags.Public | BindingFlags.Static);
            return method == null ? null : (Func<IEnumerable<Item>>)Delegate.CreateDelegate(typeof(Func<IEnumerable<Item>>), method);
        });
        private static bool selectionWarning;
        internal static bool InStash(Item item)
        {
            if (item == null || (Singleton<GameWorld>.Instantiated && !(Singleton<GameWorld>.Instance is HideoutGameWorld)) || item.Owner == null || item.Owner.Locked)
                return false;
            var stash = ItemUiContext.Instance?.ClientSession?.GetProfileBySide(ESideType.Pmc)?.Inventory?.Stash;
            return TapeStashTraversal.IsLooseInStash(item, stash, ParentOf, IsWeapon);
        }

        private static Item ParentOf(Item item) => item.CurrentAddress?.Container?.ParentItem;
        private static bool IsWeapon(Item item) => item is Weapon;
        internal static bool IsTapeEligible(Item item)
        {
            return !busy && AishiMagazineVariants.IsTape(item) && InStash(item);
        }

        private static void Postfix(ItemContext __0, Interactions __result)
        {
            var item = __0?.Item;
            if (__result == null || !IsTapeEligible(item))
                return;
            var targets = Targets(item);
            __result.method_2("aishi_change_tape", "Change Tape", () => Open(item, targets), null);
        }

        internal static Item[] Targets(Item item)
        {
            if (!IsTapeEligible(item)) return Array.Empty<Item>();
            try
            {
                var selected = SelectedItems.Value?.Invoke()?.ToArray();
                if (selected != null && selected.Any(value => value?.Id == item.Id))
                    return selected.Where(IsTapeEligible).GroupBy(value => value.Id).Select(group => group.First()).ToArray();
            }
            catch (Exception error)
            {
                if (!selectionWarning)
                {
                    selectionWarning = true;
                    AishiKeysPro.AishiKeysMod.Logger.LogWarning("UI Fixes tape selection unavailable: " + error.Message);
                }
            }
            return new[] { item };
        }

        private static void Open(Item item, Item[] targets)
        {
            if (!IsTapeEligible(item) || !AishiMagazineVariants.Families.TryGetValue(item.TemplateId, out var family))
                return;
            targets = targets.Where(IsTapeEligible).ToArray();
            if (targets.Length == 0) return;
            var ui = ItemUiContext.Instance;
            var picker = ui.GetComponent<AishiTapeMenu>() ?? ui.gameObject.AddComponent<AishiTapeMenu>();
            picker.Open(family.Name, family.Variants.Where(v => AishiMagazineVariants.IsColor(v.TagColor) && targets.All(target => AishiMagazineVariants.Families[target.TemplateId].Variants.Any(option => option.TagColor == v.TagColor))).Select(v => new TapeOption { Label = v.Label, Color = v.Color, Selected = targets.All(target => v.TagColor == AishiMagazineVariants.ColorCode(target)), Select = () => Change(targets, v.TagColor) }).ToArray(), null);
        }

        private static async void Change(Item[] items, int color)
        {
            if (busy || !AishiMagazineVariants.IsColor(color))
                return;
            var targets = items.Where(IsTapeEligible).GroupBy(item => item.Id).Select(group => group.First()).ToArray();
            var controller = ControllerField.GetValue(ItemUiContext.Instance) as Controller;
            if (targets.Length == 0 || controller == null)
                return;
            busy = true;
            try
            {
                foreach (var item in targets)
                {
                    if (!ReferenceEquals(controller, ControllerField.GetValue(ItemUiContext.Instance))) break;
                    if (!InStash(item) || !AishiMagazineVariants.IsTape(item) || AishiMagazineVariants.ColorCode(item) == color) continue;
                    var tag = item.GetItemComponent<TagComponent>();
                    if (tag == null) continue;
                    var result = await controller.TryRunNetworkTransaction(tag.Set(tag.Name ?? string.Empty, color, true), null);
                    if (!result.Succeed)
                        throw new InvalidOperationException(result.Error?.ToString() ?? "Inventory transaction rejected");
                }
            }
            catch (Exception error)
            {
                AishiKeysPro.AishiKeysMod.Logger.LogError("Tape color: " + error);
                NotificationManagerClass.DisplayWarningNotification("aishi_tape_change_failed".Localized());
            }
            finally
            {
                busy = false;
            }
        }
    }
}
