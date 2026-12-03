using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using GUI.Utils;
using ValveKeyValue;
using ValvePak;
using ValveResourceFormat.IO;
using ValveResourceFormat.Serialization.KeyValues;

namespace GUI.Types.Exporter.CharacterAssets
{
    /// <summary>
    /// One entry of an item's "visuals" block, describing an asset the item adds or swaps out.
    /// </summary>
    /// <param name="Type">What kind of swap this is, e.g. "particle", "entity_model" or "sound".</param>
    /// <param name="Asset">What is being replaced (a path, an entity class, an ability or a sound event).</param>
    /// <param name="Modifier">What it is replaced with.</param>
    /// <param name="Style">The item style this applies to, or null when it applies to every style.</param>
    /// <param name="LoadoutOnly">Whether this only applies while the hero is shown in the loadout screen.</param>
    /// <param name="Value">
    /// The number some types carry, e.g. the level of "arcana_level", the choice of "bodygroup_visibility" or the material
    /// group of "model_skin".
    /// </param>
    sealed record AssetModifier(string Type, string? Asset, string? Modifier, int? Style, bool LoadoutOnly, int? Value = null)
    {
        /// <summary>
        /// The arcana level this is made for, e.g. an arm's effect that only lights the arm the arcana leaves as it is,
        /// or null when it applies at every level.
        /// </summary>
        public int? RequiredArcanaLevel { get; init; }

        /// <summary>
        /// The hero model this is made for, by its index in <see cref="HeroDefinition.VariantModels"/>, e.g. 1 for an effect
        /// that only shows on Night Stalker's night model, or null when it shows on all of them.
        /// </summary>
        public int? RequiredModelVariant { get; init; }

        /// <summary>
        /// For "particle_control_point", the control point the item sets on the particle it names and the value it sets,
        /// e.g. the color of an arcana style's effect.
        /// </summary>
        public (int Number, Vector3 Value)? ControlPoint { get; init; }

        /// <summary>
        /// Whether this is the unusual effect picked for the item rather than one of the item's own, see
        /// <see cref="EquippedItem.Unusual"/>.
        /// </summary>
        public bool IsUnusual { get; init; }

        /// <summary>
        /// For "hero_scale", the scale the item gives the hero in matches in place of <see cref="HeroDefinition.ModelScale"/>,
        /// e.g. a persona's, or null when it leaves it alone.
        /// </summary>
        public float? ModelScale { get; init; }
    }

    /// <summary>
    /// An effect an unusual item plays on its model, from items_game.txt's "attribute_controlled_attached_particles".
    /// </summary>
    /// <param name="Id">The effect's number, which unusual items refer to it by.</param>
    /// <param name="Name">The localized name, e.g. "Snowdrift".</param>
    /// <param name="Particle">The particle, as a package source path.</param>
    sealed record UnusualEffect(int Id, string Name, string Particle)
    {
        public override string ToString() => Name;
    }

    /// <summary>
    /// One of an item's styles, which picks which of its asset modifiers apply.
    /// </summary>
    /// <param name="Index">The style number the asset modifiers refer to.</param>
    /// <param name="Name">The localized style name.</param>
    /// <param name="Skin">The material group the style shows the model with, or null to keep the item's own.</param>
    /// <param name="Model">The model the style shows instead of the item's own, or null to keep it.</param>
    sealed record ItemStyle(int Index, string Name, int? Skin, string? Model = null);

    /// <summary>
    /// A cosmetic item from items_game.txt that can be equipped on a hero.
    /// </summary>
    sealed class EconItem
    {
        public required string DefIndex { get; init; }
        public required string Name { get; init; }
        public required string Slot { get; init; }
        public string? ModelPlayer { get; init; }

        /// <summary>
        /// The models the item wears on the hero's other models, see <see cref="HeroDefinition.VariantModels"/>, e.g. a
        /// Night Stalker item's night version, from "model_player1" on.
        /// </summary>
        public List<string> VariantModelPlayers { get; init; } = [];

        public string? ImageInventory { get; init; }
        public string? Rarity { get; init; }

        /// <summary>Whether this is the item a hero wears in this slot when nothing else is equipped.</summary>
        public bool IsDefault { get; init; }

        /// <summary>
        /// The material group the item shows its model with, unless a style picks another. Items that share a model often
        /// only differ in it, e.g. the golden version of an item.
        /// </summary>
        public int Skin { get; init; }

        /// <summary>Whether the item comes in unusual versions, which play one of the unusual effects on it.</summary>
        public bool CanBeUnusual { get; init; }

        /// <summary>
        /// Whether the game keeps the item's model apart from the hero's rather than combining it into it, so the model
        /// plays its own sequences, e.g. a wind-up key that turns on its own.
        /// </summary>
        public bool SkipModelCombine { get; init; }

        /// <summary>
        /// Whether the item's model plays its sequences at its own pace rather than in step with the hero's, e.g. wings
        /// that idle by themselves and raise for one of the hero's abilities.
        /// </summary>
        public bool PlaysOwnCycle { get; init; }

