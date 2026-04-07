using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using EFT.Hideout;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using TMPro;
using UI.Hideout;
using UnityEngine;
using System.Reflection;
using System;
using System.Collections.Generic;
using System.Collections;
using System.IO;

namespace KitchenFridgePlugin;

[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
public sealed class KitchenFridgePlugin : BaseUnityPlugin
{
    private const bool VerboseDebugLogging = false;

    internal static KitchenFridgePlugin Instance { get; private set; } = null!;
    internal static ManualLogSource Log => Instance.Logger;
    internal static Harmony HarmonyInstance => Instance._harmony!;
    internal static bool IsVerboseDebugLoggingEnabled => VerboseDebugLogging;

    private Harmony? _harmony;
    private static readonly HashSet<string> DynamicallyPatchedMethods = new();

    private void Awake()
    {
        Instance = this;
        _harmony = new Harmony(PluginInfo.HarmonyId);
        _harmony.PatchAll(typeof(KitchenFridgePlugin).Assembly);
        KitchenRigLayoutLoader.RegisterRigLayouts();
        EnsureStaticRuntimePatches();
        Log.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded");
    }

    private void OnDestroy()
    {
        KitchenRigLayoutLoader.Unload();
        _harmony?.UnpatchSelf();
        Logger.LogInfo($"{PluginInfo.Name} unloaded");
    }

    internal static void LogDebug(string message)
    {
        if (VerboseDebugLogging)
        {
            Log.LogInfo(message);
        }
    }

    internal static void EnsureTransferActionMethodPatched(Action action)
    {
        if (action == null)
        {
            return;
        }

        EnsureMethodPatched(
            action.Method,
            "TransferActionRuntime",
            GetPatchMethod("KitchenFridgePlugin.Patch_GetActionsClass_TransferItemsAction", "Prefix"),
            GetPatchMethod("KitchenFridgePlugin.Patch_GetActionsClass_TransferItemsAction", "Postfix"));
    }

    private static void EnsureStaticRuntimePatches()
    {
        try
        {
            var hideoutTransferMethod = typeof(HideoutClass).GetMethod(
                "ShowAreaItemsTransferScreen",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(EAreaType), typeof(Action) },
                null);

            EnsureMethodPatched(
                hideoutTransferMethod,
                "HideoutTransferEntryRuntime",
                GetPatchMethod("KitchenFridgePlugin.Patch_HideoutClass_ShowAreaItemsTransferScreen", "Prefix"),
                null);

            var concreteTransferScreenType = typeof(HideoutAreaTransferItemsScreen);
            var abstractTransferScreenType = concreteTransferScreenType.BaseType;

            var abstractShowMethod = abstractTransferScreenType?.GetMethod(
                "Show",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(AreaData), typeof(EFT.InventoryLogic.InventoryController), typeof(bool), typeof(ISession) },
                null);

            EnsureMethodPatched(
                abstractShowMethod,
                "AbstractTransferShowRuntime",
                GetPatchMethod("KitchenFridgePlugin.Patch_AbstractHideoutAreaTransferItemsScreen_Show", "Prefix"),
                GetPatchMethod("KitchenFridgePlugin.Patch_AbstractHideoutAreaTransferItemsScreen_Show", "Postfix"));
        }
        catch (Exception ex)
        {
            Log.LogError("EnsureStaticRuntimePatches failed: " + ex);
        }
    }

    private static void EnsureMethodPatched(MethodBase targetMethod, string label, MethodInfo prefixMethod, MethodInfo postfixMethod)
    {
        if (targetMethod == null)
        {
            LogDebug("[PatchInstall] " + label + " target is null");
            return;
        }

        var methodKey = GetMethodKey(targetMethod);
        if (!DynamicallyPatchedMethods.Add(methodKey))
        {
            return;
        }

        try
        {
            var prefix = prefixMethod != null ? new HarmonyMethod(prefixMethod) : null;
            var postfix = postfixMethod != null ? new HarmonyMethod(postfixMethod) : null;
            HarmonyInstance.Patch(targetMethod, prefix, postfix);
            LogDebug("[PatchInstall] " + label + " patched " + targetMethod.DeclaringType?.FullName + "." + targetMethod.Name);
        }
        catch (Exception ex)
        {
            Log.LogError("[PatchInstall] " + label + " failed for " + targetMethod.DeclaringType?.FullName + "." + targetMethod.Name + ": " + ex);
        }
    }

    private static string GetMethodKey(MethodBase method)
    {
        var declaringType = method.DeclaringType?.FullName ?? "<null>";
        return declaringType + "." + method.Name + ":" + method.MetadataToken;
    }

    private static MethodInfo GetPatchMethod(string typeName, string methodName)
    {
        return typeof(KitchenFridgePlugin).Assembly.GetType(typeName, false)?.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);
    }
}

internal static class KitchenRigLayoutLoader
{
    private const string KitchenRigBundleFileName = "customkitchenstash.bundle";
    private static readonly Dictionary<string, string[]> LayoutAliases = new(StringComparer.Ordinal)
    {
        ["kitchen_stash_1"] = new[] { "kitchen_stash_1" },
        ["kitchen_stash_2"] = new[] { "kitchen_stash_2" }
    };
    private static readonly HashSet<string> LoggedPrefabStructures = new(StringComparer.Ordinal);

            private static string _kitchenRigLayoutBundlePath;
            private static bool _missingBundleLogged;
            private static bool _registered;

            internal static void RegisterRigLayouts()
            {
                if (_registered)
                {
                    return;
                }

                var bundlePath = ResolveBundlePath();
                if (string.IsNullOrEmpty(bundlePath))
                {
                    if (!_missingBundleLogged)
                    {
                        _missingBundleLogged = true;
                        KitchenFridgePlugin.Log.LogError("[KitchenRigLayout] customkitchenstash.bundle was not found under user/mods/**/db/CustomRigLayouts");
                    }

                    return;
                }

                try
                {
                    var bundle = AssetBundle.LoadFromFile(bundlePath);
                    if (bundle == null)
                    {
                        KitchenFridgePlugin.Log.LogError("[KitchenRigLayout] failed to load bundle from " + bundlePath);
                        return;
                    }

                    var loadedCount = RegisterBundlePrefabs(bundle, bundlePath);
                    bundle.Unload(false);
                    _registered = loadedCount > 0;

                    if (_registered)
                    {
                        KitchenFridgePlugin.LogDebug("[KitchenRigLayout] registered " + loadedCount + " custom rig layout entry(s) from " + bundlePath);
                    }
                    else
                    {
                        KitchenFridgePlugin.Log.LogWarning("[KitchenRigLayout] no valid ContainedGridsView prefabs were registered from " + bundlePath);
                    }
                }
                catch (Exception ex)
                {
                    KitchenFridgePlugin.Log.LogError("[KitchenRigLayout] registration failed: " + ex);
                }
            }

            internal static void Unload()
            {
                _kitchenRigLayoutBundlePath = null;
                _missingBundleLogged = false;
                _registered = false;
            }

            private static int RegisterBundlePrefabs(AssetBundle bundle, string bundlePath)
            {
                var registeredCount = 0;
                var loadedPrefabs = bundle.LoadAllAssets<GameObject>();
                for (var i = 0; i < loadedPrefabs.Length; i++)
                {
                    var prefab = loadedPrefabs[i];
                    if (prefab == null)
                    {
                        continue;
                    }

                    var gridView = prefab.GetComponent<ContainedGridsView>();
                    if (gridView == null)
                    {
                        KitchenFridgePlugin.Log.LogWarning("[KitchenRigLayout] prefab " + prefab.name + " in " + bundlePath + " is missing ContainedGridsView");
                        continue;
                    }

                    LogPrefabStructure(prefab);
                    registeredCount += RegisterLayoutAliases(prefab.name, gridView);
                }

                return registeredCount;
            }

