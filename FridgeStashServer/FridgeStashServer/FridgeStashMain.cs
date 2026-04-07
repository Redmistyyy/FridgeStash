using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils.Json;


namespace FridgeStashServer;

public record ModMetadata : AbstractModMetadata
{
    public override string ModGuid { get; init; } = "com.fridgestash.server.redmisty";
    public override string Name { get; init; } = "Fridge Stash";
    public override string Author { get; init; } = "Redmisty";
    public override List<string>? Contributors { get; init; }
    public override SemanticVersioning.Version Version { get; init; } = new("1.0.0");
    public override SemanticVersioning.Range SptVersion { get; init; } = new("~4.0.0");
    public override List<string>? Incompatibilities { get; init; }
    public override Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public override string? Url { get; init; } = "";
    public override bool? IsBundleMod { get; init; } = true;
    public override string License { get; init; } = "MIT";
}

[Injectable(TypePriority = OnLoadOrder.PostDBModLoader + 1)]
public class FridgeStashMain(ISptLogger<FridgeStashMain> logger, DatabaseService database, JsonUtil jsonUtil, SaveServer saveServer) : IOnLoad
{
    private static readonly string modName = "FRIDGE";
    private static readonly Dictionary<int, MongoId> KitchenStageContainers = new()
    {
        [1] = (MongoId)"69bd121cc924d8127294e054",
        [2] = (MongoId)"69bd1282c0e1b661eceb9cf6",
        [3] = (MongoId)"69bd1282c0e1b661eceb9cf6"
    };