        /// <summary>The item's styles, empty when it has only the one look.</summary>
        public List<ItemStyle> Styles { get; } = [];

        public List<string> Heroes { get; } = [];
        public List<AssetModifier> AssetModifiers { get; } = [];

        public override string ToString() => Name;
    }

    /// <summary>
    /// A loadout slot as declared in a hero's "ItemSlots".
    /// </summary>
    /// <param name="WornByHero">
    /// Whether the slot's items are worn on the hero's body, as opposed to units the hero creates (summons, wards) or
    /// a form it transforms into.
    /// </param>
    /// <param name="Units">The units the slot's items dress, e.g. Beastmaster's boar.</param>
    /// <param name="SwapsHeroModel">
    /// Whether the slot's items swap one of the hero's whole models rather than add a part to it, e.g. Tiny's slot for
    /// each Grow level, see <see cref="HeroDefinition.VariantModels"/>.
    /// </param>
    sealed record HeroSlot(int Index, string Name, string DisplayName, bool WornByHero = true, IReadOnlyList<string>? Units = null,
        bool SwapsHeroModel = false);

    /// <summary>
    /// A playable hero as declared in the npc hero scripts.
    /// </summary>
    sealed class HeroDefinition
    {
        public const string NamePrefix = "npc_dota_hero_";

        /// <summary>The entity name, e.g. "npc_dota_hero_earthshaker".</summary>
        public required string Name { get; init; }

        public required string DisplayName { get; init; }

        /// <summary>The hero's number, which scripts like the chat wheel's refer to it by.</summary>
        public int? Id { get; init; }

        public string? Model { get; init; }

        /// <summary>
        /// The hero's models by variant, which items swap by the entity name <see cref="GetVariantName"/> gives, e.g.
        /// Tiny's for each Grow level. The first one is <see cref="Model"/>.
        /// </summary>
        public List<string> VariantModels { get; } = [];

        public string? GameSoundsFile { get; init; }
        public string? VoiceFile { get; init; }
        public string? ParticleFolder { get; init; }

        /// <summary>Whether the hero attacks from range rather than in melee.</summary>
        public bool RangedAttack { get; init; }

        /// <summary>The scale the game shows the hero's model at in matches.</summary>
        public float ModelScale { get; init; } = 1f;

        public List<string> Abilities { get; } = [];
        public List<HeroSlot> Slots { get; } = [];

        /// <summary>
        /// The model the hero's hex turns its targets into, e.g. Shadow Shaman's chicken, which items swap with
        /// "hex_model" modifiers. Null for heroes without a hex.
        /// </summary>
        public string? HexModel { get; set; }

        /// <summary>The voice lines the hero's chat wheel plays.</summary>
        public List<ChatWheelLine> ChatWheel { get; } = [];

        /// <summary>The model the hero stands on in the loadout screen when no item brings another one.</summary>
        public string? Pedestal { get; set; }

        /// <summary>Whether <see cref="Pedestal"/> is the one every hero without a pedestal of its own stands on.</summary>
        public bool SharesPedestal { get; set; }

        /// <summary>The entity name without the "npc_dota_hero_" prefix, e.g. "earthshaker".</summary>
        public string ShortName => Name.StartsWith(NamePrefix, StringComparison.Ordinal) ? Name[NamePrefix.Length..] : Name;

        /// <summary>
        /// The entity name items swap one of <see cref="VariantModels"/> by, e.g. "npc_dota_hero_tiny_variant_2".
        /// </summary>
        public string GetVariantName(int variant) => string.Create(CultureInfo.InvariantCulture, $"{Name}_variant_{variant}");

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// A named collection of items that are meant to be equipped together.
    /// </summary>
    sealed class ItemSet
    {
        public required string Key { get; init; }
        public required string DisplayName { get; init; }
        public List<EconItem> Items { get; } = [];

        /// <summary>
        /// The images the set is shown with as items_game.txt names them, best first: the inventory image of the bundle
        /// the store sells it as, which is shaped like the items' own, then the set's tall portrait.
        /// </summary>
        public List<string> Images { get; } = [];

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Heroes and the cosmetic items they can equip, read from a Dota 2 package's items_game.txt and npc hero scripts.
    /// </summary>
    sealed partial class ItemsGameCatalog
    {
        public const string ItemsGamePath = "scripts/items/items_game.txt";
        public const string HeroesPath = "scripts/npc/npc_heroes.txt";
        public const string UnitsPath = "scripts/npc/npc_units.txt";
        public const string ChatWheelPath = "scripts/chat_wheel_heroes.txt";
        public const string LoadoutPortraitsPath = "scripts/npc/portraits_full_body_loadout.txt";

        private static readonly string[] LocalizationPaths =
        [
            "resource/localization/dota_english.txt",
            "resource/localization/items_english.txt",
            "resource/localization/abilities_english.txt",
        ];