            private static string ResolveBundlePath()
            {
                if (!string.IsNullOrEmpty(_kitchenRigLayoutBundlePath) && File.Exists(_kitchenRigLayoutBundlePath))
                {
                    return _kitchenRigLayoutBundlePath;
                }

                var expectedSegment = Path.Combine("db", "CustomRigLayouts");
                foreach (var modsRoot in GetCandidateModsRoots())
                {
                    var bundlePaths = Directory.GetFiles(modsRoot, KitchenRigBundleFileName, SearchOption.AllDirectories);
                    for (var i = 0; i < bundlePaths.Length; i++)
                    {
                        var bundlePath = bundlePaths[i];
                        if (bundlePath.IndexOf(expectedSegment, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        KitchenFridgePlugin.LogDebug("[KitchenRigLayout] found bundle at " + bundlePath);
                        _kitchenRigLayoutBundlePath = bundlePath;
                        return bundlePath;
                    }
                }

                return null;
            }

            private static IEnumerable<string> GetCandidateModsRoots()
            {
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var candidateRoots = new[]
                {
                    Path.Combine(BepInEx.Paths.GameRootPath, "user", "mods"),
                    Path.Combine(BepInEx.Paths.GameRootPath, "SPT", "user", "mods"),
                    Path.Combine(Directory.GetParent(BepInEx.Paths.GameRootPath)?.FullName ?? string.Empty, "SPT", "user", "mods")
                };

                for (var i = 0; i < candidateRoots.Length; i++)
                {
                    var candidateRoot = candidateRoots[i];
                    if (string.IsNullOrWhiteSpace(candidateRoot) || !Directory.Exists(candidateRoot))
                    {
                        continue;
                    }

                    if (!seenPaths.Add(candidateRoot))
                    {
                        continue;
                    }

                    KitchenFridgePlugin.LogDebug("[KitchenRigLayout] probing mods root " + candidateRoot);
                    yield return candidateRoot;
                }
            }

            private static int RegisterLayoutAliases(string prefabName, ContainedGridsView gridView)
            {
                var registeredCount = 0;
                var aliasKeys = LayoutAliases.TryGetValue(prefabName, out var aliases)
                    ? aliases
                    : new[] { prefabName };

                for (var i = 0; i < aliasKeys.Length; i++)
                {
                    var resourceKey = "UI/Rig Layouts/" + aliasKeys[i];
                    if (CacheResourcesPopAbstractClass.Dictionary_0.ContainsKey(resourceKey))
                    {
                        KitchenFridgePlugin.LogDebug("[KitchenRigLayout] duplicate layout key ignored: " + resourceKey);
                        continue;
                    }

                    CacheResourcesPopAbstractClass.Dictionary_0.Add(resourceKey, gridView);
                    registeredCount++;
                }

                return registeredCount;
            }

            private static void LogPrefabStructure(GameObject prefab)
            {
                if (prefab == null || !LoggedPrefabStructures.Add(prefab.name))
                {
                    return;
                }

                if (!ContainsKitchenLayoutMarker(prefab.name))
                {
                    return;
                }

                try
                {
                    var gridViews = prefab.GetComponentsInChildren<GridView>(true);
                    KitchenFridgePlugin.LogDebug("[KitchenRigLayout] prefab " + prefab.name + " contains " + gridViews.Length + " GridView component(s)");

                    for (var i = 0; i < gridViews.Length; i++)
                    {
                        var gridView = gridViews[i];
                        KitchenFridgePlugin.LogDebug(
                            "[KitchenRigLayout] grid[" + i + "] name=" + gridView.name
                            + " path=" + BuildTransformPath(gridView.transform)
                            + " parent=" + (gridView.transform.parent?.name ?? "<null>")
                            + " activeSelf=" + gridView.gameObject.activeSelf);
                    }
                }
                catch (Exception ex)
                {
                    KitchenFridgePlugin.Log.LogError("[KitchenRigLayout] failed to inspect prefab structure for " + prefab.name + ": " + ex);
                }
            }

            private static string BuildTransformPath(Transform transform)
            {
                if (transform == null)
                {
                    return "<null>";
                }

                var parts = new List<string>();
                for (var current = transform; current != null; current = current.parent)
                {
                    parts.Add(current.name);
                }

                parts.Reverse();
                return string.Join("/", parts);
            }

            private static bool ContainsKitchenLayoutMarker(string? value)
            {
                return !string.IsNullOrEmpty(value)
                    && value.IndexOf("kitchen_stash", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

[HarmonyPatch(typeof(AreaScreenSubstrate), "SelectArea")]
public static class Patch_SelectArea
{
    private const string KitchenActionLocalizationKey = "FridgeStash/Hideout/KitchenFridge";
    private const string LegacyKitchenActionName = "冰箱";
    private const string KitchenActionTargetName = "FridgeStashKitchenFridge";

    private static AreaData _cachedSelectedAreaData;
    private static AreaData _cachedKitchenAreaData;
    private static bool _kitchenActionInProgress;

    public static void Prefix(AreaScreenSubstrate __instance, AreaData areaData)
    {
        if (__instance == null || areaData == null)
        {
            return;
        }

        _cachedSelectedAreaData = areaData;

        if (areaData.Template?.Type == EAreaType.Kitchen)
        {
            _cachedKitchenAreaData = areaData;
            KitchenInventoryStashSynchronizer.TrySyncKitchenStash(areaData);
            EnsureKitchenInteractionInjected(areaData);
        }
    }

    public static void Postfix(AreaScreenSubstrate __instance, AreaData areaData)
    {
        if (__instance == null || areaData == null)
        {
            return;
        }

        _cachedSelectedAreaData = areaData;

        if (areaData.Template?.Type == EAreaType.Kitchen)
        {
            _cachedKitchenAreaData = areaData;
            KitchenInventoryStashSynchronizer.TrySyncKitchenStash(areaData);
            EnsureKitchenInteractionInjected(areaData);
            KitchenFridgePlugin.Instance.StartCoroutine(ReinforceKitchenInteractionCoroutine(areaData));
        }
    }

    private static IEnumerator ReinforceKitchenInteractionCoroutine(AreaData areaData)
    {
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            yield return new WaitForSeconds(0.1f);

            if (areaData == null)
            {
                yield break;
            }

            if (EnsureKitchenInteractionInjected(areaData))
            {
                KitchenFridgePlugin.LogDebug("ReinforceKitchenInteractionCoroutine: injection visible on attempt " + attempt);
                yield break;
            }
        }

        KitchenFridgePlugin.LogDebug("ReinforceKitchenInteractionCoroutine: fridge action still not visible after retries");
    }

    internal static AreaData GetCurrentSelectedAreaData()
    {
        return _cachedSelectedAreaData;
    }

    internal static bool EnsureKitchenInteractionInjected(AreaData areaData)
    {
        try
        {
            var currentStage = GetMemberValue(areaData, "CurrentStage");
            var interactions = GetMemberValue(currentStage, "Interactions");
            var interactionsData = GetMemberValue(interactions, "Data");
            var actionsObject = GetMemberValue(interactionsData, "Actions");

            if (actionsObject is not IList actions)
            {
                KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: actions list not available");
                return false;
            }

            object transferItemsActionEntry = null;
            object fridgeActionEntry = null;
            var fridgeActionIndex = -1;

            for (var i = 0; i < actions.Count; i++)
            {
                var existingAction = actions[i];
                var actionName = GetMemberValueAsString(existingAction, "Name");
                var targetName = GetMemberValueAsString(existingAction, "TargetName");

                if (string.Equals(actionName, "HideoutInteractions/TransferItems", StringComparison.Ordinal))
                {
                    transferItemsActionEntry = existingAction;
                }

                if (IsKitchenActionName(actionName)
                    || string.Equals(targetName, KitchenActionTargetName, StringComparison.Ordinal))
                {
                    fridgeActionEntry = existingAction;
                    fridgeActionIndex = i;
                }
            }

            if (transferItemsActionEntry != null)
            {
                var transferItemsAction = GetMemberValue(transferItemsActionEntry, "Action") as Action;
                if (transferItemsAction != null)
                {
                    KitchenFridgePlugin.EnsureTransferActionMethodPatched(transferItemsAction);
                }

                SetMemberValue(transferItemsActionEntry, "Name", KitchenActionLocalizationKey);
                SetMemberValue(transferItemsActionEntry, "TargetName", KitchenActionTargetName);
                SetMemberValue(transferItemsActionEntry, "Disabled", false);

                if (fridgeActionEntry != null && !ReferenceEquals(fridgeActionEntry, transferItemsActionEntry) && fridgeActionIndex >= 0)
                {
                    actions.RemoveAt(fridgeActionIndex);
                    KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: removed duplicate custom fridge action");
                }

                MoveActionEntryToFront(actions, transferItemsActionEntry);

                KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: native TransferItems action renamed to fridge");
                return true;
            }

            if (fridgeActionEntry != null)
            {
                KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: fridge action already present");
                return true;
            }

            var actionEntryType = actionsObject.GetType().GetGenericArguments().Length == 1
                ? actionsObject.GetType().GetGenericArguments()[0]
                : null;
            if (actionEntryType == null)
            {
                KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: action entry type not found");
                return false;
            }

            var newAction = Activator.CreateInstance(actionEntryType);
            if (newAction == null)
            {
                KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: failed to create action entry");
                return false;
            }

            SetMemberValue(newAction, "Name", KitchenActionLocalizationKey);
            SetMemberValue(newAction, "TargetName", KitchenActionTargetName);
            SetMemberValue(newAction, "Disabled", false);
            SetMemberValue(newAction, "Action", new Action(OnKitchenFridgeClicked));

            actions.Insert(0, newAction);
            KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: fridge action injected into Kitchen interactions");
            return true;
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("EnsureKitchenInteractionInjected failed: " + ex);
            return false;
        }
    }

    private static bool IsKitchenActionName(string actionName)
    {
        return string.Equals(actionName, KitchenActionLocalizationKey, StringComparison.Ordinal)
            || string.Equals(actionName, LegacyKitchenActionName, StringComparison.Ordinal);
    }

    private static void MoveActionEntryToFront(IList actions, object actionEntry)
    {
        if (actions == null || actionEntry == null)
        {
            return;
        }

        for (var i = 0; i < actions.Count; i++)
        {
            if (!ReferenceEquals(actions[i], actionEntry))
            {
                continue;
            }

            if (i == 0)
            {
                return;
            }

            actions.RemoveAt(i);
            actions.Insert(0, actionEntry);
            KitchenFridgePlugin.LogDebug("EnsureKitchenInteractionInjected: moved fridge action to top of interaction list");
            return;
        }
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(instance) as T;
    }

    private static Transform FindChildRecursive(Transform parent, string targetName)
    {
        if (parent == null) return null;
        for (int i = 0; i < parent.childCount; i++)
        {
            var child = parent.GetChild(i);
            if (string.Equals(child.name, targetName, StringComparison.Ordinal)) return child;
            var nested = FindChildRecursive(child, targetName);
            if (nested != null) return nested;
        }
        return null;
    }

[HarmonyPatch]
public static class Patch_HideoutAreaTransferItemsScreen_Show
{
    public static MethodBase TargetMethod()
    {
        return typeof(HideoutAreaTransferItemsScreen).GetMethod(
            "Show",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(HideoutAreaTransferItemsScreen).GetNestedType("GClass3902", BindingFlags.Public | BindingFlags.NonPublic) },
            null);
    }

    public static void Prefix(object __instance, object controller)
    {
        try
        {
            var areaData = GetMemberValue(controller, "AreaData_0") as AreaData
                ?? GetMemberValue(controller, "AreaData") as AreaData;
            var inventoryController = GetMemberValue(controller, "InventoryController");
            var session = GetMemberValue(controller, "Session");

            var mainAreaData = GetPrivateField<AreaData>(__instance, "_mainAreaData");
            var selectedAreaData = GetPrivateField<AreaData>(__instance, "_selectedAreaData");
            var currentAreaStash = GetPrivateField<object>(__instance, "_areaStash");

            KitchenFridgePlugin.LogDebug(
                "[TransferScreenConcrete] Show controller area=" + (areaData?.Template?.Type.ToString() ?? "null")
                + " inventory=" + (inventoryController?.GetType().FullName ?? "null")
                + " session=" + (session?.GetType().FullName ?? "null")
                + " mainAreaBefore=" + (mainAreaData?.Template?.Type.ToString() ?? "null")
                + " selectedBefore=" + (selectedAreaData?.Template?.Type.ToString() ?? "null")
                + " areaStashBefore=" + (currentAreaStash?.GetType().FullName ?? "null"));

            if (areaData?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            var resolvedKitchenStash = Patch_SelectArea.GetAreaStashForTransferScreen(areaData);
            if (resolvedKitchenStash == null)
            {
                KitchenFridgePlugin.LogDebug("[TransferScreenConcrete] Prefix could not resolve Kitchen stash");
                return;
            }

            SetPrivateField(__instance, "_mainAreaData", areaData);
            SetPrivateField(__instance, "_selectedAreaData", areaData);
            SetPrivateField(__instance, "_areaStash", resolvedKitchenStash);

            KitchenFridgePlugin.Instance.StartCoroutine(DeferredKitchenTransferScreenRefresh(__instance, areaData));

            KitchenFridgePlugin.LogDebug(
                "[TransferScreenConcrete] Prefix injected mainArea=Kitchen selectedArea=Kitchen areaStash="
                + resolvedKitchenStash.GetType().FullName);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferScreenConcrete] Show prefix failed: " + ex);
        }
    }

    public static void Postfix(object __instance, object controller)
    {
        try
        {
            var areaData = GetMemberValue(controller, "AreaData_0") as AreaData
                ?? GetMemberValue(controller, "AreaData") as AreaData;
            var mainAreaData = GetPrivateField<AreaData>(__instance, "_mainAreaData");
            var selectedAreaData = GetPrivateField<AreaData>(__instance, "_selectedAreaData");
            var areaStash = GetPrivateField<object>(__instance, "_areaStash");
            var linkedAreaDatas = GetPrivateField<System.Collections.IList>(__instance, "_linkedAreaDatas");

            var mainAreaType = mainAreaData?.Template?.Type.ToString() ?? "null";
            var selectedAreaType = selectedAreaData?.Template?.Type.ToString() ?? "null";
            var linkedCount = linkedAreaDatas?.Count ?? 0;
            var stashType = areaStash?.GetType().FullName ?? "null";

            KitchenFridgePlugin.LogDebug(
                "[TransferScreenConcrete] controllerArea=" + (areaData?.Template?.Type.ToString() ?? "null")
                + " mainArea=" + mainAreaType
                + " selectedArea=" + selectedAreaType
                + " linked=" + linkedCount
                + " areaStash=" + stashType);

            var effectiveAreaData = mainAreaData ?? areaData;
            if (effectiveAreaData?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            var resolvedKitchenStash = Patch_SelectArea.GetAreaStashForTransferScreen(effectiveAreaData);
            if (resolvedKitchenStash == null)
            {
                KitchenFridgePlugin.LogDebug("[TransferScreenConcrete] Kitchen stash could not be resolved");
                return;
            }

            SetPrivateField(__instance, "_areaStash", resolvedKitchenStash);
            if (selectedAreaData == null)
            {
                SetPrivateField(__instance, "_selectedAreaData", effectiveAreaData);
                selectedAreaData = effectiveAreaData;
            }

            if (mainAreaData == null)
            {
                SetPrivateField(__instance, "_mainAreaData", effectiveAreaData);
            }

            KitchenTransferScreenCaptionHelper.TryApplyKitchenCaption(__instance, effectiveAreaData, "concrete-show-postfix");
            KitchenFridgePlugin.LogDebug("[TransferScreenConcrete] Kitchen state synchronized");
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferScreenConcrete] patch failed: " + ex);
        }
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = FindFieldInHierarchy(instance.GetType(), fieldName);
        return field?.GetValue(instance) as T;
    }

    private static IEnumerator DeferredKitchenTransferScreenRefresh(object screenInstance, AreaData areaData)
    {
        yield return new WaitForEndOfFrame();
        yield return new WaitForSeconds(0.05f);

        if (screenInstance == null || areaData == null)
        {
            yield break;
        }

        if (!KitchenTransferScreenHelper.NeedsForcedKitchenRefresh(screenInstance, areaData))
        {
            yield break;
        }

        KitchenTransferScreenHelper.TryForceRefreshKitchenTransferScreen(
            screenInstance,
            areaData,
            "deferred-1");
    }

    private static void SetPrivateField(object instance, string fieldName, object value)
    {
        var field = FindFieldInHierarchy(instance.GetType(), fieldName);
        field?.SetValue(instance, value);
    }

    private static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var field = current.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                return field;
            }
        }

        return null;
    }

    private static MethodInfo FindMethodInHierarchy(Type type, string methodName, Func<MethodInfo, bool> predicate)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var method in current.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name == methodName && predicate(method))
                {
                    return method;
                }
            }
        }

        return null;
    }
}

[HarmonyPatch]
public static class Patch_AbstractHideoutAreaTransferItemsScreen_Show
{
    public static MethodBase TargetMethod()
    {
        return FindMethodInTransferScreenHierarchy(
            "Show",
            method =>
            {
                var parameters = method.GetParameters();
                return parameters.Length == 4
                    && parameters[0].ParameterType == typeof(AreaData)
                    && parameters[1].ParameterType == typeof(EFT.InventoryLogic.InventoryController)
                    && parameters[2].ParameterType == typeof(bool)
                    && parameters[3].ParameterType == typeof(ISession);
            });
    }

    public static void Prefix(object __instance, AreaData areaData)
    {
        KitchenTransferScreenHelper.TryPatchKitchenTransferScreen(__instance, areaData, "abstract-show-prefix");
    }

    public static void Postfix(object __instance, AreaData areaData)
    {
        KitchenTransferScreenHelper.TryPatchKitchenTransferScreen(__instance, areaData, "abstract-show");
        KitchenTransferScreenCaptionHelper.TryApplyKitchenCaption(__instance, areaData, "abstract-show-postfix");
    }
}

[HarmonyPatch]
public static class Patch_AbstractHideoutAreaTransferItemsScreen_UpdateAreaStashView
{
    public static MethodBase TargetMethod()
    {
        return FindMethodInTransferScreenHierarchy(
            "UpdateAreaStashView",
            method =>
            {
                var parameters = method.GetParameters();
                return parameters.Length == 2
                    && parameters[0].ParameterType == typeof(AreaData)
                    && typeof(Item).IsAssignableFrom(parameters[1].ParameterType);
            });
    }

    public static void Postfix(object __instance, AreaData areaData)
    {
        KitchenTransferScreenCaptionHelper.TryApplyKitchenCaption(__instance, areaData, "update-area-stash-postfix");
    }
}