    public async Task OnLoad()
    {
        hideoutFix();

        //logger.Info($"{modName} Loading Fridge Stash");
        ItemsAdd();
        LocalesAdd();

        // Load all profiles from disk before syncing, since profiles are lazy-loaded
        await saveServer.LoadAsync();

        var syncedProfileCount = SyncExistingProfiles();

        if (syncedProfileCount > 0)
        {
            await saveServer.SaveAsync();
        }

        // Register a pre-save callback to keep Kitchen containers in sync going forward
        // (handles kitchen upgrades and new profiles without requiring a server restart)
        saveServer.AddBeforeSaveCallback("FridgeStashKitchenSync", profile =>
        {
            var kitchenAreaId = database.GetTables().Hideout.Areas
                .First(area => area.Type == SPTarkov.Server.Core.Models.Enums.Hideout.HideoutAreas.Kitchen)
                .Id;
            SyncKitchenContainer(profile, kitchenAreaId);
            return profile;
        });

        logger.Info($"[{modName}] Fridge stash extension loaded successfully.");
    }
    private void ItemsAdd()
    {
        var sptItems = database.GetTables().Templates.Items;
        var jsonPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(FridgeStashMain).Assembly.Location)!, "FridgeStashItem.json");

        if (!File.Exists(jsonPath))
        {
            throw new FileNotFoundException("FridgeStashItem.json was not found.", jsonPath);
        }

        var bridgeSlotsItems = jsonUtil.DeserializeFromFile<Dictionary<string, TemplateItem>>(jsonPath)
            ?? throw new InvalidOperationException("FridgeStashItem.json did not contain any item definitions.");

        foreach (var item in bridgeSlotsItems)
        {
            item.Value.Id = item.Key;
            sptItems[(MongoId)item.Key] = item.Value;
        }

        //logger.Info($"Merged {bridgeSlotsItems.Count} Fridge Stash item templates.");
    }

    private void LocalesAdd()
    {
        var globalLocales = database.GetTables().Locales.Global;
        var jsonPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(FridgeStashMain).Assembly.Location)!, "FridgeStashLocales.json");

        if (!File.Exists(jsonPath))
        {
            throw new FileNotFoundException("FridgeStashLocales.json was not found.", jsonPath);
        }

        var bridgeSlotsLocales = jsonUtil.DeserializeFromFile<Dictionary<string, Dictionary<string, string>>>(jsonPath)
            ?? throw new InvalidOperationException("FridgeStashLocales.json did not contain any locale definitions.");

        bridgeSlotsLocales.TryGetValue("default", out var defaultEntries);

        foreach (var localeCode in globalLocales.Keys.ToList())
        {
            var localeEntries = globalLocales[localeCode].Value ?? new Dictionary<string, string>(StringComparer.Ordinal);

            ApplyLocaleEntries(localeEntries, defaultEntries);

            if (bridgeSlotsLocales.TryGetValue(localeCode, out var localizedEntries))
            {
                ApplyLocaleEntries(localeEntries, localizedEntries);
            }

            globalLocales[localeCode] = new LazyLoad<Dictionary<string, string>>(() => localeEntries);
        }

        //logger.Info($"Merged Fridge Stash locale definitions into {globalLocales.Count} locale tables.");
    }

    private static void ApplyLocaleEntries(Dictionary<string, string> destination, Dictionary<string, string>? source)
    {
        if (destination == null || source == null)
        {
            return;
        }

        foreach (var entry in source)
        {
            destination[entry.Key] = entry.Value;
        }
    }

    private void hideoutFix()
    {
        var kitchenEnum = SPTarkov.Server.Core.Models.Enums.Hideout.HideoutAreas.Kitchen;
        var kitchenArea = database.GetTables().Hideout.Areas
            .First(area => area.Type == kitchenEnum);

        var kitchenStages = kitchenArea.Stages!;

        kitchenStages["1"].Container = KitchenStageContainers[1];
        kitchenStages["2"].Container = KitchenStageContainers[2];
        kitchenStages["3"].Container = KitchenStageContainers[3];

    }

    private int SyncExistingProfiles()
    {
        var profiles = saveServer.GetProfiles();
        var kitchenAreaId = database.GetTables().Hideout.Areas
            .First(area => area.Type == SPTarkov.Server.Core.Models.Enums.Hideout.HideoutAreas.Kitchen)
            .Id;
        var syncedProfileCount = 0;

        foreach (var profile in profiles.Values)
        {
            if (SyncKitchenContainer(profile, kitchenAreaId))
            {
                syncedProfileCount++;
            }
        }

        //logger.Info($"Synced Kitchen container state for {syncedProfileCount} profiles.");
        return syncedProfileCount;
    }

    private static bool SyncKitchenContainer(SptProfile profile, MongoId kitchenAreaId)
    {
        var pmcData = profile?.CharacterData?.PmcData;
        if (pmcData == null)
        {
            return false;
        }

        var hideoutAreas = pmcData.Hideout?.Areas;
        if (hideoutAreas == null)
        {
            return false;
        }

        var kitchenArea = hideoutAreas
            .FirstOrDefault(area => area.Type == SPTarkov.Server.Core.Models.Enums.Hideout.HideoutAreas.Kitchen);

        if (kitchenArea?.Level is not int kitchenLevel || kitchenLevel <= 0 || !KitchenStageContainers.TryGetValue(kitchenLevel, out var kitchenContainerTpl))
        {
            return false;
        }

        var inventory = pmcData.Inventory;
        if (inventory == null)
        {
            return false;
        }

        inventory.HideoutAreaStashes ??= new Dictionary<string, MongoId>(StringComparer.Ordinal);
        inventory.Items ??= new List<Item>();

        var stashKey = kitchenArea.Type.ToString();
        var profileChanged = false;

        if (!inventory.HideoutAreaStashes.TryGetValue(stashKey, out var existingStashId) || existingStashId != kitchenAreaId)
        {
            inventory.HideoutAreaStashes[stashKey] = kitchenAreaId;
            profileChanged = true;
        }

        var existingKitchenContainer = inventory.Items
            .FirstOrDefault(item => item != null && item.Id == kitchenAreaId);
        if (existingKitchenContainer is not null)
        {
            if (existingKitchenContainer.Template != kitchenContainerTpl)
            {
                existingKitchenContainer.Template = kitchenContainerTpl;
                profileChanged = true;
            }

            return profileChanged;
        }

        inventory.Items.Add(new Item
        {
            Id = kitchenAreaId,
            Template = kitchenContainerTpl
        });

        return true;
    }

}