        private readonly List<HeroDefinition> heroes;
        private readonly Dictionary<string, List<EconItem>> itemsByHero;
        private readonly Dictionary<string, List<ItemSet>> setsByHero;
        private readonly Dictionary<string, string> localization;
        private readonly Dictionary<string, string> unitModels;
        private readonly List<UnusualEffect> unusualEffects;

        public IReadOnlyList<HeroDefinition> Heroes => heroes;

        private ItemsGameCatalog(List<HeroDefinition> heroes, Dictionary<string, List<EconItem>> itemsByHero, Dictionary<string, List<ItemSet>> setsByHero,
            Dictionary<string, string> localization, Dictionary<string, string> unitModels, List<UnusualEffect> unusualEffects)
        {
            this.heroes = heroes;
            this.itemsByHero = itemsByHero;
            this.setsByHero = setsByHero;
            this.localization = localization;
            this.unitModels = unitModels;
            this.unusualEffects = unusualEffects;
        }

        /// <summary>
        /// The unusual effects the item can come with, empty for items that have no unusual versions.
        /// </summary>
        public IReadOnlyList<UnusualEffect> GetUnusualEffects(EconItem item) => item.CanBeUnusual ? unusualEffects : [];

        /// <summary>
        /// The models a unit has when no item dresses it, e.g. Beastmaster's boar, by unit name. Slots name units without
        /// their versions, which items dress one by one, so these are included: one per ability level, e.g.
        /// "npc_dota_shadow_shaman_ward_1" or "npc_dota_unit_tombstone1", and variants like
        /// "npc_dota_unit_undying_zombie_torso". Units that only get a model from items are left out.
        /// </summary>
        public IEnumerable<KeyValuePair<string, string>> GetUnitModels(string unit) => unitModels
            .Where(pair => pair.Key.StartsWith(unit, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The localized text of a token, e.g. "DOTA_Tooltip_ability_drow_ranger_multishot", or null when there is none.
        /// </summary>
        public string? Localize(string token) => Localize(localization, token);

        /// <summary>
        /// Every item the hero can equip, in the order items_game.txt declares them.
        /// </summary>
        public IReadOnlyList<EconItem> GetItems(HeroDefinition hero)
            => itemsByHero.TryGetValue(hero.Name, out var items) ? items : [];

        /// <summary>
        /// Whether the package holds the scripts a catalog is read from.
        /// </summary>
        public static bool IsAvailable(Package package)
            => package.FindEntry(ItemsGamePath) != null && package.FindEntry(HeroesPath) != null;

        /// <summary>
        /// Items any hero can equip in the given slot, with the default item first.
        /// </summary>
        public IReadOnlyList<EconItem> GetItems(HeroDefinition hero, string slot)
        {
            if (!itemsByHero.TryGetValue(hero.Name, out var items))
            {
                return [];
            }

            return [.. items
                .Where(item => item.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static item => item.IsDefault)
                .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)];
        }

        /// <summary>
        /// The slot of taunts, which the game only plays for one it has equipped, so a mod can never make them play.
        /// </summary>
        public const string TauntSlot = "taunt";

        /// <summary>
        /// The hero's own loadout slots, followed by any other slot the hero's items are made for. Heroes whose slots swap
        /// their whole models only get their own, as the other slots' items are parts of an older model the hero no longer
        /// has, e.g. Tiny's head and arms. Leaves out <see cref="TauntSlot"/>.
        /// </summary>
        public IReadOnlyList<HeroSlot> GetSlots(HeroDefinition hero)
        {
            var slots = hero.Slots.Where(static slot => !IsTauntSlot(slot.Name)).OrderBy(static slot => slot.Index).ToList();

            if (!slots.Any(static slot => slot.SwapsHeroModel) && itemsByHero.TryGetValue(hero.Name, out var items))
            {
                var extraSlots = items
                    .Select(static item => item.Slot)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(slotName => !IsTauntSlot(slotName) && !slots.Any(slot => slot.Name.Equals(slotName, StringComparison.OrdinalIgnoreCase)))
                    .Order(StringComparer.OrdinalIgnoreCase);

                var index = slots.Count > 0 ? slots.Max(static slot => slot.Index) : 0;

                foreach (var slotName in extraSlots)
                {
                    slots.Add(new HeroSlot(++index, slotName, slotName));
                }
            }

            return slots;
        }

        /// <summary>
        /// Whether a slot is <see cref="TauntSlot"/>.
        /// </summary>
        public static bool IsTauntSlot(string? slot) => TauntSlot.Equals(slot, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The item the hero wears in the slot when nothing else is equipped, if the slot has one.
        /// </summary>
        public EconItem? GetDefaultItem(HeroDefinition hero, string slot)
            => GetItems(hero, slot).FirstOrDefault(static item => item.IsDefault);

        public IReadOnlyList<ItemSet> GetSets(HeroDefinition hero)
            => setsByHero.TryGetValue(hero.Name, out var sets) ? sets : [];

        /// <summary>
        /// Reads the catalog from the package. items_game.txt is read on every call, so it always reflects the
        /// package as it is now.
        /// </summary>
        public static ItemsGameCatalog Load(Package package, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            progress?.Report("Reading localization...");
            var localization = LoadLocalization(package);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Reading hero scripts...");
            var heroes = LoadHeroes(package, localization);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Reading {ChatWheelPath}...");
            LoadChatWheel(package, heroes);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Reading {LoadoutPortraitsPath}...");
            LoadPedestals(package, heroes);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Reading {ItemsGamePath}...");
            var itemsGame = ReadKeyValues(package, ItemsGamePath)
                ?? throw new FileNotFoundException($"\"{ItemsGamePath}\" was not found in the package");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Collecting items...");

            var heroNames = heroes.Select(static hero => hero.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var prefabs = itemsGame.GetSubCollection("prefabs");
            var itemsByHero = new Dictionary<string, List<EconItem>>(StringComparer.OrdinalIgnoreCase);
            var itemsByName = new Dictionary<string, EconItem>(StringComparer.OrdinalIgnoreCase);

            // Of every item, including the bundles sets are sold as, which are not items a hero wears
            var imagesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (itemsGame.GetSubCollection("items") is { } items)
            {
                foreach (var (defIndex, itemData) in items)
                {
                    if (itemData.ValueType != KVValueType.Collection)
                    {
                        continue;
                    }

                    if (GetValue(itemData, "name") is { Length: > 0 } itemName && NullIfEmpty(GetValue(itemData, "image_inventory")) is { } image)
                    {
                        imagesByName.TryAdd(itemName, image);
                    }

                    var item = ReadItem(defIndex, itemData, prefabs, heroNames, localization);

                    if (item == null)
                    {
                        continue;
                    }

                    itemsByName.TryAdd(item.Name, item);

                    foreach (var hero in item.Heroes)
                    {
                        if (!itemsByHero.TryGetValue(hero, out var heroItems))
                        {
                            heroItems = [];
                            itemsByHero.Add(hero, heroItems);
                        }

                        heroItems.Add(item);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Collecting item sets...");

            var setsByHero = ReadItemSets(itemsGame, itemsByName, imagesByName, localization);
            var unusualEffects = ReadUnusualEffects(itemsGame, localization);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Reading {UnitsPath}...");
            var unitModels = LoadUnitModels(package);

            return new ItemsGameCatalog(heroes, itemsByHero, setsByHero, localization, unitModels, unusualEffects) { GemColors = ReadGemColors(itemsGame) };
        }

        /// <summary>
        /// The effects unusual items roll from. Most of the attached particles are made for couriers and wards, the
        /// ones for cosmetic items are the ones the unusual lists hand out.
        /// </summary>
        private static List<UnusualEffect> ReadUnusualEffects(KVObject itemsGame, Dictionary<string, string> localization)
        {
            var effects = new List<UnusualEffect>();

            if (itemsGame.GetSubCollection("items_unusual_lists") is not { ValueType: KVValueType.Collection } unusualLists
                || itemsGame.GetSubCollection("attribute_controlled_attached_particles") is not { ValueType: KVValueType.Collection } particles)
            {
                return effects;
            }

            // e.g. "socket { required_type: 1 gem_def_index: 3045 } effect: 826"
            var ids = unusualLists
                .Select(static list => list.Value)
                .Where(static list => list.ValueType == KVValueType.Collection)
                .SelectMany(static list => list.Select(static entry => entry.Value))
                .Where(static entry => entry.ValueType == KVValueType.Collection)
                .Select(static entry => UnusualEffectRegex().Match(GetValue(entry, "value") ?? string.Empty))
                .Where(static match => match.Success)
                .Select(static match => int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture))
                .Distinct()
                .Order();

            foreach (var id in ids)
            {
                var key = id.ToString(CultureInfo.InvariantCulture);

                if (particles.GetSubCollection(key) is not { ValueType: KVValueType.Collection } effect
                    || GetValue(effect, "system") is not { Length: > 0 } particle)
                {
                    continue;
                }

                effects.Add(new UnusualEffect(id, Localize(localization, $"Attrib_Particle{key}") ?? $"Effect {key}", particle));
            }

            return effects;
        }

        private static EconItem? ReadItem(string defIndex, KVObject itemData, KVObject? prefabs, HashSet<string> heroNames, Dictionary<string, string> localization)
        {
            var usedByHeroes = itemData.GetSubCollection("used_by_heroes");

            if (usedByHeroes == null || usedByHeroes.ValueType != KVValueType.Collection)
            {
                return null;
            }

            var name = GetValue(itemData, "name");
            var prefab = GetValue(itemData, "prefab");
            var slot = GetValue(itemData, "item_slot") ?? GetPrefabValue(prefabs, prefab, "item_slot", 0);

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(slot) || slot.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var isDefault = (GetValue(itemData, "baseitem") ?? GetPrefabValue(prefabs, prefab, "baseitem", 0)) == "1";
            var visuals = itemData.GetSubCollection("visuals");

            var variantModelPlayers = new List<string>();

            while (NullIfEmpty(GetValue(itemData, string.Create(CultureInfo.InvariantCulture, $"model_player{variantModelPlayers.Count + 1}"))) is { } variantModel)
            {
                variantModelPlayers.Add(variantModel);
            }

            var item = new EconItem
            {
                DefIndex = defIndex,
                Name = name,
                Slot = slot,
                ModelPlayer = NullIfEmpty(GetValue(itemData, "model_player")),
                VariantModelPlayers = variantModelPlayers,
                ImageInventory = NullIfEmpty(GetValue(itemData, "image_inventory")),
                Rarity = GetValue(itemData, "item_rarity") ?? GetPrefabValue(prefabs, prefab, "item_rarity", 0),
                IsDefault = isDefault,
                Skin = visuals is { ValueType: KVValueType.Collection } ? ParseInt(GetValue(visuals, "skin")) ?? 0 : 0,
                CanBeUnusual = itemData.GetSubCollection("static_attributes") is { ValueType: KVValueType.Collection } staticAttributes
                    && GetValue(staticAttributes, "can roll unusual") == "1",
                SkipModelCombine = visuals is { ValueType: KVValueType.Collection } && GetValue(visuals, "skip_model_combine") == "1",
                PlaysOwnCycle = (GetValue(itemData, "match_cycle_to_parent") ?? GetPrefabValue(prefabs, prefab, "match_cycle_to_parent", 0)) == "0",
            };

            foreach (var (heroName, value) in usedByHeroes)
            {
                // "0" marks a hero the item was taken away from
                if (heroNames.Contains(heroName) && value.ToString() != "0")
                {
                    item.Heroes.Add(heroName);
                }
            }

            if (item.Heroes.Count == 0)
            {
                return null;
            }

            if (visuals?.ValueType != KVValueType.Collection)
            {
                return item;
            }

            // Styles can also pick their skin through a "model_skin" modifier instead of in the style itself
            var styleSkins = new Dictionary<int, int>();

            foreach (var (key, modifier) in visuals)
            {
                // Usually a repeated "asset_modifier" key, but numbered keys ("asset_modifier0") are used too
                if (!key.StartsWith("asset_modifier", StringComparison.OrdinalIgnoreCase) || modifier.ValueType != KVValueType.Collection)
                {
                    continue;
                }

                var type = GetValue(modifier, "type");

                if (string.IsNullOrEmpty(type))
                {
                    continue;
                }

                var style = ParseInt(GetValue(modifier, "style"));

                if (type == "model_skin" && style != null && ParseInt(GetValue(modifier, "skin")) is { } modifierSkin)
                {
                    styleSkins[style.Value] = modifierSkin;
                }

                item.AssetModifiers.Add(new AssetModifier(
                    type,
                    NullIfEmpty(GetValue(modifier, "asset")),
                    NullIfEmpty(GetValue(modifier, "modifier")),
                    style,
                    GetValue(modifier, "spawn_in_loadout_only") == "1" || GetValue(modifier, "spawn_in_alternate_loadout_only") == "1",
                    ParseInt(GetValue(modifier, "level") ?? GetValue(modifier, "value") ?? GetValue(modifier, "skin")))
                {
                    RequiredArcanaLevel = ParseInt(GetValue(modifier, "required_arcana_level")),
                    RequiredModelVariant = ParseInt(GetValue(modifier, "required_model_variant")),

                    // Ones that depend on criteria, like the compendium level, cannot be told apart outside the game
                    ControlPoint = type == "particle_control_point" && GetValue(modifier, "criteria") == null
                        && ParseInt(GetValue(modifier, "control_point_number")) is { } controlPoint
                        && ParseVector(GetValue(modifier, "cp_position")) is { } position
                            ? (controlPoint, position)
                            : null,
                    ModelScale = type == "hero_scale" ? ParseFloat(GetValue(modifier, "ModelScale")) : null,
                });
            }

            // Some personas only name their minimap icon, but the game shows their own portrait too, which is named the same
            if (item.AssetModifiers.Any(static modifier => modifier.Type == "persona")
                && !item.AssetModifiers.Any(static modifier => modifier.Type == "icon_replacement_hero")
                && item.AssetModifiers.FirstOrDefault(static modifier => modifier.Type == "icon_replacement_hero_minimap") is { } minimapIcon)
            {
                item.AssetModifiers.Add(minimapIcon with { Type = "icon_replacement_hero" });
            }

            if (visuals.GetSubCollection("styles") is { ValueType: KVValueType.Collection } styles)
            {
                foreach (var (key, styleData) in styles)
                {
                    if (styleData.ValueType != KVValueType.Collection || ParseInt(key) is not { } index)
                    {
                        continue;
                    }

                    item.Styles.Add(new ItemStyle(
                        index,
                        Localize(localization, GetValue(styleData, "name")) ?? $"Style {index}",
                        ParseInt(GetValue(styleData, "skin")) ?? (styleSkins.TryGetValue(index, out var styleSkin) ? styleSkin : null),
                        NullIfEmpty(GetValue(styleData, "model_player"))));
                }

                item.Styles.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            }

            return item;
        }

        private static int? ParseInt(string? value)
            => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

        private static float? ParseFloat(string? value)
            => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;

        /// <summary>
        /// Parses three numbers separated by spaces, e.g. "150 255 70".
        /// </summary>
        private static Vector3? ParseVector(string? value)
        {
            var parts = value?.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (parts is not { Length: 3 })
            {
                return null;
            }

            var components = new float[3];

            for (var i = 0; i < 3; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out components[i]))
                {
                    return null;
                }
            }

            return new Vector3(components[0], components[1], components[2]);
        }

        /// <summary>
        /// Looks a key up through an item's prefabs. An item may name several prefabs, and prefabs may have prefabs themselves.
        /// </summary>
        private static string? GetPrefabValue(KVObject? prefabs, string? prefabNames, string key, int depth)
        {
            if (prefabs == null || string.IsNullOrEmpty(prefabNames) || depth > 8)
            {
                return null;
            }

            foreach (var prefabName in prefabNames.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (prefabs.GetSubCollection(prefabName) is not { ValueType: KVValueType.Collection } prefab)
                {
                    continue;
                }

                var value = GetValue(prefab, key)
                    ?? GetPrefabValue(prefabs, GetValue(prefab, "prefab"), key, depth + 1);

                if (value != null)
                {
                    return value;
                }
            }

            return null;
        }

        private static Dictionary<string, List<ItemSet>> ReadItemSets(KVObject itemsGame, Dictionary<string, EconItem> itemsByName,
            Dictionary<string, string> imagesByName, Dictionary<string, string> localization)
        {
            var setsByHero = new Dictionary<string, List<ItemSet>>(StringComparer.OrdinalIgnoreCase);

            if (itemsGame.GetSubCollection("item_sets") is not { ValueType: KVValueType.Collection } itemSets)
            {
                return setsByHero;
            }

            foreach (var (key, setData) in itemSets)
            {
                if (setData.ValueType != KVValueType.Collection || setData.GetSubCollection("items") is not { ValueType: KVValueType.Collection } setItems)
                {
                    continue;
                }

                var bundle = NullIfEmpty(GetValue(setData, "store_bundle"));
                var set = new ItemSet
                {
                    Key = key,
                    DisplayName = Localize(localization, GetValue(setData, "name"))
                        ?? bundle
                        ?? key,
                };

                if (bundle != null && imagesByName.TryGetValue(bundle, out var bundleImage))
                {
                    set.Images.Add(bundleImage);
                }

                if (NullIfEmpty(GetValue(setData, "portrait_image")) is { } portrait)
                {
                    set.Images.Add(portrait);
                }

                foreach (var (itemName, _) in setItems)
                {
                    if (itemsByName.TryGetValue(itemName, out var item))
                    {
                        set.Items.Add(item);
                    }
                }

                if (set.Items.Count == 0)
                {
                    continue;
                }

                foreach (var hero in set.Items.SelectMany(static item => item.Heroes).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!setsByHero.TryGetValue(hero, out var heroSets))
                    {
                        heroSets = [];
                        setsByHero.Add(hero, heroSets);
                    }

                    heroSets.Add(set);
                }
            }

            foreach (var heroSets in setsByHero.Values)
            {
                heroSets.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
            }

            return setsByHero;
        }

        private static List<HeroDefinition> LoadHeroes(Package package, Dictionary<string, string> localization)
        {
            var options = new KVSerializerOptions
            {
                FileLoader = new PackageIncludeLoader(package, Path.GetDirectoryName(HeroesPath)!.Replace('\\', '/')),
            };

            var root = ReadKeyValues(package, HeroesPath, options)
                ?? throw new FileNotFoundException($"\"{HeroesPath}\" was not found in the package");

            var heroes = new List<HeroDefinition>();

            foreach (var (name, heroData) in root)
            {
                if (heroData.ValueType != KVValueType.Collection
                    || !name.StartsWith(HeroDefinition.NamePrefix, StringComparison.OrdinalIgnoreCase)
                    || name.Equals("npc_dota_hero_base", StringComparison.OrdinalIgnoreCase)
                    || GetValue(heroData, "Enabled") == "0"
                    || string.IsNullOrEmpty(GetValue(heroData, "Model")))
                {
                    continue;
                }

                var hero = new HeroDefinition
                {
                    Name = name,
                    DisplayName = Localize(localization, name)
                        ?? NullIfEmpty(GetValue(heroData, "workshop_guide_name"))
                        ?? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name[HeroDefinition.NamePrefix.Length..].Replace('_', ' ')),
                    Id = ParseInt(GetValue(heroData, "HeroID")),
                    Model = GetValue(heroData, "Model"),
                    GameSoundsFile = NullIfEmpty(GetValue(heroData, "GameSoundsFile")),
                    VoiceFile = NullIfEmpty(GetValue(heroData, "VoiceFile")),
                    ParticleFolder = NullIfEmpty(GetValue(heroData, "particle_folder")),
                    RangedAttack = GetValue(heroData, "AttackCapabilities") == "DOTA_UNIT_CAP_RANGED_ATTACK",
                    ModelScale = ParseFloat(GetValue(heroData, "ModelScale")) ?? 1f,
                };

                hero.VariantModels.Add(hero.Model!);

                while (NullIfEmpty(GetValue(heroData, string.Create(CultureInfo.InvariantCulture, $"Model{hero.VariantModels.Count}"))) is { } variantModel)
                {
                    hero.VariantModels.Add(variantModel);
                }

                foreach (var (key, value) in heroData)
                {
                    if (!key.StartsWith("Ability", StringComparison.Ordinal) || !int.TryParse(key.AsSpan("Ability".Length), CultureInfo.InvariantCulture, out _))
                    {
                        continue;
                    }

                    var ability = value.ToString();

                    if (!string.IsNullOrEmpty(ability)
                        && ability != "generic_hidden"
                        && !ability.StartsWith("special_bonus_", StringComparison.Ordinal)
                        && !hero.Abilities.Contains(ability))
                    {
                        hero.Abilities.Add(ability);
                    }
                }

                // The hero's own hex turns targets into a gameplay prop it preloads, e.g. Shadow Shaman's chicken
                if (heroData.GetSubCollection("precache") is { ValueType: KVValueType.Collection } precache)
                {
                    hero.HexModel = precache
                        .Where(static entry => entry.Key == "model")
                        .Select(static entry => entry.Value.ToString())
                        .FirstOrDefault(static model => model != null && model.StartsWith("models/props_gameplay/", StringComparison.OrdinalIgnoreCase));
                }

                if (heroData.GetSubCollection("ItemSlots") is { ValueType: KVValueType.Collection } itemSlots)
                {
                    foreach (var (_, slotData) in itemSlots)
                    {
                        if (slotData.ValueType != KVValueType.Collection)
                        {
                            continue;
                        }

                        var slotName = GetValue(slotData, "SlotName");

                        if (string.IsNullOrEmpty(slotName) || hero.Slots.Any(slot => slot.Name.Equals(slotName, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        var slotIndex = int.TryParse(GetValue(slotData, "SlotIndex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                            ? index
                            : hero.Slots.Count;

                        var units = slotData.GetSubCollection("GeneratesUnits") is { ValueType: KVValueType.Collection } generatesUnits
                            ? generatesUnits.Select(static unit => ToText(unit.Value)).OfType<string>().ToList()
                            : null;

                        var previewMode = GetValue(slotData, "LoadoutPreviewMode");
                        var swapsHeroModel = previewMode == "hero_model_override";
                        // A slot previewed on the hero is worn by it even when its items also dress units, e.g. Wraith
                        // King's weapon, which swaps his skeletons too
                        var wornByHero = (units == null && (previewMode == null || swapsHeroModel)) || previewMode == "hero";

                        hero.Slots.Add(new HeroSlot(slotIndex, slotName, Localize(localization, GetValue(slotData, "SlotText")) ?? slotName, wornByHero, units,
                            swapsHeroModel));
                    }
                }

                heroes.Add(hero);
            }

            heroes.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));

            return heroes;
        }

        /// <summary>
        /// The models units have of their own. Units that only show what an item gives them, like pets, have a placeholder
        /// model, which is left out.
        /// </summary>
        private static Dictionary<string, string> LoadUnitModels(Package package)
        {
            var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            KVObject? root;

            try
            {
                root = ReadKeyValues(package, UnitsPath, new KVSerializerOptions
                {
                    FileLoader = new PackageIncludeLoader(package, Path.GetDirectoryName(UnitsPath)!.Replace('\\', '/')),
                });
            }
            catch (Exception e)
            {
                // Only summons' default models depend on it
                Log.Warn(nameof(ItemsGameCatalog), $"Failed to read \"{UnitsPath}\": {e.Message}");
                return models;
            }

            if (root == null)
            {
                return models;
            }

            foreach (var (name, unitData) in root)
            {
                if (unitData.ValueType == KVValueType.Collection
                    && GetValue(unitData, "Model") is { Length: > 0 } model
                    && !model.StartsWith("models/development/", StringComparison.OrdinalIgnoreCase))
                {
                    models.TryAdd(name, model);
                }
            }

            return models;
        }

        /// <summary>
        /// Reads the voice lines each hero's chat wheel plays, which are listed under the hero's number.
        /// </summary>
        private static void LoadChatWheel(Package package, List<HeroDefinition> heroes)
        {
            KVObject? root;

            try
            {
                root = ReadKeyValues(package, ChatWheelPath);
            }
            catch (Exception e)
            {
                // Only the voice replacement depends on it
                Log.Warn(nameof(ItemsGameCatalog), $"Failed to read \"{ChatWheelPath}\": {e.Message}");
                return;
            }

            if (root?.GetSubCollection("hero_messages") is not { ValueType: KVValueType.Collection } heroMessages)
            {
                return;
            }

            foreach (var (id, messages) in heroMessages)
            {
                if (messages.ValueType != KVValueType.Collection
                    || ParseInt(id) is not { } heroId
                    || heroes.Find(hero => hero.Id == heroId) is not { } hero)
                {
                    continue;
                }

                foreach (var (key, message) in messages)
                {
                    if (message.ValueType == KVValueType.Collection && GetValue(message, "sound") is { Length: > 0 } sound)
                    {
                        hero.ChatWheel.Add(new ChatWheelLine(key, sound, GetValue(message, "persona") == "1"));
                    }
                }
            }
        }

        /// <summary>
        /// Reads the model each hero stands on in the loadout screen. Heroes without a portrait of their own there, or
        /// whose portrait names no model, stand on the default entry's.
        /// </summary>
        private static void LoadPedestals(Package package, List<HeroDefinition> heroes)
        {
            KVObject? root;

            try
            {
                root = ReadKeyValues(package, LoadoutPortraitsPath);
            }
            catch (Exception e)
            {
                // Only replacing the pedestal depends on it
                Log.Warn(nameof(ItemsGameCatalog), $"Failed to read \"{LoadoutPortraitsPath}\": {e.Message}");
                return;
            }

            if (root == null)
            {
                return;
            }

            static string? GetPedestal(KVObject root, string key)
                => root.GetSubCollection(key) is { ValueType: KVValueType.Collection } portrait
                    ? NullIfEmpty(GetValue(portrait, "PortraitBackgroundModel"))
                    : null;

            var defaultPedestal = GetPedestal(root, "default_entity_replacement");

            foreach (var hero in heroes)
            {
                var pedestal = GetPedestal(root, hero.Name);

                hero.Pedestal = pedestal ?? defaultPedestal;
                hero.SharesPedestal = pedestal == null || pedestal.Equals(defaultPedestal, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static Dictionary<string, string> LoadLocalization(Package package)
        {
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in LocalizationPaths)
            {
                KVObject? root;

                try
                {
                    // Localized text quotes html attributes with escaped quotes
                    root = ReadKeyValues(package, path, new KVSerializerOptions { HasEscapeSequences = true });
                }
                catch (Exception e)
                {
                    // Names fall back to the raw keys, which is still usable
                    Log.Warn(nameof(ItemsGameCatalog), $"Failed to read \"{path}\": {e.Message}");
                    continue;
                }

                if (root?.GetSubCollection("Tokens") is not { ValueType: KVValueType.Collection } fileTokens)
                {
                    continue;
                }

                foreach (var (key, value) in fileTokens)
                {
                    if (ToText(value) is { } text)
                    {
                        tokens.TryAdd(key, text);
                    }
                }
            }

            return tokens;
        }

        private static string? Localize(Dictionary<string, string> localization, string? token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var key = token.StartsWith('#', StringComparison.Ordinal) ? token[1..] : token;

            return localization.TryGetValue(key, out var text) && text.Length > 0 ? text : null;
        }

        private static KVObject? ReadKeyValues(Package package, string path, KVSerializerOptions? options = null)
        {
            var entry = package.FindEntry(path);

            if (entry == null)
            {
                return null;
            }

            using var stream = package.GetMemoryMappedStreamIfPossible(entry);

            return KVSerializer.Create(KVSerializationFormat.KeyValues1Text).Deserialize(stream, options ?? KVSerializerOptions.DefaultOptions);
        }

        /// <summary>
        /// Reads a value as text. The KV1 reader turns numeric looking values into numbers, which the script's own
        /// meaning does not care about, e.g. "baseitem" "1" or "style" "0".
        /// </summary>
        private static string? GetValue(KVObject data, string key)
            => data.TryGetValue(key, out var value) ? ToText(value) : null;

        private static string? ToText(KVObject value)
            => value.ValueType is KVValueType.Collection or KVValueType.Array or KVValueType.Null ? null : value.ToString();

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

        [GeneratedRegex(@"\beffect:\s*(\d+)", RegexOptions.CultureInvariant)]
        private static partial Regex UnusualEffectRegex();

        /// <summary>
        /// Resolves "#base" includes relative to the folder of the script that declares them.
        /// </summary>
        private sealed class PackageIncludeLoader(Package package, string folder) : IIncludedFileLoader
        {
            public Stream OpenFile(string filePath)
            {
                var path = $"{folder}/{filePath.Replace('\\', '/')}";
                var entry = package.FindEntry(path) ?? throw new FileNotFoundException($"\"{path}\" was not found in the package");

                return package.GetMemoryMappedStreamIfPossible(entry);
            }
        }
    }
}