internal static class KitchenTransferScreenHelper
{
    internal static void TryPatchKitchenTransferScreen(object screenInstance, AreaData areaData, string source)
    {
        try
        {
            var mainAreaData = GetAreaData(screenInstance, "_mainAreaData") ?? areaData;
            var selectedAreaData = GetAreaData(screenInstance, "_selectedAreaData");
            var areaStash = GetPrivateField<object>(screenInstance, "_areaStash");
            var linkedAreaDatas = GetPrivateField<System.Collections.IList>(screenInstance, "_linkedAreaDatas");

            var mainAreaType = mainAreaData?.Template?.Type.ToString() ?? "null";
            var selectedAreaType = selectedAreaData?.Template?.Type.ToString() ?? "null";
            var linkedCount = linkedAreaDatas?.Count ?? 0;
            var stashType = areaStash?.GetType().FullName ?? "null";

            KitchenFridgePlugin.LogDebug(
                "[TransferScreen] source=" + source
                + " mainArea=" + mainAreaType
                + " selectedArea=" + selectedAreaType
                + " linked=" + linkedCount
                + " areaStash=" + stashType);

            if (mainAreaData?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            var resolvedKitchenStash = Patch_SelectArea.GetAreaStashForTransferScreen(mainAreaData);
            if (resolvedKitchenStash == null)
            {
                KitchenFridgePlugin.LogDebug("[TransferScreen] Kitchen stash could not be resolved");
                return;
            }

            SetPrivateField(screenInstance, "_mainAreaData", mainAreaData);
            SetPrivateField(screenInstance, "_areaStash", resolvedKitchenStash);
            SetPrivateField(screenInstance, "_selectedAreaData", mainAreaData);
            selectedAreaData = mainAreaData;

            if (linkedAreaDatas != null && linkedAreaDatas.Count == 0)
            {
                linkedAreaDatas.Add(mainAreaData);
                KitchenFridgePlugin.LogDebug("[TransferScreen] linkedAreaDatas patched with Kitchen area");
            }

            if (!string.Equals(source, "abstract-show-prefix", StringComparison.Ordinal))
            {
                KitchenFridgePlugin.LogDebug("[TransferScreen] Kitchen state synchronized source=" + source);
            }
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferScreen] patch failed: " + ex);
        }
    }

    internal static bool NeedsForcedKitchenRefresh(object screenInstance, AreaData areaData)
    {
        var mainAreaData = GetAreaData(screenInstance, "_mainAreaData") ?? areaData;
        if (mainAreaData?.Template?.Type != EAreaType.Kitchen)
        {
            return false;
        }

        var selectedAreaData = GetAreaData(screenInstance, "_selectedAreaData");
        if (selectedAreaData?.Template?.Type != EAreaType.Kitchen)
        {
            return true;
        }

        var areaStash = GetPrivateField<object>(screenInstance, "_areaStash");
        if (areaStash == null)
        {
            return true;
        }

        var linkedAreaDatas = GetPrivateField<System.Collections.IList>(screenInstance, "_linkedAreaDatas");
        return linkedAreaDatas == null || linkedAreaDatas.Count == 0;
    }

    internal static void TryForceRefreshKitchenTransferScreen(object screenInstance, AreaData areaData, string source)
    {
        try
        {
            var mainAreaData = GetAreaData(screenInstance, "_mainAreaData") ?? areaData;
            if (mainAreaData?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            var resolvedKitchenStash = Patch_SelectArea.GetAreaStashForTransferScreen(mainAreaData);
            if (resolvedKitchenStash == null)
            {
                KitchenFridgePlugin.LogDebug("[TransferScreenForce] stash not resolved for " + source);
                return;
            }

            SetPrivateField(screenInstance, "_mainAreaData", mainAreaData);
            SetPrivateField(screenInstance, "_selectedAreaData", mainAreaData);
            SetPrivateField(screenInstance, "_areaStash", resolvedKitchenStash);

            var linkedAreaDatas = GetPrivateField<System.Collections.IList>(screenInstance, "_linkedAreaDatas");
            if (linkedAreaDatas != null && linkedAreaDatas.Count == 0)
            {
                linkedAreaDatas.Add(mainAreaData);
            }

            SetCanvasGroupVisible(GetPrivateField<Component>(screenInstance, "_areaStashCanvasGroup"), "areaStash", source);
            SetCanvasGroupVisible(GetPrivateField<Component>(screenInstance, "_inventoryCanvasGroup"), "inventory", source);

            var stashPanel = GetPrivateField<Component>(screenInstance, "_stashPanel");
            if (stashPanel != null && !stashPanel.gameObject.activeSelf)
            {
                stashPanel.gameObject.SetActive(true);
                KitchenFridgePlugin.LogDebug("[TransferScreenForce] stashPanel activated source=" + source);
            }

            var tabsRoot = GetPrivateField<Transform>(screenInstance, "_tabsRoot");
            if (tabsRoot != null && !tabsRoot.gameObject.activeSelf)
            {
                tabsRoot.gameObject.SetActive(true);
                KitchenFridgePlugin.LogDebug("[TransferScreenForce] tabsRoot activated source=" + source);
            }

            var updateAreaStashView = FindMethodInHierarchy(
                screenInstance.GetType(),
                "UpdateAreaStashView",
                method =>
                {
                    var parameters = method.GetParameters();
                    return parameters.Length == 2
                        && parameters[0].ParameterType == typeof(AreaData)
                        && parameters[1].ParameterType.IsInstanceOfType(resolvedKitchenStash);
                });
            if (updateAreaStashView != null)
            {
                updateAreaStashView.Invoke(screenInstance, new object[] { mainAreaData, resolvedKitchenStash });
                KitchenFridgePlugin.LogDebug("[TransferScreenForce] UpdateAreaStashView invoked source=" + source);
            }

            var showStashMethod = FindMethodInHierarchy(
                screenInstance.GetType(),
                "Show",
                method =>
                {
                    var parameters = method.GetParameters();
                    return parameters.Length == 2
                        && parameters[0].ParameterType.IsInstanceOfType(resolvedKitchenStash)
                        && parameters[1].ParameterType == typeof(int);
                });
            if (showStashMethod != null)
            {
                showStashMethod.Invoke(screenInstance, new object[] { resolvedKitchenStash, 0 });
                KitchenFridgePlugin.LogDebug("[TransferScreenForce] Show(stash,tab) invoked source=" + source);
            }

            KitchenTransferScreenCaptionHelper.TryApplyKitchenCaption(screenInstance, mainAreaData, "force-refresh-" + source);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferScreenForce] refresh failed: " + ex);
        }
    }

    internal static AreaData GetSelectedAreaData(object screenInstance)
    {
        return GetAreaData(screenInstance, "_selectedAreaData") ?? GetAreaData(screenInstance, "_mainAreaData");
    }

    private static AreaData GetAreaData(object instance, string fieldName)
    {
        return GetPrivateField<AreaData>(instance, fieldName);
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = FindFieldInHierarchy(instance.GetType(), fieldName);
        return field?.GetValue(instance) as T;
    }

    private static void SetCanvasGroupVisible(Component canvasGroup, string label, string source)
    {
        if (canvasGroup == null)
        {
            return;
        }

        SetMemberValue(canvasGroup, "alpha", 1f);
        SetMemberValue(canvasGroup, "interactable", true);
        SetMemberValue(canvasGroup, "blocksRaycasts", true);
        if (!canvasGroup.gameObject.activeSelf)
        {
            canvasGroup.gameObject.SetActive(true);
        }

        KitchenFridgePlugin.LogDebug("[TransferScreenForce] canvas=" + label + " visible source=" + source);
    }

    private static void SetPrivateField(object instance, string fieldName, object value)
    {
        var field = FindFieldInHierarchy(instance.GetType(), fieldName);
        field?.SetValue(instance, value);
    }

    private static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
    {
        return FindField(type, fieldName);
    }

    private static FieldInfo FindField(Type type, string fieldName)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var field = current.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                return field;
            }
        }

        return null;
    }

    private static MethodInfo FindMethodInHierarchy(Type type, string methodName, Func<MethodInfo, bool> predicate)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var method in current.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name == methodName && predicate(method))
                {
                    return method;
                }
            }
        }

        return null;
    }
}

internal static class KitchenTransferScreenCaptionHelper
{
    private const string KitchenCaptionLocalizationKey = "FridgeStash/Hideout/KitchenCaption";
    private const string KitchenCaptionFallback = "Fridge";
    private const string CaptionAnchorName = "Caption";
    private const string RuntimeCaptionName = "FridgeStashCaptionText";
    private const float KitchenCaptionFontSize = 20f;
    private const float KitchenCaptionFontSizeMin = 12f;
    private const float KitchenCaptionFontSizeMax = 14f;
    private const int CaptionRetryLimit = 5;
    private static readonly HashSet<int> PendingCaptionRetries = new();

    internal static void TryApplyKitchenCaption(object screenInstance, AreaData areaData)
    {
        TryApplyKitchenCaption(screenInstance, areaData, "unspecified");
    }

    internal static void TryApplyKitchenCaption(object screenInstance, AreaData areaData, string source)
    {
        TryApplyKitchenCaption(screenInstance, areaData, 0, source);
    }

    private static void TryApplyKitchenCaption(object screenInstance, AreaData areaData, int attempt, string source)
    {
        try
        {
            var effectiveAreaData = KitchenTransferScreenHelper.GetSelectedAreaData(screenInstance) ?? areaData;
            if (effectiveAreaData?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            var containedGridsView = GetFieldValue<ContainedGridsView>(screenInstance, "_containedGridsView");
            if (containedGridsView == null)
            {
                ScheduleRetry(screenInstance, effectiveAreaData, attempt, source, "containedGridsView missing");
                return;
            }

            EnsureMountedKitchenLayoutFitsViewport(containedGridsView, attempt, source);

            var captionAnchor = FindChildByName(containedGridsView.transform, CaptionAnchorName);
            if (captionAnchor == null)
            {
                ScheduleRetry(screenInstance, effectiveAreaData, attempt, source, "caption anchor missing");
                return;
            }

            var sourceCaption = ResolveSourceCaption(screenInstance, captionAnchor, containedGridsView);
            if (sourceCaption == null)
            {
                ScheduleRetry(screenInstance, effectiveAreaData, attempt, source, "source caption template missing");
                return;
            }

            var runtimeCaption = EnsureRuntimeCaption(captionAnchor, sourceCaption);
            if (runtimeCaption == null)
            {
                KitchenFridgePlugin.Log.LogError("[KitchenCaption] failed to create runtime caption under bundle placeholder");
                return;
            }

            PendingCaptionRetries.Remove(GetRetryKey(screenInstance));
            ApplyCaptionStyle(captionAnchor, runtimeCaption, sourceCaption);
            runtimeCaption.transform.SetAsLastSibling();
            runtimeCaption.text = ClientLocalizationHelper.Localize(KitchenCaptionLocalizationKey, KitchenCaptionFallback);
            runtimeCaption.gameObject.SetActive(true);
            captionAnchor.gameObject.SetActive(true);
            HideNonRuntimeCaptionTexts(captionAnchor, runtimeCaption);
            HideCaptionPlaceholderGraphics(captionAnchor, runtimeCaption);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenCaption] apply failed: " + ex);
        }
    }

    private static TextMeshProUGUI ResolveSourceCaption(object screenInstance, Transform captionAnchor, ContainedGridsView containedGridsView)
    {
        TextMeshProUGUI fallbackCaption = null;

        var caption = GetFieldValue<TextMeshProUGUI>(screenInstance, "_caption");
        if (IsPreferredSourceCaption(caption, captionAnchor))
        {
            return caption;
        }

        fallbackCaption = PreferFallbackSourceCaption(fallbackCaption, caption, captionAnchor, containedGridsView);

        var knownTextFieldNames = new[]
        {
            "caption",
            "_captionText",
            "captionText",
            "_headerText",
            "headerText",
            "_titleText",
            "titleText"
        };

        for (var i = 0; i < knownTextFieldNames.Length; i++)
        {
            caption = GetFieldValue<TextMeshProUGUI>(screenInstance, knownTextFieldNames[i]);
            if (IsPreferredSourceCaption(caption, captionAnchor))
            {
                return caption;
            }

            fallbackCaption = PreferFallbackSourceCaption(fallbackCaption, caption, captionAnchor, containedGridsView);
        }

        var captionPanel = GetFieldValue<GameObject>(screenInstance, "_captionPanel");
        if (captionPanel != null)
        {
            caption = captionPanel.GetComponentInChildren<TextMeshProUGUI>(true);
            if (IsPreferredSourceCaption(caption, captionAnchor))
            {
                return caption;
            }

            fallbackCaption = PreferFallbackSourceCaption(fallbackCaption, caption, captionAnchor, containedGridsView);
        }

        var knownRootFieldNames = new[]
        {
            "captionPanel",
            "_headerPanel",
            "headerPanel",
            "_header",
            "header",
            "_titlePanel",
            "titlePanel"
        };

        for (var i = 0; i < knownRootFieldNames.Length; i++)
        {
            var fieldObject = GetFieldValue<object>(screenInstance, knownRootFieldNames[i]);
            caption = ResolveTextFromObject(fieldObject, captionAnchor);
            if (IsPreferredSourceCaption(caption, captionAnchor))
            {
                return caption;
            }

            fallbackCaption = PreferFallbackSourceCaption(fallbackCaption, caption, captionAnchor, containedGridsView);
        }

        var screenRoot = ResolveScreenRoot(screenInstance);
        var bestCaption = FindBestCaptionCandidate(screenRoot, captionAnchor, containedGridsView);
        if (bestCaption != null)
        {
            return bestCaption;
        }

        return fallbackCaption;
    }

    private static TextMeshProUGUI EnsureRuntimeCaption(Transform captionAnchor, TextMeshProUGUI sourceCaption)
    {
        if (captionAnchor == null || sourceCaption == null)
        {
            return null;
        }

        var runtimeCaption = FindRuntimeCaption(captionAnchor);
        if (runtimeCaption != null)
        {
            return runtimeCaption;
        }

        var runtimeCaptionObject = new GameObject(RuntimeCaptionName, typeof(RectTransform), typeof(TextMeshProUGUI));
        runtimeCaptionObject.layer = sourceCaption.gameObject.layer;
        runtimeCaptionObject.transform.SetParent(captionAnchor, false);
        runtimeCaptionObject.SetActive(true);

        return runtimeCaptionObject.GetComponent<TextMeshProUGUI>();
    }

