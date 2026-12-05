using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Data.ScriptableObject;
using Game.Info;
using Game.ObjectInfoDataScripts;
using Game.UI.Windows.Elements.CycleMissionElements.CyclicalMissionNew;
using Game.UI.Windows.Elements.PlanMissionElements;
using HarmonyLib;
using Manager;
using ScriptableObjectScripts;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SolarExpanse.ColonistMigration
{
    /// <summary>
    /// Adds a "Colonists" entry to the cyclical mission's resource-count end
    /// condition and counts passengers delivered in crew compartments.
    ///
    /// The game already loads crew compartments on the outbound leg
    /// (ObjectInfoData.CreatedCargoToTakeNormal) and unloads the passengers at
    /// the destination (AddResourcesAndModules). What it lacks is a way to say
    /// "stop after N colonists"; the resource counter ignores crew rows.
    /// </summary>
    internal static class ColonistTransport
    {
        private static readonly FieldInfo CmddField =
            AccessTools.Field(typeof(EndsAddResourcesCount), "cmdd");

        private static readonly FieldInfo DataAField =
            AccessTools.Field(typeof(EndsDataResourceCount), "endsResourceCountDataA");

        private static readonly FieldInfo MaxAField =
            AccessTools.Field(typeof(EndsDataResourceCount), "endsResourceCountMaxA");

        private static readonly FieldInfo DataBField =
            AccessTools.Field(typeof(EndsDataResourceCount), "endsResourceCountDataB");

        private static readonly FieldInfo MaxBField =
            AccessTools.Field(typeof(EndsDataResourceCount), "endsResourceCountMaxB");

        private static readonly FieldInfo DropDownField =
            AccessTools.Field(typeof(DropDownEnum), "dropDown");

        private static readonly FieldInfo ItemField =
            AccessTools.Field(typeof(EndAddResourceRow), "item");

        private static readonly MethodInfo RefreshUIMethod =
            AccessTools.Method(typeof(EndsAddResourcesCount), "RefreshUI");

        private static readonly MethodInfo UpdateEnableDisableMethod =
            AccessTools.Method(typeof(EndsAddResourcesCount), "UpdateEnableDisable");

        private static readonly FieldInfo Tab2Field =
            AccessTools.Field(typeof(InfoCargoCyclicalMission), "tab2");

        private static readonly FieldInfo WindowDataField =
            AccessTools.Field(typeof(PlanCyclicalMissionWindow), "cycleMissionsDataData");

        // The ResourceCount end condition builds a fresh InfoCargoCyclicalMission
        // from the count rows, which loses the ship's modules. Remember them by
        // the max-condition object so the constructor can restore them.
        private static readonly ConditionalWeakTable<EndsResourceCountData, List<SpaceModuleDescriptor>>
            ModulesByCondition = new ConditionalWeakTable<EndsResourceCountData, List<SpaceModuleDescriptor>>();

        // EndAddResourceRow.SetData calls DropDownEnum.SetSelectRD(item.rd).
        // Human is not in the dropdown options, so it sets value = -1 and the
        // dropdown's onValueChange can overwrite item.rd with the Empty
        // resource. Save the intended Human resource before that happens.
        private static readonly ConditionalWeakTable<EndAddResourceRow, ResourceDefinition> PendingHumanRows =
            new ConditionalWeakTable<EndAddResourceRow, ResourceDefinition>();

        private sealed class SavedTarget
        {
            public double Count;
        }

        private static readonly ConditionalWeakTable<EndsResourceCountData, SavedTarget> SavedTargets =
            new ConditionalWeakTable<EndsResourceCountData, SavedTarget>();

        private const string HumanResourceId = "id_resource_human";
        private const string EmptyResourceId = "id_resource_empty";
        private static ResourceDefinition _human;
        private static Sprite _colonistIcon;


        private static bool IsHuman(ResourceDefinition resource)
        {
            if (resource == null)
                return false;

            if (_human != null && resource == _human)
                return true;

            return string.Equals(resource.ID, HumanResourceId, StringComparison.OrdinalIgnoreCase);
        }

        internal static void Apply(Harmony harmony)
        {
            PatchPrefix(harmony, typeof(EndsAddResourcesCount), "OnEnable", nameof(OnEnablePrefix));
            Patch(harmony, typeof(EndsAddResourcesCount), "OnEnable", nameof(OnEnablePostfix));
            Patch(harmony, typeof(EndsAddResourcesCount), "SetData", nameof(SetDataPostfix));
            Patch(harmony, typeof(EndsAddResourcesCount), "RefreshUI", nameof(RefreshUIPostfix));
            PatchPrefix(harmony, typeof(EndAddResourceRow), "SetData", nameof(EndRowSetDataPrefix));
            Patch(harmony, typeof(EndAddResourceRow), "SetData", nameof(EndRowSetDataPostfix));
            PatchPrefix(harmony, typeof(EndAddResourceRow), "DropDownOnonValueChange", nameof(DropDownChangePrefix));
            Patch(harmony, typeof(EndsDataResourceCount), "AddToCountData", nameof(AddToCountPostfix));
            PatchCargoInfoConstructor(harmony);
            PatchPrefix(harmony, typeof(PlanCyclicalMissionWindow), "OnClickSchedule", nameof(SchedulePrefix));
            PatchConstructorPrefix(
                harmony,
                typeof(CycleMissionsData),
                new[] { typeof(CycleMissionsDataData) },
                nameof(CycleMissionsDataPrefix));
        }

        private static void PatchPrefix(Harmony harmony, Type type, string methodName, string prefixName)
        {
            try
            {
                var target = AccessTools.Method(type, methodName);
                if (target == null)
                {
                    Plugin.Log.LogError("Colonist prefix target not found: " + type.FullName + "." + methodName);
                    return;
                }

                var prefix = new HarmonyMethod(
                    typeof(ColonistTransport).GetMethod(
                        prefixName,
                        BindingFlags.Static | BindingFlags.NonPublic));

                harmony.Patch(target, prefix: prefix);
                Plugin.Log.LogInfo("Patched " + type.Name + "." + methodName + " to refresh colonist module data.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to prefix " + type.FullName + "." + methodName + ": " + e);
            }
        }

        private static void PatchConstructorPrefix(
            Harmony harmony,
            Type type,
            Type[] argumentTypes,
            string prefixName)
        {
            try
            {
                var target = AccessTools.Constructor(type, argumentTypes);
                if (target == null)
                {
                    Plugin.Log.LogError("Colonist constructor prefix target not found: " + type.FullName);
                    return;
                }

                var prefix = new HarmonyMethod(
                    typeof(ColonistTransport).GetMethod(
                        prefixName,
                        BindingFlags.Static | BindingFlags.NonPublic));

                harmony.Patch(target, prefix: prefix);
                Plugin.Log.LogInfo("Patched " + type.Name + " constructor to refresh colonist module data.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to prefix " + type.FullName + " constructor: " + e);
            }
        }

        private static void SchedulePrefix(PlanCyclicalMissionWindow __instance)
        {
            try
            {
                var data = WindowDataField != null
                    ? WindowDataField.GetValue(__instance) as CycleMissionsDataData
                    : null;
                RegisterModules(data);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Refreshing colonist modules at schedule time failed: " + e);
            }
        }

        private static void CycleMissionsDataPrefix(object[] __args)
        {
            try
            {
                if (__args != null && __args.Length > 0)
                    RegisterModules(__args[0] as CycleMissionsDataData);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Refreshing colonist modules in CycleMissionsData failed: " + e);
            }
        }

        private static void PatchCargoInfoConstructor(Harmony harmony)
        {
            try
            {
                var ctor = AccessTools.Constructor(
                    typeof(InfoCargoCyclicalMission),
                    new[] { typeof(EndsResourceCountData) });

                if (ctor == null)
                {
                    Plugin.Log.LogError("InfoCargoCyclicalMission(EndsResourceCountData) constructor not found.");
                    return;
                }

                var postfix = new HarmonyMethod(
                    typeof(ColonistTransport).GetMethod(
                        nameof(InfoCargoPostfix),
                        BindingFlags.Static | BindingFlags.NonPublic));

                harmony.Patch(ctor, postfix: postfix);
                Plugin.Log.LogInfo("Patched InfoCargoCyclicalMission(EndsResourceCountData) to preserve modules.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to patch InfoCargoCyclicalMission constructor: " + e);
            }
        }

        private static void Patch(Harmony harmony, Type type, string methodName, string postfixName)
        {
            try
            {
                var target = AccessTools.Method(type, methodName);
                if (target == null)
                {
                    Plugin.Log.LogError("Colonist patch target not found: " + type.FullName + "." + methodName);
                    return;
                }

                var postfix = new HarmonyMethod(
                    typeof(ColonistTransport).GetMethod(
                        postfixName,
                        BindingFlags.Static | BindingFlags.NonPublic));

                harmony.Patch(target, postfix: postfix);
                Plugin.Log.LogInfo("Patched " + type.Name + "." + methodName + " for colonist transport.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to patch " + type.FullName + "." + methodName + ": " + e);
            }
        }

        // ---------------------------------------------------------------- UI

        private static void OnEnablePrefix(EndsAddResourcesCount __instance)
        {
            try
            {
                if (__instance == null || CmddField == null)
                    return;

                var cmdd = CmddField.GetValue(__instance) as CycleMissionsDataData;
                var maxA = cmdd != null ? cmdd.EndsResourceCountMaxA : null;
                if (maxA == null || maxA.listData == null)
                    return;

                var part = maxA.listData.FirstOrDefault(p => p != null && IsHuman(p.rd));
                if (part == null)
                    return;

                SavedTargets.Remove(maxA);
                SavedTargets.Add(maxA, new SavedTarget { Count = part.count });
                maxA.listData.Remove(part);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Temporarily removing colonist row for OnEnable failed: " + e);
            }
        }

        private static void OnEnablePostfix(EndsAddResourcesCount __instance)
        {
            EnsureColonistRow(__instance);
        }

        private static void SetDataPostfix(EndsAddResourcesCount __instance)
        {
            EnsureColonistRow(__instance);
        }

        private static bool DropDownChangePrefix(EndAddResourceRow __instance)
        {
            try
            {
                if (__instance == null)
                    return true;

                var item = ItemField != null
                    ? ItemField.GetValue(__instance) as EndsResourceCountDataPart
                    : null;

                if (item != null && IsHuman(item.rd))
                    return false;

                if (PendingHumanRows.TryGetValue(__instance, out _))
                    return false;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Blocking the colonist dropdown change failed: " + e);
            }

            return true;
        }

        private static void EndRowSetDataPrefix(EndAddResourceRow __instance, object[] __args)
        {
            try
            {
                var item = __args != null && __args.Length > 0 ? __args[0] as EndsResourceCountDataPart : null;
                if (__instance == null || item == null || item.rd == null)
                    return;

                if (IsHuman(item.rd))
                {
                    PendingHumanRows.Remove(__instance);
                    PendingHumanRows.Add(__instance, item.rd);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Capturing colonist row resource failed: " + e);
            }
        }

        private static void EndRowSetDataPostfix(EndAddResourceRow __instance, object[] __args)
        {
            try
            {
                var item = __args != null && __args.Length > 0 ? __args[0] as EndsResourceCountDataPart : null;
                if (__instance == null || item == null)
                    return;

                ResourceDefinition humanResource = null;
                if (item.rd != null && IsHuman(item.rd))
                {
                    humanResource = item.rd;
                }
                else if (PendingHumanRows.TryGetValue(__instance, out var saved))
                {
                    humanResource = saved;
                    item.rd = saved;
                }

                PendingHumanRows.Remove(__instance);

                var humanRow = humanResource != null;
                Plugin.Log.LogInfo(
                    "End-condition row: rd=" + (item.rd != null ? item.rd.ID : "null") +
                    ", human=" + humanRow +
                    ", dropdown=" + (__instance.dropDown != null));

                if (humanRow)
                    DecorateHumanRow(__instance, humanResource);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Colonist row decoration failed: " + e);
            }
        }

        private static void DecorateHumanRow(EndAddResourceRow __instance, ResourceDefinition resource)
        {
            try
            {
                if (__instance == null || resource == null)
                    return;

                var icon = GetColonistIcon(resource);
                var iconPlaced = false;
                var dropdownHidden = false;

                if (__instance.dropDown != null)
                {
                    try
                    {
                        var dropTransform = __instance.dropDown.transform;
                        var parent = dropTransform.parent;
                        if (parent == null ||
                            (parent != __instance.transform && !parent.IsChildOf(__instance.transform)))
                        {
                            parent = __instance.transform;
                        }

                        if (parent != null)
                        {
                            var existing = parent.Find("ColonistIcon");
                            GameObject iconObject;
                            if (existing != null)
                            {
                                iconObject = existing.gameObject;
                            }
                            else
                            {
                                iconObject = new GameObject(
                                    "ColonistIcon",
                                    typeof(RectTransform),
                                    typeof(Image));
                                iconObject.transform.SetParent(parent, false);
                            }

                            var dropRect = dropTransform as RectTransform;
                            var iconRect = iconObject.GetComponent<RectTransform>();
                            if (dropRect != null && dropRect.parent == parent)
                            {
                                iconRect.anchorMin = dropRect.anchorMin;
                                iconRect.anchorMax = dropRect.anchorMax;
                                iconRect.pivot = dropRect.pivot;
                                iconRect.anchoredPosition = dropRect.anchoredPosition;
                                iconRect.sizeDelta = dropRect.sizeDelta;
                                iconRect.offsetMin = dropRect.offsetMin;
                                iconRect.offsetMax = dropRect.offsetMax;
                            }
                            else
                            {
                                if (dropRect != null)
                                    iconRect.position = dropRect.position;
                                iconRect.sizeDelta = new Vector2(24f, 24f);
                            }

                            iconObject.transform.SetSiblingIndex(dropTransform.GetSiblingIndex());

                            if (icon != null)
                            {
                                var image = iconObject.GetComponent<Image>();
                                image.sprite = icon;
                                image.preserveAspect = true;
                                image.raycastTarget = false;

                                var layout = iconObject.GetComponent<LayoutElement>();
                                if (layout == null)
                                    layout = iconObject.AddComponent<LayoutElement>();
                                layout.preferredWidth = 24f;
                                layout.preferredHeight = 24f;

                                iconObject.SetActive(true);
                                iconPlaced = true;
                            }
                            else
                            {
                                iconObject.SetActive(false);
                            }
                        }

                        // The Human resource is not a selectable cargo resource,
                        // so the blank dropdown is useless. Hide it only on this
                        // row; every normal resource row keeps its dropdown.
                        if (__instance.dropDown.gameObject != __instance.gameObject)
                        {
                            __instance.dropDown.gameObject.SetActive(false);
                            dropdownHidden = true;
                        }
                        else
                        {
                            var tmp = DropDownField != null
                                ? DropDownField.GetValue(__instance.dropDown) as TMP_Dropdown
                                : null;
                            if (tmp != null)
                                tmp.interactable = false;
                        }
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogError("Replacing the colonist dropdown with an icon failed: " + e);
                    }
                }

                if (__instance.textR1 != null)
                {
                    __instance.textR1.alignment = TextAlignmentOptions.Left;
                    __instance.textR1.text = iconPlaced
                        ? "Colonists"
                        : resource.IconString + " Colonists";
                }

                Plugin.Log.LogInfo(
                    "Colonist row icon: index=" + resource.IdSpritAttlastextMeshPro +
                    ", uiSprite=" + (icon != null ? icon.name : "null") +
                    ", resourceSprite=" + (resource.Sprite != null ? resource.Sprite.name : "null") +
                    ", placed=" + iconPlaced +
                    ", dropdownHidden=" + dropdownHidden);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Colonist row decoration failed: " + e);
            }
        }

        private static void RefreshUIPostfix(EndsAddResourcesCount __instance)
        {
            try
            {
                if (__instance == null)
                    return;

                var rows = new HashSet<EndAddResourceRow>(
                    __instance.GetComponentsInChildren<EndAddResourceRow>(true));

                foreach (var row in UnityEngine.Object.FindObjectsOfType<EndAddResourceRow>())
                {
                    if (row != null)
                        rows.Add(row);
                }

                foreach (var row in rows)
                {
                    if (row == null || ItemField == null)
                        continue;

                    var item = ItemField.GetValue(row) as EndsResourceCountDataPart;
                    if (item == null || item.rd == null || !IsHuman(item.rd))
                        continue;

                    Plugin.Log.LogInfo("RefreshUI: decorating colonist row " + item.rd.ID);
                    DecorateHumanRow(row, item.rd);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("RefreshUI colonist decoration pass failed: " + e);
            }
        }

        private static void EnsureColonistRow(EndsAddResourcesCount ui)
        {
            try
            {
                if (ui == null || CmddField == null)
                    return;

                var cmdd = CmddField.GetValue(ui) as CycleMissionsDataData;
                if (cmdd == null)
                    return;

                RegisterModules(cmdd);

                var maxA = cmdd.EndsResourceCountMaxA;
                var cargoStart = cmdd.CargoAllStart;
                if (maxA == null || maxA.listData == null || cargoStart == null)
                    return;

                // Cargo may not have been populated yet when SetData runs. Do not
                // remove an existing colonist row based on an empty cargo list.
                var cargoCount =
                    (cargoStart.listCargo != null ? cargoStart.listCargo.Count : 0) +
                    (cargoStart.listCargoToOrbit != null ? cargoStart.listCargoToOrbit.Count : 0);
                if (cmdd.CargoAllEnd != null)
                {
                    cargoCount +=
                        (cmdd.CargoAllEnd.listCargo != null ? cmdd.CargoAllEnd.listCargo.Count : 0) +
                        (cmdd.CargoAllEnd.listCargoToOrbit != null ? cmdd.CargoAllEnd.listCargoToOrbit.Count : 0);
                }

                if (cargoCount == 0)
                    return;

                var human = Human;
                if (human == null)
                {
                    Plugin.Log.LogWarning("Human resource definition not found; colonist condition unavailable.");
                    return;
                }

                // A previous build could leave an "empty resource" row behind
                // when the dropdown event overwrote the Human part. Drop those
                // stale rows before rebuilding the colonist row.
                RemoveEmptyParts(maxA);
                RemoveEmptyParts(cmdd.EndsResourceCountMaxB);

                var crewModules = new List<SpaceModuleDescriptor>();
                CollectCrewModules(cargoStart, crewModules);
                if (crewModules.Count == 0 && cmdd.CargoAllEnd != null)
                    CollectCrewModules(cmdd.CargoAllEnd, crewModules);

                var hasCrewModule = crewModules.Count > 0;
                var crewCapacity = 0;
                foreach (var module in crewModules)
                    crewCapacity += Math.Max(0, (int)Math.Round(module.specialAbilityParameter));

                var existing = maxA.listData.FirstOrDefault(p => p != null && IsHuman(p.rd));

                if (hasCrewModule)
                {
                    if (existing == null)
                    {
                        double target = crewCapacity > 0 ? crewCapacity : 1;
                        if (SavedTargets.TryGetValue(maxA, out var saved))
                        {
                            target = saved.Count;
                            SavedTargets.Remove(maxA);
                        }

                        maxA.listData.Add(new EndsResourceCountDataPart { rd = human, count = target });
                        Refresh(ui);
                        Plugin.Log.LogInfo(
                            "Colonist end condition added: target " + target +
                            " (outbound crew capacity " + crewCapacity + ").");
                    }
                }
                else if (existing != null)
                {
                    maxA.listData.RemoveAll(p => p != null && IsHuman(p.rd));
                    SavedTargets.Remove(maxA);
                    Refresh(ui);
                    Plugin.Log.LogInfo("Colonist end condition removed: no CrewTransport module in outbound cargo.");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("EnsureColonistRow failed: " + e);
            }
        }

        private static void RemoveEmptyParts(EndsResourceCountData data)
        {
            if (data == null || data.listData == null)
                return;

            var removed = data.listData.RemoveAll(
                p => p == null || p.rd == null ||
                     string.Equals(p.rd.ID, EmptyResourceId, StringComparison.OrdinalIgnoreCase));

            if (removed > 0)
                Plugin.Log.LogInfo("Removed " + removed + " stale empty resource row(s) from the colonist condition.");
        }

        private static void RegisterModules(CycleMissionsDataData cmdd)
        {
            if (cmdd == null)
                return;

            // Only cargoAllStart is released by the game on removal/completion.
            // Put every module on the start list so edit/schedule cannot release
            // the same module twice through cargoAllEnd.
            if (cmdd.EndsResourceCountMaxA != null)
            {
                var modules = ExtractModules(cmdd.CargoAllStart);
                if (modules.Count == 0)
                    modules = ExtractModules(cmdd.CargoAllEnd);

                ModulesByCondition.Remove(cmdd.EndsResourceCountMaxA);
                ModulesByCondition.Add(cmdd.EndsResourceCountMaxA, modules);
            }

            if (cmdd.EndsResourceCountMaxB != null)
                ModulesByCondition.Remove(cmdd.EndsResourceCountMaxB);
        }

        private static void CollectCrewModules(CargoAll cargoAll, List<SpaceModuleDescriptor> modules)
        {
            foreach (var cargo in EnumerateCargo(cargoAll))
            {
                if (cargo == null || cargo.resourceTypeType != EResourceTypeType.modules)
                    continue;

                var module = cargo.moduleData;
                if (module != null &&
                    module.specialAbilityFacilityNew.HasFlag(ESpecialAbilityFacilityNew.CrewTransport))
                {
                    modules.Add(module);
                }
            }
        }

        private static List<SpaceModuleDescriptor> ExtractModules(CargoAll cargoAll)
        {
            var modules = new List<SpaceModuleDescriptor>();
            foreach (var cargo in EnumerateCargo(cargoAll))
            {
                if (cargo != null &&
                    cargo.resourceTypeType == EResourceTypeType.modules &&
                    cargo.moduleData != null)
                {
                    modules.Add(cargo.moduleData);
                }
            }

            return modules;
        }

        private static void InfoCargoPostfix(InfoCargoCyclicalMission __instance, object[] __args)
        {
            try
            {
                if (__instance == null || __args == null || __args.Length == 0)
                    return;

                var condition = __args[0] as EndsResourceCountData;
                if (condition != null &&
                    ModulesByCondition.TryGetValue(condition, out var modules))
                {
                    foreach (var module in modules)
                    {
                        if (module != null)
                            __instance.ListSM.Add(module);
                    }
                }

                // The Human resource is a counter only; it must not be loaded as
                // ordinary cargo by ResourcePriceToLoad.
                if (Tab2Field != null)
                {
                    var tab2 = Tab2Field.GetValue(__instance) as ResourceDefinition[];
                    if (tab2 != null && tab2.Any(IsHuman))
                    {
                        Tab2Field.SetValue(__instance, tab2.Where(rd => !IsHuman(rd)).ToArray());
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Restoring modules for the ResourceCount cargo failed: " + e);
            }
        }

        private static void Refresh(EndsAddResourcesCount ui)
        {
            try
            {
                UpdateEnableDisableMethod?.Invoke(ui, null);
                RefreshUIMethod?.Invoke(ui, null);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Refreshing colonist end-condition UI failed: " + e);
            }
        }

        // ----------------------------------------------------------- counting

        private static void AddToCountPostfix(EndsDataResourceCount __instance, object[] __args)
        {
            try
            {
                if (__instance == null || __args == null || __args.Length < 2)
                    return;

                var AorB = __args[0] is bool flag && flag;
                var cargo = __args[1] as CargoAll;
                if (cargo == null)
                    return;

                var maxA = MaxAField?.GetValue(__instance) as EndsResourceCountData;
                var maxB = MaxBField?.GetValue(__instance) as EndsResourceCountData;
                var colonistMission =
                    (maxA != null && maxA.listData != null && maxA.listData.Any(p => p != null && IsHuman(p.rd))) ||
                    (maxB != null && maxB.listData != null && maxB.listData.Any(p => p != null && IsHuman(p.rd)));
                if (!colonistMission)
                    return;

                var crew = 0;
                foreach (var item in EnumerateCargo(cargo))
                {
                    if (item != null && item.crew && item.crewValue > 0)
                        crew += item.crewValue;
                }

                Plugin.Log.LogInfo(
                    "Cyclical leg " + (AorB ? "A->B" : "B->A") + ": crew=" + crew + ".");

                var human = Human;
                var max = AorB ? maxA : maxB;
                var data = (AorB ? DataAField : DataBField)?.GetValue(__instance) as EndsResourceCountData;
                if (max == null || max.listData == null || data == null || data.listData == null)
                    return;

                var target = max.listData.FirstOrDefault(p => p != null && IsHuman(p.rd));
                if (target == null)
                    return; // no colonist condition configured for this leg

                if (crew == 0)
                    return; // return leg (or an empty outbound leg)

                var current = data.listData.FirstOrDefault(p => p != null && IsHuman(p.rd));
                if (current == null)
                {
                    current = new EndsResourceCountDataPart
                    {
                        rd = human != null ? human : target.rd,
                        count = 0
                    };
                    data.listData.Add(current);
                }

                current.count += crew;
                Plugin.Log.LogInfo(
                    "Colonists delivered (" + (AorB ? "A->B" : "B->A") + "): +" + crew +
                    ", total " + current.count.ToString("0") + "/" + target.count.ToString("0") + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Counting delivered colonists failed: " + e);
            }
        }

        // --------------------------------------------------------------- util

        private static IEnumerable<Cargo> EnumerateCargo(CargoAll cargoAll)
        {
            if (cargoAll == null)
                yield break;

            if (cargoAll.listCargo != null)
            {
                foreach (var cargo in cargoAll.listCargo)
                    yield return cargo;
            }

            if (cargoAll.listCargoToOrbit != null)
            {
                foreach (var cargo in cargoAll.listCargoToOrbit)
                    yield return cargo;
            }
        }

        private static Sprite GetColonistIcon(ResourceDefinition human)
        {
            if (_colonistIcon != null)
                return _colonistIcon;

            try
            {
                var preferred = new[] { "icon_notification_crew", "icon_Crewed Flight", "icon_robotics_crew1" };
                foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sprite == null)
                        continue;

                    if (preferred.Contains(sprite.name))
                    {
                        _colonistIcon = sprite;
                        break;
                    }
                }

                if (_colonistIcon == null)
                    _colonistIcon = Resources.Load<Sprite>("icon_notification_crew");

                if (_colonistIcon == null && human != null)
                    _colonistIcon = human.Sprite;

                if (_colonistIcon == null)
                    _colonistIcon = LoadEmbeddedIcon();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Could not resolve a colonist icon: " + e);
            }

            return _colonistIcon;
        }

        private static Sprite LoadEmbeddedIcon()
        {
            try
            {
                using (var stream = Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream(
                        "SolarExpanse.ColonistMigration.icon_notification_crew.png"))
                {
                    if (stream == null)
                        return null;

                    var bytes = new byte[stream.Length];
                    var read = 0;
                    while (read < bytes.Length)
                    {
                        var count = stream.Read(bytes, read, bytes.Length - read);
                        if (count <= 0)
                            break;
                        read += count;
                    }

                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    texture.filterMode = FilterMode.Bilinear;
                    if (!texture.LoadImage(bytes))
                        return null;

                    return Sprite.Create(
                        texture,
                        new Rect(0f, 0f, texture.width, texture.height),
                        new Vector2(0.5f, 0.5f),
                        100f);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Could not load embedded colonist icon: " + e);
                return null;
            }
        }

        private static ResourceDefinition Human
        {
            get
            {
                if (_human != null)
                    return _human;

                try
                {
                    var manager = SerializedMonoBehaviourSingleton<AllScriptableObjectManager>.Instance;
                    var definitions = manager != null ? manager.AllResourceDefinitions : null;
                    if (definitions != null)
                        _human = definitions.Human;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Could not resolve the Human resource: " + e);
                }

                return _human;
            }
        }
    }
}