    private static void ApplyCaptionStyle(Transform captionAnchor, TextMeshProUGUI runtimeCaption, TextMeshProUGUI sourceCaption)
    {
        if (runtimeCaption == null || sourceCaption == null)
        {
            return;
        }

        var sourceRect = sourceCaption.rectTransform;
        var anchorRect = captionAnchor as RectTransform;
        var runtimeRect = runtimeCaption.rectTransform;

        runtimeCaption.font = sourceCaption.font;
        runtimeCaption.fontSize = KitchenCaptionFontSize;
        runtimeCaption.enableAutoSizing = false;
        runtimeCaption.fontSizeMin = KitchenCaptionFontSizeMin;
        runtimeCaption.fontSizeMax = KitchenCaptionFontSizeMax;
        runtimeCaption.fontStyle = sourceCaption.fontStyle;
        runtimeCaption.alignment = sourceCaption.alignment;
        runtimeCaption.color = ForceVisibleColor(sourceCaption.color);
        runtimeCaption.margin = sourceCaption.margin;
        runtimeCaption.enableWordWrapping = sourceCaption.enableWordWrapping;
        runtimeCaption.overflowMode = sourceCaption.overflowMode;
        runtimeCaption.characterSpacing = sourceCaption.characterSpacing;
        runtimeCaption.wordSpacing = sourceCaption.wordSpacing;
        runtimeCaption.lineSpacing = sourceCaption.lineSpacing;
        runtimeCaption.paragraphSpacing = sourceCaption.paragraphSpacing;
        runtimeCaption.richText = sourceCaption.richText;
        runtimeCaption.raycastTarget = false;
        runtimeCaption.maskable = false;
        runtimeCaption.extraPadding = sourceCaption.extraPadding;
        runtimeCaption.gameObject.layer = sourceCaption.gameObject.layer;

        if (anchorRect != null)
        {
            EnsureAnchorHasVisibleRect(anchorRect, sourceRect);
        }

        if (runtimeRect != null)
        {
            runtimeRect.anchorMin = Vector2.zero;
            runtimeRect.anchorMax = Vector2.one;
            runtimeRect.offsetMin = Vector2.zero;
            runtimeRect.offsetMax = Vector2.zero;
            runtimeRect.anchoredPosition = Vector2.zero;
            runtimeRect.localScale = Vector3.one;
            runtimeRect.localRotation = Quaternion.identity;
            runtimeRect.pivot = sourceRect != null ? sourceRect.pivot : new Vector2(0.5f, 0.5f);

            if (anchorRect == null || anchorRect.rect.width < 1f || anchorRect.rect.height < 1f)
            {
                var sourceSize = ResolveSourceSize(sourceRect);
                if (sourceSize.sqrMagnitude > 0.01f)
                {
                    runtimeRect.sizeDelta = sourceSize;
                }
            }
        }

        runtimeCaption.alpha = 1f;
        runtimeCaption.ForceMeshUpdate();

        if (anchorRect != null)
        {
            UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(anchorRect);
        }
    }

    private static void EnsureAnchorHasVisibleRect(RectTransform anchorRect, RectTransform sourceRect)
    {
        if (anchorRect == null)
        {
            return;
        }

        if (anchorRect.rect.width >= 1f && anchorRect.rect.height >= 1f)
        {
            return;
        }

        var sourceSize = ResolveSourceSize(sourceRect);
        if (sourceSize.sqrMagnitude <= 0.01f)
        {
            sourceSize = new Vector2(220f, 36f);
        }

        anchorRect.sizeDelta = sourceSize;
        if (anchorRect.anchorMin == anchorRect.anchorMax)
        {
            anchorRect.pivot = sourceRect != null ? sourceRect.pivot : new Vector2(0.5f, 0.5f);
        }
    }

    private static Vector2 ResolveSourceSize(RectTransform sourceRect)
    {
        if (sourceRect == null)
        {
            return Vector2.zero;
        }

        if (sourceRect.rect.width > 0.01f || sourceRect.rect.height > 0.01f)
        {
            return sourceRect.rect.size;
        }

        if (sourceRect.sizeDelta.sqrMagnitude > 0.01f)
        {
            return sourceRect.sizeDelta;
        }

        return Vector2.zero;
    }

    private static Color ForceVisibleColor(Color sourceColor)
    {
        var result = sourceColor;
        if (result.a < 0.95f)
        {
            result.a = 1f;
        }

        if (result.maxColorComponent <= 0.05f)
        {
            result = Color.white;
        }

        return result;
    }

    private static string DescribeRectTransform(RectTransform rectTransform)
    {
        if (rectTransform == null)
        {
            return "<null>";
        }

        var rect = rectTransform.rect;
        return "size=" + rect.width.ToString("0.##") + "x" + rect.height.ToString("0.##")
            + ",anchored=" + rectTransform.anchoredPosition
            + ",anchorMin=" + rectTransform.anchorMin
            + ",anchorMax=" + rectTransform.anchorMax;
    }

    private static TextMeshProUGUI FindRuntimeCaption(Transform captionAnchor)
    {
        if (captionAnchor == null)
        {
            return null;
        }

        var texts = captionAnchor.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text != null && string.Equals(text.gameObject.name, RuntimeCaptionName, StringComparison.Ordinal))
            {
                return text;
            }
        }

        return null;
    }

    private static void HideNonRuntimeCaptionTexts(Transform captionAnchor, TextMeshProUGUI runtimeCaption)
    {
        if (captionAnchor == null)
        {
            return;
        }

        var texts = captionAnchor.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text == null || ReferenceEquals(text, runtimeCaption))
            {
                continue;
            }

            text.gameObject.SetActive(false);
        }
    }

    private static void HideCaptionPlaceholderGraphics(Transform captionAnchor, TextMeshProUGUI runtimeCaption)
    {
        if (captionAnchor == null)
        {
            return;
        }

        var graphics = captionAnchor.GetComponentsInChildren<UnityEngine.UI.Graphic>(true);
        for (var i = 0; i < graphics.Length; i++)
        {
            var graphic = graphics[i];
            if (graphic == null || ReferenceEquals(graphic, runtimeCaption))
            {
                continue;
            }

            if (runtimeCaption != null && IsDescendantOf(graphic.transform, runtimeCaption.transform))
            {
                continue;
            }

            graphic.enabled = false;
        }
    }

    private static void ScheduleRetry(object screenInstance, AreaData areaData, int attempt, string source, string reason)
    {
        if (screenInstance == null || areaData == null)
        {
            return;
        }

        if (attempt >= CaptionRetryLimit)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenCaption] failed after retries source=" + source + ": " + reason);
            return;
        }

        var retryKey = GetRetryKey(screenInstance);
        if (!PendingCaptionRetries.Add(retryKey))
        {
            return;
        }

        KitchenFridgePlugin.Instance.StartCoroutine(RetryApplyKitchenCaption(screenInstance, areaData, attempt + 1, retryKey, source));
    }

    private static IEnumerator RetryApplyKitchenCaption(object screenInstance, AreaData areaData, int attempt, int retryKey, string source)
    {
        yield return new WaitForEndOfFrame();
        yield return new WaitForSeconds(0.05f);

        PendingCaptionRetries.Remove(retryKey);

        if (screenInstance == null || areaData == null)
        {
            yield break;
        }

        TryApplyKitchenCaption(screenInstance, areaData, attempt, source);
    }

    private static int GetRetryKey(object screenInstance)
    {
        return screenInstance is UnityEngine.Object unityObject
            ? unityObject.GetInstanceID()
            : screenInstance.GetHashCode();
    }

    private static void EnsureMountedKitchenLayoutFitsViewport(ContainedGridsView containedGridsView, int attempt, string source)
    {
        if (containedGridsView == null)
        {
            return;
        }

        var containedRect = containedGridsView.transform as RectTransform;
        if (containedRect == null)
        {
            return;
        }

        ResizeAncestorToFitContainedLayout(containedRect, containedRect.parent as RectTransform, "parent", attempt, source);
        ResizeAncestorToFitContainedLayout(containedRect, containedRect.parent?.parent as RectTransform, "grandparent", attempt, source);

        containedRect.anchoredPosition = Vector2.zero;
        containedRect.localScale = Vector3.one;
        containedRect.localRotation = Quaternion.identity;
        containedRect.ForceUpdateRectTransforms();
    }

    private static void ResizeAncestorToFitContainedLayout(RectTransform containedRect, RectTransform ancestorRect, string label, int attempt, string source)
    {
        if (containedRect == null || ancestorRect == null)
        {
            return;
        }

        var originalWidth = ancestorRect.rect.width;
        var originalHeight = ancestorRect.rect.height;
        var targetWidth = Mathf.Max(ancestorRect.rect.width, containedRect.rect.width);
        var targetHeight = Mathf.Max(ancestorRect.rect.height, containedRect.rect.height);

        var widthChanged = Mathf.Abs(targetWidth - originalWidth) > 0.5f;
        var heightChanged = Mathf.Abs(targetHeight - originalHeight) > 0.5f;
        if (!widthChanged && !heightChanged)
        {
            return;
        }

        ancestorRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, targetWidth);
        ancestorRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, targetHeight);

        var anchoredPosition = ancestorRect.anchoredPosition;
        if (widthChanged && Mathf.Abs(ancestorRect.anchorMin.x - ancestorRect.anchorMax.x) < 0.001f)
        {
            var widthDelta = targetWidth - originalWidth;
            if (ancestorRect.anchorMin.x <= 0.001f)
            {
                anchoredPosition.x += widthDelta * ancestorRect.pivot.x;
            }
            else if (ancestorRect.anchorMin.x >= 0.999f)
            {
                anchoredPosition.x -= widthDelta * (1f - ancestorRect.pivot.x);
            }
        }

        ancestorRect.anchoredPosition = anchoredPosition;

        var layoutElement = ancestorRect.GetComponent<UnityEngine.UI.LayoutElement>();
        if (layoutElement != null)
        {
            layoutElement.minWidth = Mathf.Max(layoutElement.minWidth, targetWidth);
            layoutElement.minHeight = Mathf.Max(layoutElement.minHeight, targetHeight);
            layoutElement.preferredWidth = Mathf.Max(layoutElement.preferredWidth, targetWidth);
            layoutElement.preferredHeight = Mathf.Max(layoutElement.preferredHeight, targetHeight);
        }

        ancestorRect.ForceUpdateRectTransforms();
        UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(ancestorRect);

        if (ancestorRect.parent is RectTransform parentRect)
        {
            parentRect.ForceUpdateRectTransforms();
            UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(parentRect);
        }
    }

    private static TextMeshProUGUI ResolveTextFromObject(object instance, Transform excludedRoot)
    {
        if (instance == null)
        {
            return null;
        }

        switch (instance)
        {
            case TextMeshProUGUI text when !IsDescendantOf(text.transform, excludedRoot):
                return text;
            case GameObject gameObject:
                return ResolveTextFromTransform(gameObject.transform, excludedRoot);
            case Transform transform:
                return ResolveTextFromTransform(transform, excludedRoot);
            case Component component:
                return ResolveTextFromTransform(component.transform, excludedRoot);
            default:
                return null;
        }
    }

    private static TextMeshProUGUI ResolveTextFromTransform(Transform root, Transform excludedRoot)
    {
        if (root == null)
        {
            return null;
        }

        var texts = root.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text != null && !IsDescendantOf(text.transform, excludedRoot))
            {
                return text;
            }
        }

        return null;
    }

    private static Transform ResolveScreenRoot(object screenInstance)
    {
        if (screenInstance is Component component)
        {
            return component.transform;
        }

        var transform = GetFieldValue<Transform>(screenInstance, "_transform")
            ?? GetFieldValue<Transform>(screenInstance, "transform");
        if (transform != null)
        {
            return transform;
        }

        var gameObject = GetFieldValue<GameObject>(screenInstance, "_gameObject")
            ?? GetFieldValue<GameObject>(screenInstance, "gameObject");
        return gameObject?.transform;
    }

    private static TextMeshProUGUI FindBestCaptionCandidate(Transform screenRoot, Transform captionAnchor, ContainedGridsView containedGridsView)
    {
        if (screenRoot == null)
        {
            return null;
        }

        TextMeshProUGUI bestCandidate = null;
        var bestScore = int.MinValue;
        var texts = screenRoot.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var candidate = texts[i];
            if (candidate == null
                || string.Equals(candidate.gameObject.name, RuntimeCaptionName, StringComparison.Ordinal)
                || IsDescendantOf(candidate.transform, captionAnchor))
            {
                continue;
            }

            var score = ScoreCaptionCandidate(candidate, containedGridsView);
            if (score <= bestScore)
            {
                continue;
            }

            bestCandidate = candidate;
            bestScore = score;
        }

        return bestCandidate;
    }

    private static int ScoreCaptionCandidate(TextMeshProUGUI candidate, ContainedGridsView containedGridsView)
    {
        if (candidate == null)
        {
            return int.MinValue;
        }

        var score = 0;
        var path = GetTransformPath(candidate.transform);

        if (path.IndexOf("caption", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score += 500;
        }

        if (path.IndexOf("header", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score += 350;
        }

        if (path.IndexOf("title", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score += 300;
        }

        if (path.IndexOf("label", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score += 100;
        }

        if (string.Equals(candidate.gameObject.name, "Text", StringComparison.OrdinalIgnoreCase))
        {
            score += 180;
        }

        if (path.IndexOf("DisabledText", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score -= 350;
        }

        if (!string.IsNullOrWhiteSpace(candidate.text))
        {
            score += 40;
        }

        if (candidate.fontSize >= 24f)
        {
            score += 25;
        }

        if (candidate.gameObject.activeInHierarchy)
        {
            score += 120;
        }
        else
        {
            score -= 150;
        }

        if (path.IndexOf("HandoverTransferItemsWindow", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            score -= 600;
        }

        if (containedGridsView != null && IsDescendantOf(candidate.transform, containedGridsView.transform))
        {
            score -= 250;
        }

        return score;
    }

    private static bool IsPreferredSourceCaption(TextMeshProUGUI candidate, Transform captionAnchor)
    {
        if (candidate == null || IsDescendantOf(candidate.transform, captionAnchor))
        {
            return false;
        }

        var path = GetTransformPath(candidate.transform);
        if (path.IndexOf("HandoverTransferItemsWindow", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return false;
        }

        if (path.IndexOf("DisabledText", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return false;
        }

        return candidate.gameObject.activeInHierarchy;
    }

    private static TextMeshProUGUI PreferFallbackSourceCaption(
        TextMeshProUGUI currentFallback,
        TextMeshProUGUI candidate,
        Transform captionAnchor,
        ContainedGridsView containedGridsView)
    {
        if (candidate == null || IsDescendantOf(candidate.transform, captionAnchor))
        {
            return currentFallback;
        }

        if (currentFallback == null)
        {
            return candidate;
        }

        return ScoreCaptionCandidate(candidate, containedGridsView) > ScoreCaptionCandidate(currentFallback, containedGridsView)
            ? candidate
            : currentFallback;
    }

    private static bool IsDescendantOf(Transform transform, Transform potentialAncestor)
    {
        if (transform == null || potentialAncestor == null)
        {
            return false;
        }

        for (var current = transform; current != null; current = current.parent)
        {
            if (ReferenceEquals(current, potentialAncestor))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetTransformPath(Transform transform)
    {
        if (transform == null)
        {
            return "<null>";
        }

        var parts = new List<string>();
        for (var current = transform; current != null; current = current.parent)
        {
            parts.Add(current.name);
        }

        parts.Reverse();
        return string.Join("/", parts);
    }

    private static Transform FindChildByName(Transform root, string targetName)
    {
        if (root == null || string.IsNullOrEmpty(targetName))
        {
            return null;
        }

        var children = root.GetComponentsInChildren<Transform>(true);
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            if (child != null && string.Equals(child.name, targetName, StringComparison.Ordinal))
            {
                return child;
            }
        }

        return null;
    }

    private static T GetFieldValue<T>(object instance, string fieldName) where T : class
    {
        if (instance == null)
        {
            return null;
        }

        for (var current = instance.GetType(); current != null; current = current.BaseType)
        {
            var field = current.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null)
            {
                continue;
            }

            return field.GetValue(instance) as T;
        }

        return null;
    }
}

internal static class ClientLocalizationHelper
{
    private static MethodInfo _localizedMethod;
    private static bool _localizedMethodMissingLogged;

    internal static string Localize(string key, string fallback)
    {
        if (string.IsNullOrEmpty(key))
        {
            return fallback ?? string.Empty;
        }

        try
        {
            var localizedMethod = ResolveLocalizedMethod();
            if (localizedMethod != null)
            {
                var localizedValue = localizedMethod.Invoke(null, new object[] { key, string.Empty }) as string;
                if (!string.IsNullOrEmpty(localizedValue) && !string.Equals(localizedValue, key, StringComparison.Ordinal))
                {
                    return localizedValue;
                }
            }
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenCaption] localization lookup failed for key " + key + ": " + ex.Message);
        }

        return fallback ?? key;
    }

    private static MethodInfo ResolveLocalizedMethod()
    {
        if (_localizedMethod != null)
        {
            return _localizedMethod;
        }

        var localizationType = typeof(Item).Assembly.GetType("GClass2348", false);
        _localizedMethod = localizationType?.GetMethod(
            "Localized",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(string) },
            null);

        if (_localizedMethod == null && !_localizedMethodMissingLogged)
        {
            _localizedMethodMissingLogged = true;
            KitchenFridgePlugin.Log.LogError("[KitchenCaption] failed to resolve EFT localization method GClass2348.Localized(string, string)");
        }

        return _localizedMethod;
    }
}

private static MethodBase FindMethodInTransferScreenHierarchy(string methodName, Func<MethodInfo, bool> predicate)
{
    for (var current = typeof(HideoutAreaTransferItemsScreen); current != null; current = current.BaseType)
    {
        foreach (var method in current.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (method.Name == methodName && predicate(method))
            {
                return method;
            }
        }
    }

    return null;
}

[HarmonyPatch(typeof(InteractionPanel), "ShowContents")]
public static class Patch_InteractionPanel_ShowContents
{
    public static void Prefix(InteractionPanel __instance)
    {
        try
        {
            var selectedArea = Patch_SelectArea.GetCurrentSelectedAreaData();
            if (selectedArea?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            KitchenInventoryStashSynchronizer.TrySyncKitchenStash(selectedArea);

            if (Patch_SelectArea.EnsureKitchenInteractionInjected(selectedArea))
            {
                KitchenFridgePlugin.LogDebug("[InteractionPanel] Kitchen fridge action ensured before ShowContents");
            }
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[InteractionPanel] ShowContents prefix failed: " + ex);
        }
    }

    public static void Postfix(InteractionPanel __instance)
    {
        try
        {
            var selectedArea = Patch_SelectArea.GetCurrentSelectedAreaData();
            if (selectedArea?.Template?.Type != EAreaType.Kitchen)
            {
                return;
            }

            KitchenInteractionPanelLayoutHelper.TryPositionKitchenInteractionPanel(__instance, "showcontents-postfix");
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[InteractionPanel] ShowContents postfix failed: " + ex);
        }
    }
}

[HarmonyPatch(typeof(ProductionPanel), "Show")]
public static class Patch_ProductionPanel_Show
{
    public static void Prefix(AreaData areaData, InventoryController inventoryController)
    {
        try
        {
            KitchenInventoryStashSynchronizer.TrySyncKitchenStash(areaData, inventoryController);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenProduction] ProductionPanel.Show prefix failed: " + ex);
        }
    }
}

internal static class KitchenInventoryStashSynchronizer
{
    internal static bool TrySyncKitchenStash(AreaData areaData, object inventoryController = null)
    {
        if (areaData?.Template?.Type != EAreaType.Kitchen)
        {
            return false;
        }

        var areaStash = Patch_SelectArea.GetAreaStashForTransferScreen(areaData);
        if (areaStash == null)
        {
            return false;
        }

        if (TrySyncIntoInventoryController(inventoryController, areaStash))
        {
            return true;
        }

        var hideoutInstance = GetHideoutInstance();
        var fallbackInventoryController = GetMemberValue(hideoutInstance, "InventoryController_0")
            ?? GetMemberValue(hideoutInstance, "InventoryController");

        return TrySyncIntoInventoryController(fallbackInventoryController, areaStash);
    }

    private static bool TrySyncIntoInventoryController(object inventoryController, object areaStash)
    {
        if (inventoryController == null || areaStash == null)
        {
            return false;
        }

        var inventory = GetMemberValue(inventoryController, "Inventory");
        var hideoutAreaStashes = GetMemberValue(inventory, "HideoutAreaStashes");
        if (hideoutAreaStashes == null)
        {
            return false;
        }

        var synced = false;
        synced |= SetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen, areaStash);
        synced |= SetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen.ToString(), areaStash);
        return synced;
    }

    private static object GetHideoutInstance()
    {
        var property = typeof(HideoutClass).GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (property != null)
        {
            return property.GetValue(null, null);
        }

        var getter = typeof(HideoutClass).GetMethod("get_Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return getter?.Invoke(null, null);
    }

    private static object GetMemberValue(object instance, string memberName)
    {
        if (instance == null)
        {
            return null;
        }

        for (var current = instance.GetType(); current != null; current = current.BaseType)
        {
            var property = current.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property != null)
            {
                return property.GetValue(instance, null);
            }

            var field = current.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                return field.GetValue(instance);
            }
        }

        return null;
    }

    private static bool SetDictionaryValue(object dictionaryObject, object key, object value)
    {
        if (dictionaryObject == null || key == null)
        {
            return false;
        }

        if (dictionaryObject is IDictionary dictionary)
        {
            var keyType = ResolveDictionaryKeyType(dictionaryObject.GetType());
            var convertedDictionaryKey = keyType != null ? ConvertValueForType(key, keyType) : key;
            if (convertedDictionaryKey == null)
            {
                return false;
            }

            dictionary[convertedDictionaryKey] = value;
            return true;
        }

        var type = dictionaryObject.GetType();
        var indexer = type.GetProperty("Item");
        if (indexer == null || !indexer.CanWrite)
        {
            return false;
        }

        var indexParameters = indexer.GetIndexParameters();
        if (indexParameters.Length != 1)
        {
            return false;
        }

        var convertedKey = ConvertValueForType(key, indexParameters[0].ParameterType);
        if (convertedKey == null)
        {
            return false;
        }

        indexer.SetValue(dictionaryObject, value, new object[] { convertedKey });
        return true;
    }

    private static Type ResolveDictionaryKeyType(Type dictionaryType)
    {
        if (dictionaryType == null)
        {
            return null;
        }

        if (dictionaryType.IsGenericType)
        {
            var genericArguments = dictionaryType.GetGenericArguments();
            if (genericArguments.Length >= 1)
            {
                return genericArguments[0];
            }
        }

        foreach (var interfaceType in dictionaryType.GetInterfaces())
        {
            if (!interfaceType.IsGenericType)
            {
                continue;
            }

            var genericDefinition = interfaceType.GetGenericTypeDefinition();
            if (genericDefinition == typeof(IDictionary<,>))
            {
                return interfaceType.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static object ConvertValueForType(object value, Type targetType)
    {
        if (value == null)
        {
            return null;
        }

        var nonNullableType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullableType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (nonNullableType.IsEnum)
            {
                if (value is string stringValue && Enum.TryParse(nonNullableType, stringValue, true, out var parsedEnum))
                {
                    return parsedEnum;
                }

                var underlyingType = Enum.GetUnderlyingType(nonNullableType);
                var convertedValue = Convert.ChangeType(value, underlyingType);
                return Enum.ToObject(nonNullableType, convertedValue);
            }

            if (nonNullableType == typeof(string))
            {
                return value.ToString();
            }

            return Convert.ChangeType(value, nonNullableType);
        }
        catch
        {
            return null;
        }
    }
}

internal static class KitchenInteractionPanelLayoutHelper
{
    private const int LayoutRetryLimit = 6;
    private const int LayoutFollowUpPasses = 4;
    private static readonly HashSet<int> PendingLayoutRetries = new();
    private static readonly HashSet<int> PendingLayoutFollowUps = new();
    private static readonly HashSet<string> LoggedLayoutStates = new(StringComparer.Ordinal);

    internal static void TryPositionKitchenInteractionPanel(InteractionPanel interactionPanel, string source)
    {
        TryPositionKitchenInteractionPanel(interactionPanel, 0, source);
    }

    private static void TryPositionKitchenInteractionPanel(InteractionPanel interactionPanel, int attempt, string source)
    {
        if (interactionPanel == null)
        {
            return;
        }

        try
        {
            var panelTransform = interactionPanel.transform;
            var searchRoot = GetSearchRoot(panelTransform);
            var bonusesPanel = FindPanelTransform(searchRoot, "EFT.Hideout.BonusesPanel", "BonusesPanel");
            var productionPanel = FindPanelTransform(searchRoot, "EFT.Hideout.ProductionPanel", "ProductionPanel");

            if (bonusesPanel == null || productionPanel == null)
            {
                ScheduleRetry(interactionPanel, attempt, source, "required panel missing bonuses=" + (bonusesPanel != null) + " production=" + (productionPanel != null));
                return;
            }

            var targetParent = FindLowestCommonParent(bonusesPanel, productionPanel);
            if (targetParent == null)
            {
                ScheduleRetry(interactionPanel, attempt, source, "common parent missing");
                return;
            }

            var bonusesSlot = GetDirectChildUnderAncestor(bonusesPanel, targetParent);
            var productionSlot = GetDirectChildUnderAncestor(productionPanel, targetParent);
            if (bonusesSlot == null || productionSlot == null)
            {
                ScheduleRetry(interactionPanel, attempt, source, "panel slot missing");
                return;
            }

            PendingLayoutRetries.Remove(GetRetryKey(interactionPanel));

            if (!ReferenceEquals(panelTransform.parent, targetParent))
            {
                panelTransform.SetParent(targetParent, false);
            }

            var targetIndex = bonusesSlot.GetSiblingIndex() + 1;
            panelTransform.SetSiblingIndex(targetIndex);

            if (panelTransform is RectTransform panelRect)
            {
                panelRect.localScale = Vector3.one;
                panelRect.localRotation = Quaternion.identity;
                PositionPanelBetweenTargets(panelRect, bonusesSlot as RectTransform, productionSlot as RectTransform, targetParent as RectTransform);
                NormalizeKitchenInteractionPanelContent(panelRect);
                TryCenterKitchenActionButton(panelRect);
            }

            RebuildLayout(targetParent);
            LogLayoutSuccess(interactionPanel, source, attempt, bonusesSlot, panelTransform, productionSlot, targetParent);
            EnsureFollowUpPositioning(interactionPanel, source, attempt);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenInteractionLayout] apply failed: " + ex);
        }
    }

    private static void ScheduleRetry(InteractionPanel interactionPanel, int attempt, string source, string reason)
    {
        if (interactionPanel == null)
        {
            return;
        }

        if (attempt >= LayoutRetryLimit)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenInteractionLayout] failed after retries source=" + source + ": " + reason);
            return;
        }

        var retryKey = GetRetryKey(interactionPanel);
        if (!PendingLayoutRetries.Add(retryKey))
        {
            return;
        }

        KitchenFridgePlugin.LogDebug("[KitchenInteractionLayout] retry source=" + source + " attempt=" + attempt + " reason=" + reason);
        KitchenFridgePlugin.Instance.StartCoroutine(RetryPositionKitchenInteractionPanel(interactionPanel, attempt + 1, retryKey, source));
    }

    private static IEnumerator RetryPositionKitchenInteractionPanel(InteractionPanel interactionPanel, int attempt, int retryKey, string source)
    {
        yield return new WaitForEndOfFrame();
        yield return new WaitForSeconds(0.05f);

        PendingLayoutRetries.Remove(retryKey);

        if (interactionPanel == null)
        {
            yield break;
        }

        TryPositionKitchenInteractionPanel(interactionPanel, attempt, source);
    }

    private static int GetRetryKey(InteractionPanel interactionPanel)
    {
        return interactionPanel.GetInstanceID();
    }

    private static void EnsureFollowUpPositioning(InteractionPanel interactionPanel, string source, int attempt)
    {
        if (interactionPanel == null || attempt != 0)
        {
            return;
        }

        var retryKey = GetRetryKey(interactionPanel);
        if (!PendingLayoutFollowUps.Add(retryKey))
        {
            return;
        }

        KitchenFridgePlugin.Instance.StartCoroutine(ReinforceKitchenInteractionPanelPosition(interactionPanel, source, retryKey));
    }

    private static IEnumerator ReinforceKitchenInteractionPanelPosition(InteractionPanel interactionPanel, string source, int retryKey)
    {
        for (var pass = 1; pass <= LayoutFollowUpPasses; pass++)
        {
            yield return new WaitForEndOfFrame();
            yield return new WaitForSeconds(0.05f);

            if (interactionPanel == null)
            {
                PendingLayoutFollowUps.Remove(retryKey);
                yield break;
            }

            TryPositionKitchenInteractionPanel(interactionPanel, pass, source + "-followup");
        }

        PendingLayoutFollowUps.Remove(retryKey);
    }

    private static Transform GetSearchRoot(Transform transform)
    {
        var current = transform;
        while (current?.parent != null)
        {
            current = current.parent;
        }

        return current;
    }

    private static Transform FindPanelTransform(Transform searchRoot, string typeFullName, string transformName)
    {
        if (searchRoot == null)
        {
            return null;
        }

        var components = searchRoot.GetComponentsInChildren<Component>(true);
        for (var i = 0; i < components.Length; i++)
        {
            var component = components[i];
            if (component == null)
            {
                continue;
            }

            var componentType = component.GetType();
            if (string.Equals(componentType.FullName, typeFullName, StringComparison.Ordinal)
                || string.Equals(componentType.Name, transformName, StringComparison.Ordinal)
                || string.Equals(component.transform.name, transformName, StringComparison.Ordinal))
            {
                return component.transform;
            }
        }

        return null;
    }

    private static Transform FindLowestCommonParent(Transform first, Transform second)
    {
        if (first == null || second == null)
        {
            return null;
        }

        var ancestors = new HashSet<Transform>();
        for (var current = first; current != null; current = current.parent)
        {
            ancestors.Add(current);
        }

        for (var current = second; current != null; current = current.parent)
        {
            if (ancestors.Contains(current))
            {
                return current;
            }
        }

        return null;
    }

    private static Transform GetDirectChildUnderAncestor(Transform target, Transform ancestor)
    {
        if (target == null || ancestor == null)
        {
            return null;
        }

        var child = target;
        while (child.parent != null && !ReferenceEquals(child.parent, ancestor))
        {
            child = child.parent;
        }

        return child.parent == null ? null : child;
    }

    private static void RebuildLayout(Transform targetParent)
    {
        if (targetParent is RectTransform targetRect)
        {
            UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(targetRect);
        }
    }

    private static void PositionPanelBetweenTargets(
        RectTransform panelRect,
        RectTransform bonusesRect,
        RectTransform productionRect,
        RectTransform targetParent)
    {
        if (panelRect == null || bonusesRect == null || productionRect == null || targetParent == null)
        {
            return;
        }

        var bonusesBottom = GetRectEdgeMidpoint(bonusesRect, targetParent, false);
        var productionTop = GetRectEdgeMidpoint(productionRect, targetParent, true);
        var bonusesCenter = GetRectCenter(bonusesRect, targetParent);
        var productionCenter = GetRectCenter(productionRect, targetParent);
        var targetLocalPosition = (bonusesBottom + productionTop) * 0.5f;
        var targetWorldPosition = targetParent.TransformPoint(targetLocalPosition);

        targetLocalPosition.x = (bonusesCenter.x + productionCenter.x) * 0.5f;
        targetWorldPosition.x = targetParent.TransformPoint(new Vector3(targetLocalPosition.x, targetLocalPosition.y, targetLocalPosition.z)).x;

        panelRect.position = new Vector3(targetWorldPosition.x, targetWorldPosition.y, panelRect.position.z);
        panelRect.ForceUpdateRectTransforms();
    }

    private static void TryCenterKitchenActionButton(RectTransform panelRect)
    {
        if (panelRect == null)
        {
            return;
        }

        var buttonRect = FindKitchenActionButtonRect(panelRect);
        if (buttonRect == null)
        {
            return;
        }

        buttonRect.anchorMin = new Vector2(0.5f, 0.5f);
        buttonRect.anchorMax = new Vector2(0.5f, 0.5f);
        buttonRect.pivot = new Vector2(0.5f, 0.5f);
        buttonRect.anchoredPosition = Vector2.zero;
        buttonRect.localScale = Vector3.one;
        buttonRect.localRotation = Quaternion.identity;
        CenterChildTexts(buttonRect);
        buttonRect.ForceUpdateRectTransforms();
    }

    private static void NormalizeKitchenInteractionPanelContent(RectTransform panelRect)
    {
        if (panelRect == null)
        {
            return;
        }

        NormalizeTopLevelChildren(panelRect);
        NormalizeLayoutGroups(panelRect);
        NormalizeTexts(panelRect);
        panelRect.ForceUpdateRectTransforms();
    }

    private static void NormalizeTopLevelChildren(RectTransform panelRect)
    {
        for (var i = 0; i < panelRect.childCount; i++)
        {
            if (panelRect.GetChild(i) is not RectTransform childRect)
            {
                continue;
            }

            childRect.anchorMin = new Vector2(0.5f, childRect.anchorMin.y);
            childRect.anchorMax = new Vector2(0.5f, childRect.anchorMax.y);
            childRect.pivot = new Vector2(0.5f, childRect.pivot.y);
            childRect.anchoredPosition = new Vector2(0f, childRect.anchoredPosition.y);
            childRect.localScale = Vector3.one;
            childRect.localRotation = Quaternion.identity;
        }
    }

    private static void NormalizeLayoutGroups(RectTransform panelRect)
    {
        var layoutGroups = panelRect.GetComponentsInChildren<UnityEngine.UI.HorizontalOrVerticalLayoutGroup>(true);
        for (var i = 0; i < layoutGroups.Length; i++)
        {
            var layoutGroup = layoutGroups[i];
            if (layoutGroup == null)
            {
                continue;
            }

            var childAlignmentProperty = layoutGroup.GetType().GetProperty("childAlignment", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (childAlignmentProperty?.CanWrite == true)
            {
                childAlignmentProperty.SetValue(layoutGroup, Enum.ToObject(childAlignmentProperty.PropertyType, 1));
            }
        }
    }

    private static void NormalizeTexts(RectTransform panelRect)
    {
        var texts = panelRect.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text == null)
            {
                continue;
            }

            text.text = NormalizeColon(text.text);
            text.alignment = ResolveCenteredAlignment(text.alignment);

            if (text.rectTransform != null)
            {
                text.rectTransform.anchorMin = new Vector2(0.5f, text.rectTransform.anchorMin.y);
                text.rectTransform.anchorMax = new Vector2(0.5f, text.rectTransform.anchorMax.y);
                text.rectTransform.pivot = new Vector2(0.5f, text.rectTransform.pivot.y);
                text.rectTransform.anchoredPosition = new Vector2(0f, text.rectTransform.anchoredPosition.y);
            }
        }
    }

    private static void CenterChildTexts(RectTransform rootRect)
    {
        if (rootRect == null)
        {
            return;
        }

        var texts = rootRect.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text == null)
            {
                continue;
            }

            text.text = NormalizeColon(text.text);
            text.alignment = ResolveCenteredAlignment(text.alignment);
        }
    }

    private static string NormalizeColon(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf(':') < 0)
        {
            return text;
        }

        return text.Replace(":", "：");
    }

    private static TextAlignmentOptions ResolveCenteredAlignment(TextAlignmentOptions currentAlignment)
    {
        var alignmentValue = (int)currentAlignment;
        var verticalMask = alignmentValue & 0xFF00;
        if (verticalMask == 0)
        {
            verticalMask = (int)TextAlignmentOptions.Midline;
        }

        return (TextAlignmentOptions)(verticalMask | (int)TextAlignmentOptions.Center);
    }

    private static RectTransform FindKitchenActionButtonRect(RectTransform panelRect)
    {
        if (panelRect == null)
        {
            return null;
        }

        var expectedTexts = new HashSet<string>(StringComparer.Ordinal)
        {
            ClientLocalizationHelper.Localize("FridgeStash/Hideout/KitchenFridge", "Fridge"),
            "FridgeStash/Hideout/KitchenFridge",
            "冰箱",
            "Fridge"
        };

        var texts = panelRect.GetComponentsInChildren<TextMeshProUGUI>(true);
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            if (text == null || string.IsNullOrWhiteSpace(text.text) || !expectedTexts.Contains(text.text.Trim()))
            {
                continue;
            }

            var button = text.GetComponentInParent<UnityEngine.UI.Button>(true);
            if (button != null && button.transform is RectTransform buttonRect)
            {
                return buttonRect;
            }
        }

        var buttons = panelRect.GetComponentsInChildren<UnityEngine.UI.Button>(true);
        if (buttons.Length == 1 && buttons[0].transform is RectTransform fallbackRect)
        {
            return fallbackRect;
        }

        return null;
    }

    private static Vector3 GetRectCenter(RectTransform rectTransform, RectTransform relativeTo)
    {
        var corners = new Vector3[4];
        rectTransform.GetWorldCorners(corners);
        var worldCenter = (corners[0] + corners[2]) * 0.5f;
        return relativeTo.InverseTransformPoint(worldCenter);
    }

    private static Vector3 GetRectEdgeMidpoint(RectTransform rectTransform, RectTransform relativeTo, bool topEdge)
    {
        var corners = new Vector3[4];
        rectTransform.GetWorldCorners(corners);
        var firstCorner = topEdge ? corners[1] : corners[0];
        var secondCorner = topEdge ? corners[2] : corners[3];
        var worldMidpoint = (firstCorner + secondCorner) * 0.5f;
        return relativeTo.InverseTransformPoint(worldMidpoint);
    }

    private static void LogLayoutSuccess(
        InteractionPanel interactionPanel,
        string source,
        int attempt,
        Transform bonusesSlot,
        Transform panelTransform,
        Transform productionSlot,
        Transform targetParent)
    {
        var logKey = interactionPanel.GetInstanceID() + ":" + source + ":" + attempt;
        if (!LoggedLayoutStates.Add(logKey))
        {
            return;
        }

        var bonusesRect = bonusesSlot as RectTransform;
        var panelRect = panelTransform as RectTransform;
        var productionRect = productionSlot as RectTransform;

        KitchenFridgePlugin.LogDebug(
            "[KitchenInteractionLayout] applied source=" + source
            + " attempt=" + attempt
            + " bonusesPath=" + GetTransformPath(bonusesSlot)
            + " panelPath=" + GetTransformPath(panelTransform)
            + " productionPath=" + GetTransformPath(productionSlot)
            + " parentPath=" + GetTransformPath(targetParent)
            + " panelIndex=" + panelTransform.GetSiblingIndex()
            + " bonusesRect=" + DescribeRectTransform(bonusesRect)
            + " panelRect=" + DescribeRectTransform(panelRect)
            + " productionRect=" + DescribeRectTransform(productionRect));
    }

    private static string DescribeRectTransform(RectTransform rectTransform)
    {
        if (rectTransform == null)
        {
            return "<null>";
        }

        var rect = rectTransform.rect;
        return "size=" + rect.width.ToString("0.##") + "x" + rect.height.ToString("0.##")
            + ",anchored=" + rectTransform.anchoredPosition
            + ",local=" + rectTransform.localPosition;
    }

    private static string GetTransformPath(Transform transform)
    {
        if (transform == null)
        {
            return "<null>";
        }

        var parts = new List<string>();
        for (var current = transform; current != null; current = current.parent)
        {
            parts.Add(current.name);
        }

        parts.Reverse();
        return string.Join("/", parts);
    }
}

[HarmonyPatch(typeof(HideoutClass), "ShowAreaItemsTransferScreen")]
public static class Patch_HideoutClass_ShowAreaItemsTransferScreen
{
    public static void Prefix(object __instance, EAreaType areaType)
    {
        try
        {
            var inventoryController = GetMemberValue(__instance, "InventoryController_0");
            var inventory = GetMemberValue(inventoryController, "Inventory");
            var hideoutAreaStashes = GetMemberValue(inventory, "HideoutAreaStashes");
            var stashBefore = TryGetDictionaryValue(hideoutAreaStashes, areaType);

            KitchenFridgePlugin.LogDebug(
                "[HideoutTransferEntry] area=" + areaType
                + " inventoryStashBefore=" + (stashBefore?.GetType().FullName ?? "null"));

            if (areaType != EAreaType.Kitchen)
            {
                return;
            }

            var kitchenAreaData = ResolveKitchenAreaData(__instance);
            var areaStash = Patch_SelectArea.GetAreaStashForTransferScreen(kitchenAreaData);

            KitchenFridgePlugin.LogDebug(
                "[HideoutTransferEntry] kitchenArea=" + (kitchenAreaData?.Template?.Type.ToString() ?? "null")
                + " areaStash=" + (areaStash?.GetType().FullName ?? "null"));

            if (hideoutAreaStashes == null || areaStash == null)
            {
                return;
            }

            if (SetDictionaryValue(hideoutAreaStashes, areaType, areaStash))
            {
                var stashAfter = TryGetDictionaryValue(hideoutAreaStashes, areaType);
                KitchenFridgePlugin.LogDebug(
                    "[HideoutTransferEntry] Kitchen stash synced into inventory dictionary, after="
                    + (stashAfter?.GetType().FullName ?? "null"));
            }
            else
            {
                KitchenFridgePlugin.LogDebug("[HideoutTransferEntry] failed to sync Kitchen stash into inventory dictionary");
            }
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[HideoutTransferEntry] prefix failed: " + ex);
        }
    }

    private static AreaData ResolveKitchenAreaData(object hideoutInstance)
    {
        var selectedArea = Patch_SelectArea.GetCurrentSelectedAreaData();
        if (selectedArea?.Template?.Type == EAreaType.Kitchen)
        {
            return selectedArea;
        }

        var areaDatas = GetMemberValue(hideoutInstance, "AreaDatas") as System.Collections.IEnumerable;
        if (areaDatas != null)
        {
            foreach (var areaDataObject in areaDatas)
            {
                if (areaDataObject is AreaData areaData && areaData.Template?.Type == EAreaType.Kitchen)
                {
                    return areaData;
                }
            }
        }

        var areaDataMap = GetMemberValue(hideoutInstance, "Dictionary_0");
        var mappedArea = TryGetDictionaryValue(areaDataMap, EAreaType.Kitchen) as AreaData;
        return mappedArea;
    }

    private static object GetMemberValue(object instance, string memberName)
    {
        if (instance == null)
        {
            return null;
        }

        var type = instance.GetType();
        var property = type.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (property != null)
        {
            return property.GetValue(instance, null);
        }

        var field = type.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null)
        {
            return field.GetValue(instance);
        }

        return null;
    }

    private static object TryGetDictionaryValue(object dictionaryObject, object key)
    {
        if (dictionaryObject == null || key == null)
        {
            return null;
        }

        var type = dictionaryObject.GetType();
        var tryGetValueMethod = type.GetMethod("TryGetValue");
        if (tryGetValueMethod == null)
        {
            return null;
        }

        var parameters = tryGetValueMethod.GetParameters();
        if (parameters.Length != 2)
        {
            return null;
        }

        var convertedKey = ConvertValueForType(key, parameters[0].ParameterType);
        if (convertedKey == null)
        {
            return null;
        }

        var args = new object[] { convertedKey, null };
        var success = (bool)tryGetValueMethod.Invoke(dictionaryObject, args);
        return success ? args[1] : null;
    }

    private static bool SetDictionaryValue(object dictionaryObject, object key, object value)
    {
        if (dictionaryObject == null || key == null)
        {
            return false;
        }

        if (dictionaryObject is System.Collections.IDictionary dictionary)
        {
            dictionary[key] = value;
            return true;
        }

        var type = dictionaryObject.GetType();
        var indexer = type.GetProperty("Item");
        if (indexer == null || !indexer.CanWrite)
        {
            return false;
        }

        var indexParameters = indexer.GetIndexParameters();
        if (indexParameters.Length != 1)
        {
            return false;
        }

        var convertedKey = ConvertValueForType(key, indexParameters[0].ParameterType);
        if (convertedKey == null)
        {
            return false;
        }

        indexer.SetValue(dictionaryObject, value, new object[] { convertedKey });
        return true;
    }

    private static object ConvertValueForType(object value, Type targetType)
    {
        if (value == null)
        {
            return null;
        }

        var nonNullableType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullableType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (nonNullableType.IsEnum)
            {
                var underlyingType = Enum.GetUnderlyingType(nonNullableType);
                var convertedValue = Convert.ChangeType(value, underlyingType);
                return Enum.ToObject(nonNullableType, convertedValue);
            }

            return Convert.ChangeType(value, nonNullableType);
        }
        catch
        {
            return null;
        }
    }
}


[HarmonyPatch(typeof(HideoutClass), "get_AllStashItems")]
public static class Patch_HideoutClass_AllStashItems
{
    public static void Postfix(object __instance, ref IEnumerable<Item> __result)
    {
        try
        {
            __result = KitchenProductionItemsAugmenter.AppendKitchenItems(__instance, __result);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenProduction] failed to augment AllStashItems: " + ex);
        }
    }
}

[HarmonyPatch(typeof(EFT.UI.Ragfair.HandoverExchangeableItemsWindow), "Show")]
public static class Patch_HandoverExchangeableItemsWindow_Show
{
    public static void Postfix(object __instance)
    {
        try
        {
            var addedCount = KitchenProductionItemsAugmenter.AppendKitchenItemsToWindowList(__instance, "list_2");
            if (addedCount <= 0)
            {
                return;
            }

            RefreshWindowItems(__instance);
            KitchenFridgePlugin.LogDebug("[KitchenHandover] appended " + addedCount + " fridge item(s) into HandoverExchangeableItemsWindow");
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenHandover] failed to augment HandoverExchangeableItemsWindow: " + ex);
        }
    }

    private static void RefreshWindowItems(object window)
    {
        if (window == null)
        {
            return;
        }

        var listField = window.GetType().GetField("list_2", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var items = listField?.GetValue(window) as IEnumerable<Item>;
        if (items == null)
        {
            return;
        }

        MethodInfo updateItemsMethod = null;
        for (var current = window.GetType(); current != null; current = current.BaseType)
        {
            updateItemsMethod = current.GetMethod(
                "UpdateItems",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(IEnumerable<Item>) },
                null);

            if (updateItemsMethod != null)
            {
                break;
            }
        }

        updateItemsMethod?.Invoke(window, new object[] { items });
    }
}

[HarmonyPatch(typeof(HandoverHideoutAreaStashItemsWindow), "GetItemsToHandover")]
public static class Patch_HandoverHideoutAreaStashItemsWindow_GetItemsToHandover
{
    public static void Postfix(ref IEnumerable<Item> __result)
    {
        try
        {
            __result = KitchenProductionItemsAugmenter.AppendKitchenItems(null, __result);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenHandover] failed to augment HandoverHideoutAreaStashItemsWindow items: " + ex);
        }
    }
}

[HarmonyPatch]
public static class Patch_HideoutClass_CollectRequirementItems
{
    public static MethodBase TargetMethod()
    {
        return typeof(HideoutClass).GetMethod(
            "method_40",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(List<Item>), typeof(ItemRequirement) },
            null);
    }

    public static void Postfix(object __instance, List<Item> __0, ItemRequirement __1)
    {
        try
        {
            KitchenProductionItemsAugmenter.AppendKitchenRequirementItemsInPlace(__0, __1, __instance);
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[KitchenProduction] failed to augment requirement candidates: " + ex);
        }
    }
}

internal static class KitchenProductionItemsAugmenter
{
    private static MethodInfo _getNotMergedItemsMethod;
    private static MethodInfo _isSuitableItemMethod;
    private static bool _missingGetNotMergedItemsLogged;
    private static bool _augmentationLogged;

    internal static IEnumerable<Item> AppendKitchenItems(object hideoutInstance, IEnumerable<Item> sourceItems)
    {
        var areaStash = ResolveKitchenAreaStash(hideoutInstance);

        if (areaStash == null)
        {
            return sourceItems;
        }

        var fridgeItems = GetNotMergedItems(areaStash);
        if (fridgeItems == null)
        {
            return sourceItems;
        }

        var result = new List<Item>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        AppendUniqueItems(result, seenIds, sourceItems, null);
        var addedCount = AppendUniqueItems(result, seenIds, fridgeItems, areaStash);

        if (addedCount > 0 && !_augmentationLogged)
        {
            _augmentationLogged = true;
            KitchenFridgePlugin.LogDebug("[KitchenProduction] appended " + addedCount + " fridge item(s) into HideoutClass.AllStashItems");
        }

        return result;
    }

    internal static int AppendKitchenItemsToWindowList(object window, string listMemberName)
    {
        var items = GetMemberValue(window, listMemberName) as List<Item>;
        if (items == null)
        {
            return 0;
        }

        return AppendKitchenItemsInPlace(items, null);
    }

    internal static int AppendKitchenItemsInPlace(List<Item> destination, object hideoutInstance)
    {
        if (destination == null)
        {
            return 0;
        }

        var areaStash = ResolveKitchenAreaStash(hideoutInstance);
        if (areaStash == null)
        {
            return 0;
        }

        var fridgeItems = GetNotMergedItems(areaStash);
        if (fridgeItems == null)
        {
            return 0;
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        AppendExistingItemIds(seenIds, destination);
        return AppendUniqueItems(destination, seenIds, fridgeItems, areaStash);
    }

    internal static int AppendKitchenRequirementItemsInPlace(List<Item> destination, ItemRequirement requirement, object hideoutInstance)
    {
        if (destination == null || requirement == null)
        {
            return 0;
        }

        var areaStash = ResolveKitchenAreaStash(hideoutInstance);
        if (areaStash == null)
        {
            return 0;
        }

        var fridgeItems = GetNotMergedItems(areaStash);
        if (fridgeItems == null)
        {
            return 0;
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        AppendExistingItemIds(seenIds, destination);

        var addedCount = 0;
        foreach (var item in fridgeItems)
        {
            if (item == null || IsSameItem(item, areaStash) || !IsRequirementSuitableItem(requirement, item))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.Id) && !seenIds.Add(item.Id))
            {
                continue;
            }

            destination.Add(item);
            addedCount++;
        }

        return addedCount;
    }

    private static Item ResolveKitchenAreaStash(object hideoutInstance)
    {
        var selectedArea = Patch_SelectArea.GetCurrentSelectedAreaData();
        if (selectedArea?.Template?.Type != EAreaType.Kitchen)
        {
            return null;
        }

        var areaStash = Patch_SelectArea.GetAreaStashForTransferScreen(selectedArea) as Item;
        if (areaStash != null)
        {
            return areaStash;
        }

        return ResolveKitchenAreaStashFromHideout(hideoutInstance);
    }

    private static Item ResolveKitchenAreaStashFromHideout(object hideoutInstance)
    {
        var inventoryController = GetMemberValue(hideoutInstance, "InventoryController_0")
            ?? GetMemberValue(hideoutInstance, "InventoryController");
        var selectedArea = Patch_SelectArea.GetCurrentSelectedAreaData();
        KitchenInventoryStashSynchronizer.TrySyncKitchenStash(selectedArea, inventoryController);
        var inventory = GetMemberValue(inventoryController, "Inventory");
        var hideoutAreaStashes = GetMemberValue(inventory, "HideoutAreaStashes");

        return TryGetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen) as Item;
    }

    private static IEnumerable<Item> GetNotMergedItems(Item areaStash)
    {
        var method = ResolveGetNotMergedItemsMethod();
        if (method == null)
        {
            return null;
        }

        return method.Invoke(null, new object[] { areaStash }) as IEnumerable<Item>;
    }

    private static bool IsRequirementSuitableItem(ItemRequirement requirement, Item item)
    {
        if (requirement == null || item == null)
        {
            return false;
        }

        var method = ResolveIsSuitableItemMethod(requirement.GetType());
        if (method == null)
        {
            return false;
        }

        try
        {
            return method.Invoke(requirement, new object[] { item }) as bool? == true;
        }
        catch
        {
            return false;
        }
    }

    private static MethodInfo ResolveIsSuitableItemMethod(Type requirementType)
    {
        if (_isSuitableItemMethod != null)
        {
            return _isSuitableItemMethod;
        }

        _isSuitableItemMethod = requirementType?.GetMethod(
            "IsSuitableItem",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(Item) },
            null);

        return _isSuitableItemMethod;
    }

    private static MethodInfo ResolveGetNotMergedItemsMethod()
    {
        if (_getNotMergedItemsMethod != null)
        {
            return _getNotMergedItemsMethod;
        }

        var assembly = typeof(Item).Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = Array.FindAll(ex.Types, type => type != null);
        }

        for (var i = 0; i < types.Length; i++)
        {
            var type = types[i];
            if (type == null)
            {
                continue;
            }

            var method = type.GetMethod("GetNotMergedItems", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (method == null)
            {
                continue;
            }

            var parameters = method.GetParameters();
            if (parameters.Length != 1 || !parameters[0].ParameterType.IsAssignableFrom(typeof(Item)))
            {
                continue;
            }

            _getNotMergedItemsMethod = method;
            return _getNotMergedItemsMethod;
        }

        if (!_missingGetNotMergedItemsLogged)
        {
            _missingGetNotMergedItemsLogged = true;
            KitchenFridgePlugin.Log.LogError("[KitchenProduction] failed to locate GetNotMergedItems method");
        }

        return null;
    }

    private static void AppendExistingItemIds(HashSet<string> seenIds, IEnumerable<Item> items)
    {
        if (seenIds == null || items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item == null || string.IsNullOrEmpty(item.Id))
            {
                continue;
            }

            seenIds.Add(item.Id);
        }
    }

    private static int AppendUniqueItems(List<Item> destination, HashSet<string> seenIds, IEnumerable<Item> items, Item rootToSkip)
    {
        if (items == null)
        {
            return 0;
        }

        var addedCount = 0;
        foreach (var item in items)
        {
            if (item == null)
            {
                continue;
            }

            if (rootToSkip != null && IsSameItem(item, rootToSkip))
            {
                continue;
            }

            var itemId = item.Id;
            if (!string.IsNullOrEmpty(itemId))
            {
                if (!seenIds.Add(itemId))
                {
                    continue;
                }
            }

            destination.Add(item);
            addedCount++;
        }

        return addedCount;
    }

    private static bool IsSameItem(Item left, Item right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left != null
            && right != null
            && !string.IsNullOrEmpty(left.Id)
            && string.Equals(left.Id, right.Id, StringComparison.Ordinal);
    }

    private static object GetMemberValue(object instance, string memberName)
    {
        if (instance == null)
        {
            return null;
        }

        for (var current = instance.GetType(); current != null; current = current.BaseType)
        {
            var property = current.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property != null)
            {
                return property.GetValue(instance, null);
            }

            var field = current.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                return field.GetValue(instance);
            }
        }

        return null;
    }

    private static object TryGetDictionaryValue(object dictionaryObject, object key)
    {
        if (dictionaryObject == null || key == null)
        {
            return null;
        }

        if (dictionaryObject is IDictionary dictionary)
        {
            return dictionary.Contains(key) ? dictionary[key] : null;
        }

        var type = dictionaryObject.GetType();
        var tryGetValueMethod = type.GetMethod("TryGetValue");
        if (tryGetValueMethod == null)
        {
            return null;
        }

        var parameters = tryGetValueMethod.GetParameters();
        if (parameters.Length != 2)
        {
            return null;
        }

        var convertedKey = ConvertValueForType(key, parameters[0].ParameterType);
        if (convertedKey == null)
        {
            return null;
        }

        var args = new object[] { convertedKey, null };
        var success = (bool)tryGetValueMethod.Invoke(dictionaryObject, args);
        return success ? args[1] : null;
    }

    private static object ConvertValueForType(object value, Type targetType)
    {
        if (value == null)
        {
            return null;
        }

        var nonNullableType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullableType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (nonNullableType.IsEnum)
            {
                var underlyingType = Enum.GetUnderlyingType(nonNullableType);
                var convertedValue = Convert.ChangeType(value, underlyingType);
                return Enum.ToObject(nonNullableType, convertedValue);
            }

            return Convert.ChangeType(value, nonNullableType);
        }
        catch
        {
            return null;
        }
    }
}


[HarmonyPatch]
public static class Patch_GetActionsClass_TransferItemsAction
{
    public static MethodBase TargetMethod()
    {
        var closureType = typeof(AreaData).Assembly.GetType("GetActionsClass+Class1762", false);
        return closureType?.GetMethod("method_0", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    public static void Prefix(object __instance)
    {
        try
        {
            var hideoutArea = GetFieldValue(__instance, "hideoutArea") as AreaData;
            var areaType = hideoutArea?.Template?.Type ?? EAreaType.NotSet;
            var areaStash = Patch_SelectArea.GetAreaStashForTransferScreen(hideoutArea);

            KitchenFridgePlugin.LogDebug(
                "[TransferAction] invoked area=" + areaType
                + " areaStash=" + (areaStash?.GetType().FullName ?? "null"));

            if (areaType != EAreaType.Kitchen)
            {
                return;
            }

            var hideoutInstance = GetHideoutInstance();
            var inventoryController = GetMemberValue(hideoutInstance, "InventoryController_0");
            var inventory = GetMemberValue(inventoryController, "Inventory");
            var hideoutAreaStashes = GetMemberValue(inventory, "HideoutAreaStashes");
            var stashBefore = TryGetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen);

            KitchenFridgePlugin.LogDebug(
                "[TransferAction] inventoryKitchenBefore=" + (stashBefore?.GetType().FullName ?? "null"));

            if (hideoutAreaStashes != null && areaStash != null && SetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen, areaStash))
            {
                var stashAfter = TryGetDictionaryValue(hideoutAreaStashes, EAreaType.Kitchen);
                KitchenFridgePlugin.LogDebug(
                    "[TransferAction] inventoryKitchenAfter=" + (stashAfter?.GetType().FullName ?? "null"));
            }
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferAction] prefix failed: " + ex);
        }
    }

    public static void Postfix(object __instance)
    {
        try
        {
            var hideoutArea = GetFieldValue(__instance, "hideoutArea") as AreaData;
            KitchenFridgePlugin.LogDebug("[TransferAction] completed area=" + (hideoutArea?.Template?.Type.ToString() ?? "null"));
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("[TransferAction] postfix failed: " + ex);
        }
    }

    private static object GetHideoutInstance()
    {
        var property = typeof(HideoutClass).GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (property != null)
        {
            return property.GetValue(null, null);
        }

        var getter = typeof(HideoutClass).GetMethod("get_Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return getter?.Invoke(null, null);
    }

    private static object GetFieldValue(object instance, string fieldName)
    {
        if (instance == null)
        {
            return null;
        }

        for (var current = instance.GetType(); current != null; current = current.BaseType)
        {
            var field = current.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                return field.GetValue(instance);
            }
        }

        return null;
    }

    private static object GetMemberValue(object instance, string memberName)
    {
        if (instance == null)
        {
            return null;
        }

        var type = instance.GetType();
        var property = type.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (property != null)
        {
            return property.GetValue(instance, null);
        }

        var field = type.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null)
        {
            return field.GetValue(instance);
        }

        return null;
    }

    private static object TryGetDictionaryValue(object dictionaryObject, object key)
    {
        if (dictionaryObject == null || key == null)
        {
            return null;
        }

        var type = dictionaryObject.GetType();
        var tryGetValueMethod = type.GetMethod("TryGetValue");
        if (tryGetValueMethod == null)
        {
            return null;
        }

        var parameters = tryGetValueMethod.GetParameters();
        if (parameters.Length != 2)
        {
            return null;
        }

        var convertedKey = ConvertValueForType(key, parameters[0].ParameterType);
        if (convertedKey == null)
        {
            return null;
        }

        var args = new object[] { convertedKey, null };
        var success = (bool)tryGetValueMethod.Invoke(dictionaryObject, args);
        return success ? args[1] : null;
    }

    private static bool SetDictionaryValue(object dictionaryObject, object key, object value)
    {
        if (dictionaryObject == null || key == null)
        {
            return false;
        }

        if (dictionaryObject is System.Collections.IDictionary dictionary)
        {
            dictionary[key] = value;
            return true;
        }

        var type = dictionaryObject.GetType();
        var indexer = type.GetProperty("Item");
        if (indexer == null || !indexer.CanWrite)
        {
            return false;
        }

        var indexParameters = indexer.GetIndexParameters();
        if (indexParameters.Length != 1)
        {
            return false;
        }

        var convertedKey = ConvertValueForType(key, indexParameters[0].ParameterType);
        if (convertedKey == null)
        {
            return false;
        }

        indexer.SetValue(dictionaryObject, value, new object[] { convertedKey });
        return true;
    }

    private static object ConvertValueForType(object value, Type targetType)
    {
        if (value == null)
        {
            return null;
        }

        var nonNullableType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullableType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (nonNullableType.IsEnum)
            {
                var underlyingType = Enum.GetUnderlyingType(nonNullableType);
                var convertedValue = Convert.ChangeType(value, underlyingType);
                return Enum.ToObject(nonNullableType, convertedValue);
            }

            return Convert.ChangeType(value, nonNullableType);
        }
        catch
        {
            return null;
        }
    }
}

    private static void OnKitchenFridgeClicked()
    {
        if (_kitchenActionInProgress)
        {
            KitchenFridgePlugin.LogDebug("Kitchen fridge click ignored while action is in progress");
            return;
        }

        _kitchenActionInProgress = true;
        KitchenFridgePlugin.LogDebug("Kitchen fridge button clicked");

        try
        {
            var transferItemsAction = ResolveKitchenTransferItemsAction();
            if (transferItemsAction != null)
            {
                KitchenFridgePlugin.LogDebug("Kitchen fridge button invoking native TransferItems action");
                transferItemsAction.Invoke();
                return;
            }

            KitchenFridgePlugin.LogDebug("Kitchen native TransferItems action not found");
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("OnKitchenFridgeClicked failed: " + ex);
        }
        finally
        {
            _kitchenActionInProgress = false;
        }
    }

    private static Action ResolveKitchenTransferItemsAction()
    {
        try
        {
            if (_cachedKitchenAreaData == null)
            {
                return null;
            }

            var currentStage = GetMemberValue(_cachedKitchenAreaData, "CurrentStage");
            var interactions = GetMemberValue(currentStage, "Interactions");
            var interactionsData = GetMemberValue(interactions, "Data");
            var actions = GetMemberValue(interactionsData, "Actions") as System.Collections.IEnumerable;
            if (actions == null)
            {
                return null;
            }

            foreach (var actionObj in actions)
            {
                var actionName = GetMemberValueAsString(actionObj, "Name");
                if (!string.Equals(actionName, "HideoutInteractions/TransferItems", StringComparison.Ordinal))
                {
                    continue;
                }

                var action = GetMemberValue(actionObj, "Action") as Action;
                if (action != null)
                {
                    KitchenFridgePlugin.EnsureTransferActionMethodPatched(action);
                    return action;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            KitchenFridgePlugin.Log.LogError("ResolveKitchenTransferItemsAction failed: " + ex);
            return null;
        }
    }

    private static object GetAreaStashFromAreaData(AreaData areaData)
    {
        if (areaData == null)
        {
            return null;
        }

        var stashController = GetMemberValue(areaData, "StashController");
        var areaStash = GetMemberValue(stashController, "AreaStash");
        if (areaStash != null)
        {
            return areaStash;
        }

        var hideoutArea = GetMemberValue(areaData, "HideoutArea");
        var hideoutAreaStashController = GetMemberValue(hideoutArea, "StashController");
        areaStash = GetMemberValue(hideoutAreaStashController, "AreaStash");
        if (areaStash != null)
        {
            return areaStash;
        }

        return null;
    }

    internal static object GetAreaStashForTransferScreen(AreaData areaData)
    {
        return GetAreaStashFromAreaData(areaData);
    }

    private static object GetMemberValue(object instance, string memberName)
    {
        if (instance == null)
        {
            return null;
        }

        var type = instance.GetType();

        var prop = type.GetProperty(
            memberName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (prop != null)
        {
            return prop.GetValue(instance, null);
        }

        var field = type.GetField(
            memberName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (field != null)
        {
            return field.GetValue(instance);
        }

        return null;
    }

    private static bool SetMemberValue(object instance, string memberName, object value)
    {
        if (instance == null)
        {
            return false;
        }

        var type = instance.GetType();

        var prop = type.GetProperty(
            memberName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop != null && prop.CanWrite)
        {
            prop.SetValue(instance, value, null);
            return true;
        }

        var field = type.GetField(
            memberName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null)
        {
            field.SetValue(instance, value);
            return true;
        }

        return false;
    }

    private static string GetMemberValueAsString(object instance, string memberName)
    {
        var value = GetMemberValue(instance, memberName);
        return value?.ToString();
    }

    private static object ConvertValueForType(object value, Type targetType)
    {
        if (value == null)
        {
            return null;
        }

        var nonNullableType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (nonNullableType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (nonNullableType.IsEnum)
            {
                if (value is string stringValue)
                {
                    if (Enum.TryParse(nonNullableType, stringValue, true, out var parsedEnum))
                    {
                        return parsedEnum;
                    }

                    var enumUnderlyingType = Enum.GetUnderlyingType(nonNullableType);
                    var numericValue = Convert.ChangeType(stringValue, enumUnderlyingType);
                    return Enum.ToObject(nonNullableType, numericValue);
                }

                var underlyingType = Enum.GetUnderlyingType(nonNullableType);
                var convertedValue = Convert.ChangeType(value, underlyingType);
                return Enum.ToObject(nonNullableType, convertedValue);
            }

            if (nonNullableType == typeof(string))
            {
                return value.ToString();
            }

            return Convert.ChangeType(value, nonNullableType);
        }
        catch
        {
            return null;
        }
    }

    // Returns the raw dictionary value as object (value is InventoryDescriptorClass, not a string)
    private static object TryGetDictionaryValue(object dictionaryObject, object key)
    {
        if (dictionaryObject == null || key == null)
        {
            return null;
        }

        var type = dictionaryObject.GetType();

        var tryGetValueMethod = type.GetMethod("TryGetValue");
        if (tryGetValueMethod != null)
        {
            var parameters = tryGetValueMethod.GetParameters();
            if (parameters.Length == 2)
            {
                var convertedKey = ConvertValueForType(key, parameters[0].ParameterType);
                if (convertedKey != null)
                {
                    var args = new object[] { convertedKey, null };
                    var success = (bool)tryGetValueMethod.Invoke(dictionaryObject, args);
                    if (success)
                    {
                        return args[1];
                    }
                }
            }
        }

        return null;
    }

}
