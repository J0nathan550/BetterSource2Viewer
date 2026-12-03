using System.Linq;
using System.Text.RegularExpressions;

namespace GUI.Types.Exporter.CharacterAssets
{
    /// <summary>
    /// An item equipped in one of the hero's slots, in one of its styles.
    /// </summary>
    /// <param name="SkinOverride">The material group picked by hand instead of the one the item and its style show.</param>
    /// <param name="Unusual">The unusual effect the item plays on its model, for items that come in unusual versions.</param>
    sealed record EquippedItem(EconItem Item, int Style, int? SkinOverride = null, UnusualEffect? Unusual = null)
    {
        /// <summary>
        /// The item's asset modifiers that apply in the chosen style, followed by the one that creates its unusual effect.
        /// </summary>
        public IEnumerable<AssetModifier> Modifiers
        {
            get
            {
                var modifiers = Item.AssetModifiers.Where(modifier => modifier.Style == null || modifier.Style == Style);

                return Unusual == null
                    ? modifiers
                    : modifiers.Append(new AssetModifier("particle_create", null, Unusual.Particle, null, LoadoutOnly: false) { IsUnusual = true });
            }
        }

        /// <summary>
        /// The material group the item's model is shown with.
        /// </summary>
        public int Skin => SkinOverride ?? DefaultSkin;

        /// <summary>
        /// The material group the item shows its model with in the chosen style, when none is picked by hand. Items
        /// without a model of their own show the one they swap the hero's for, with the skin <see cref="ModelSkin"/> picks.
        /// </summary>
        public int DefaultSkin => (Model == null ? ModelSkin : null)
            ?? Item.Styles.FirstOrDefault(style => style.Index == Style)?.Skin
            ?? Item.Skin;

        /// <summary>
        /// The item's own model in the chosen style, since styles can come as models of their own, or null when the item
        /// has none.
        /// </summary>
        public string? Model => Item.Styles.FirstOrDefault(style => style.Index == Style)?.Model ?? Item.ModelPlayer;

        /// <summary>
        /// The material group the item's "model_skin" modifier picks for the hero's model in the chosen style, which
        /// can differ from the style's own skin, e.g. an arcana whose styles are skins 1 and 2 of the model it swaps in.
        /// </summary>
        public int? ModelSkin => Modifiers
            .LastOrDefault(static modifier => modifier is { Type: "model_skin", Asset: null, LoadoutOnly: false, Value: not null })?
            .Value;

        /// <summary>
        /// The chosen style's name, or null when the item has only the one look.
        /// </summary>
        public string? StyleName => Item.Styles.Count > 1 ? Item.Styles.FirstOrDefault(style => style.Index == Style)?.Name : null;
    }

    /// <summary>
    /// A particle an equipped item creates on the hero or on its own model, like an ambient effect.
    /// </summary>
    sealed record CreatedEffect(EquippedItem Item, AssetModifier Modifier)
    {
        /// <summary>The particle, as a package source path.</summary>
        public string Particle => CharacterLoadout.NormalizePath(Modifier.Modifier!);

        /// <summary>Whether this is the item's unusual effect, see <see cref="EquippedItem.Unusual"/>.</summary>
        public bool IsUnusual => Modifier.IsUnusual;
    }

    /// <summary>
    /// Where the models worn in the persona's slots go, see <see cref="CharacterLoadout.PersonaModels"/>.
    /// </summary>
    /// <param name="Targets">The default model of the hero's own slots each persona item's model is written over.</param>
    /// <param name="Hidden">The default models of the hero's own slots no persona item is written over.</param>
    sealed record PersonaModelTargets(Dictionary<EquippedItem, string> Targets, List<string> Hidden);

    /// <summary>
    /// A hero with the items it wears, and what that makes it look like: which model the hero ends up with, and which
    /// model each item shows once other items have swapped it.
    /// </summary>
    sealed partial class CharacterLoadout
    {
        /// <summary>
        /// The body group the game switches on every model the hero wears to the arcana level, which is how arcanas pick
        /// their style's meshes and hide the parts of other items they replace.
        /// </summary>
        public const string ArcanaBodyGroup = "arcana";

        private readonly Dictionary<string, string> defaultModels;
        private readonly Dictionary<string, HeroSlot> slots;
        private readonly Dictionary<string, string> unitModels;
        private readonly Dictionary<string, List<string>> slotUnitModels;
        private readonly HashSet<string> itemModels;

        /// <summary>The slots whose default item the game combines into the hero's model.</summary>
        private readonly HashSet<string> combinedDefaultSlots = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The default item's models for the hero's other models, by slot, see <see cref="GetVariantModelSwaps"/>.</summary>
        private readonly Dictionary<string, List<string>> defaultVariantModels = new(StringComparer.OrdinalIgnoreCase);

        public HeroDefinition Hero { get; }
        public IReadOnlyList<EquippedItem> Items { get; }

        private CharacterLoadout(HeroDefinition hero, IReadOnlyList<EquippedItem> items, Dictionary<string, string> defaultModels,
            Dictionary<string, HeroSlot> slots, Dictionary<string, string> unitModels, Dictionary<string, List<string>> slotUnitModels,
            HashSet<string> itemModels)
        {
            Hero = hero;
            Items = items;
            this.defaultModels = defaultModels;
            this.slots = slots;
            this.unitModels = unitModels;
            this.slotUnitModels = slotUnitModels;
            this.itemModels = itemModels;
        }

        public static CharacterLoadout Create(ItemsGameCatalog catalog, HeroDefinition hero, IReadOnlyList<EquippedItem> items)
        {
            var defaultModels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var slotVariantModels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var slots = new Dictionary<string, HeroSlot>(StringComparer.OrdinalIgnoreCase);
            var unitModels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var slotUnitModels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var combinedDefaultSlots = new List<string>();

            foreach (var slot in catalog.GetSlots(hero))
            {
                slots.TryAdd(slot.Name, slot);

                if (catalog.GetDefaultItem(hero, slot.Name) is { ModelPlayer: { } model } defaultItem)
                {
                    defaultModels[slot.Name] = model;
                    slotVariantModels[slot.Name] = defaultItem.VariantModelPlayers;

                    if (!defaultItem.SkipModelCombine)
                    {
                        combinedDefaultSlots.Add(slot.Name);
                    }
                }

                foreach (var unit in slot.Units ?? [])
                {
                    var versions = catalog.GetUnitModels(unit).ToList();

                    if (versions.Count == 0)
                    {
                        continue;
                    }

                    // Items dress the unit by the name the slot gives it too, which units with a version per level lack
                    unitModels.TryAdd(unit, versions[0].Value);

                    foreach (var (version, unitModel) in versions)
                    {
                        unitModels.TryAdd(version, unitModel);
                    }

                    if (!slotUnitModels.TryGetValue(slot.Name, out var models))
                    {
                        models = [];
                        slotUnitModels.Add(slot.Name, models);
                    }

                    models.AddRange(versions.Select(static version => version.Value));
                }
            }

            // Refits other items swap in count too, since swaps can chain
            var itemModels = catalog.GetItems(hero)
                .SelectMany(static item => item.Styles.Select(static style => style.Model)
                    .Append(item.ModelPlayer)
                    .Concat(item.AssetModifiers.Where(static modifier => modifier.Type == "model").Select(static modifier => modifier.Modifier)))
                .OfType<string>()
                .Select(NormalizePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Saved loadouts may still have one, the taunt animations stay in the model as the hero's own
            items = [.. items.Where(static item => !ItemsGameCatalog.IsTauntSlot(item.Item.Slot))];

            var loadout = new CharacterLoadout(hero, items, defaultModels, slots, unitModels, slotUnitModels, itemModels)
            {
                Sets = catalog.GetSets(hero),
            };
            loadout.combinedDefaultSlots.UnionWith(combinedDefaultSlots);

            foreach (var (slot, models) in slotVariantModels)
            {
                loadout.defaultVariantModels[slot] = models;
            }

            return loadout;
        }

        /// <summary>
        /// Models the equipped items give the units the hero creates, e.g. a different boar for Beastmaster, with the
        /// unit's own model they replace.
        /// </summary>
        public IEnumerable<(EquippedItem Item, string Model, string DefaultModel)> UnitModelSwaps => Items
            .SelectMany(item => item.Modifiers
                .Where(modifier => modifier.Type == "entity_model" && IsModelPath(modifier.Modifier)
                    && modifier.Asset != null && unitModels.ContainsKey(modifier.Asset))
                .Select(modifier => (Item: item, Model: modifier.Modifier!, DefaultModel: unitModels[modifier.Asset!])))
            .DistinctBy(static swap => swap.DefaultModel, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The own model of a unit the hero creates, or null when the entity name is not one of them.
        /// </summary>
        public string? GetUnitModel(string? entity) => entity != null ? unitModels.GetValueOrDefault(entity) : null;

        /// <summary>
        /// Models the equipped items give the hero's other variants, e.g. Tiny's at each Grow level past the first, with
        /// the variant's own model they replace. The first variant is the hero's own model, see <see cref="HeroModel"/>.
        /// </summary>
        public IEnumerable<(EquippedItem Item, string Model, string DefaultModel)> VariantModelSwaps => Items
            .SelectMany(item => item.Modifiers
                .Where(static modifier => modifier.Type == "entity_model" && IsModelPath(modifier.Modifier))
                .Select(modifier => (Item: item, Model: modifier.Modifier!, DefaultModel: GetVariantModel(modifier.Asset))))
            .Where(static swap => swap.DefaultModel != null)
            .Select(static swap => (swap.Item, swap.Model, DefaultModel: swap.DefaultModel!))
            .DistinctBy(static swap => swap.DefaultModel, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The model of the hero's variant past the first that an entity name stands for, or null for other names.
        /// </summary>
        private string? GetVariantModel(string? entity)
        {
            for (var variant = 1; variant < Hero.VariantModels.Count; variant++)
            {
                if (Hero.GetVariantName(variant).Equals(entity, StringComparison.OrdinalIgnoreCase))
                {
                    return Hero.VariantModels[variant];
                }
            }

            return null;
        }

        /// <summary>
        /// Whether items swap the hero's own model by the entity name: the hero's, or its first variant's.
        /// </summary>
        public bool IsHeroEntity(string? entity)
            => Hero.Name.Equals(entity, StringComparison.OrdinalIgnoreCase)
                || (Hero.VariantModels.Count > 1 && Hero.GetVariantName(0).Equals(entity, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Models of the hero's abilities that the equipped items swap, e.g. the mound Nyx Assassin burrows into,
        /// Tidehunter's fish or the animal Shadow Shaman's hex turns targets into, with the game's own model they
        /// replace. Unlike swaps of other items' models, these apply whatever else is equipped. Only the hero's own
        /// models count: refits of item models no item of the hero wears, e.g. a pedestal, still need that item.
        /// </summary>
        public IEnumerable<(EquippedItem Item, string Model, string DefaultModel)> AbilityModelSwaps => Items
            .SelectMany(item => item.Modifiers
                .Where(static modifier => modifier.Type is "model" or "hex_model" && IsModelPath(modifier.Modifier))
                .Select(modifier => (Item: item, Model: modifier.Modifier!, DefaultModel: GetAbilityModel(modifier))))
            .Where(static swap => swap.DefaultModel != null)
            .Select(static swap => (swap.Item, swap.Model, DefaultModel: swap.DefaultModel!))
            .DistinctBy(static swap => swap.DefaultModel, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The model of the hero's own that a swap replaces, or null when it swaps another item's model. Hex swaps name
        /// the model, e.g. Lion's frog, or only "hex" for the hero's own.
        /// </summary>
        private string? GetAbilityModel(AssetModifier modifier)
        {
            if (modifier.Type == "hex_model")
            {
                return IsModelPath(modifier.Asset) ? modifier.Asset : Hero.HexModel;
            }

            return IsModelPath(modifier.Asset)
                && NormalizePath(modifier.Asset!).StartsWith("models/heroes/", StringComparison.OrdinalIgnoreCase)
                && !itemModels.Contains(NormalizePath(modifier.Asset!))
                && !IsSamePath(modifier.Asset, Hero.Model)
                    ? modifier.Asset
                    : null;
        }

        /// <summary>
        /// The units' own models, for the units of slots something is equipped in that no item gives another model.
        /// </summary>
        public IEnumerable<string> UnitDefaultModels
        {
            get
            {
                var swapped = UnitModelSwaps.Select(static swap => swap.DefaultModel).ToHashSet(StringComparer.OrdinalIgnoreCase);

                return Items
                    .SelectMany(item => slotUnitModels.GetValueOrDefault(item.Item.Slot) ?? [])
                    .Where(model => !swapped.Contains(model))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// The model the hero wears in the slot when nothing else is equipped, if it has one.
        /// </summary>
        public string? GetDefaultModel(string slot) => defaultModels.GetValueOrDefault(slot);

        /// <summary>
        /// The item's models for the hero's other models paired with those of the slot's default item, e.g. Night
        /// Stalker's night versions, see <see cref="EconItem.VariantModelPlayers"/>.
        /// </summary>
        public IEnumerable<(int Variant, string Model, string DefaultModel)> GetVariantModelSwaps(EquippedItem item)
        {
            var defaults = defaultVariantModels.GetValueOrDefault(item.Item.Slot) ?? [];

            return item.Item.VariantModelPlayers
                .Zip(defaults)
                .Select(static (pair, index) => (Variant: index + 1, Model: pair.First, DefaultModel: pair.Second))
                .Where(static swap => !IsSamePath(swap.Model, swap.DefaultModel));
        }

        /// <summary>
        /// Whether the game combines the slot's default item into the hero's model. It goes by the equipped item, which
        /// for a mod is always the default one, so an item written over it is combined too, even one the game keeps apart.
        /// </summary>
        public bool IsDefaultCombined(string slot) => combinedDefaultSlots.Contains(slot);

        /// <summary>
        /// Whether an equipped item turns the hero into its persona, which wears the items of its own slots instead of
        /// the hero's, see <see cref="IsPersonaSlot"/>.
        /// </summary>
        public bool IsPersona => Items.Any(static item => item.Modifiers.Any(static modifier => modifier.Type == "persona"));

        /// <summary>
        /// Slots of the hero's persona, which only apply while the persona is equipped, e.g. "weapon_persona_1" mirrors
        /// "weapon".
        /// </summary>
        public static bool IsPersonaSlot(string slot) => PersonaSlotRegex().IsMatch(slot);

        /// <summary>
        /// Whether the game applies what the item does to the hero by itself. It equips the default items of the hero's
        /// own slots, but not those of the persona's, which only a persona item switches to.
        /// </summary>
        public bool IsAppliedByGame(EquippedItem item) => item.Item.IsDefault && !(IsPersona && IsPersonaSlot(item.Item.Slot));

        /// <summary>
        /// With the persona equipped, where the models worn in its slots go. The game only has the hero wear the default
        /// items of its own slots, so the persona's models are written over those: each over the one of the slot it
        /// mirrors, the rest over the ones left in slot order. Those still left would show on the persona, so they get
        /// hidden. Null without the persona.
        /// </summary>
#pragma warning disable WFO2000 // Built from the loadout on each read on purpose
        public PersonaModelTargets? PersonaModels
        {
            get
            {
                if (!IsPersona)
                {
                    return null;
                }

                var free = slots.Values
                    .Where(slot => slot.WornByHero && !IsPersonaSlot(slot.Name) && defaultModels.ContainsKey(slot.Name))
                    .OrderBy(static slot => slot.Index)
                    .Select(slot => (slot.Name, Model: defaultModels[slot.Name]))
                    .ToList();

                var worn = Items.Where(item => IsPersonaSlot(item.Item.Slot) && IsWornByHero(item.Item.Slot) && GetItemModel(item) != null).ToList();
                var targets = new Dictionary<EquippedItem, string>();

                foreach (var item in worn)
                {
                    var mirrored = PersonaSlotRegex().Replace(item.Item.Slot, string.Empty);
                    var index = free.FindIndex(slot => slot.Name.Equals(mirrored, StringComparison.OrdinalIgnoreCase));

                    if (index >= 0)
                    {
                        targets.Add(item, free[index].Model);
                        free.RemoveAt(index);
                    }
                }

                foreach (var item in worn.Where(item => !targets.ContainsKey(item)))
                {
                    if (free.Count == 0)
                    {
                        break;
                    }

                    targets.Add(item, free[0].Model);
                    free.RemoveAt(0);
                }

                return new PersonaModelTargets(targets, [.. free.Select(static slot => slot.Model)]);
            }
        }
#pragma warning restore WFO2000

        /// <summary>
        /// Whether items of the slot are worn on the hero's body, see <see cref="HeroSlot.WornByHero"/>.
        /// </summary>
        public bool IsWornByHero(string slot) => slots.GetValueOrDefault(slot)?.WornByHero ?? true;

        /// <summary>
        /// The arcana level the equipped items' styles set, 0 without an arcana.
        /// </summary>
        public int ArcanaLevel => Items
            .SelectMany(static item => item.Modifiers)
            .Where(static modifier => modifier.Type == "arcana_level")
            .Select(static modifier => modifier.Value ?? 0)
            .DefaultIfEmpty(0)
            .Max();

        /// <summary>
        /// The particles the equipped items create in game, leaving out the ones only shown in the loadout screen.
        /// </summary>
        public IEnumerable<CreatedEffect> CreatedEffects => Items
            .SelectMany(static item => item.Modifiers
                .Where(static modifier => modifier is { Type: "particle_create", LoadoutOnly: false, Modifier: { } particle }
                    && particle.EndsWith(".vpcf", StringComparison.OrdinalIgnoreCase))
                .Select(modifier => new CreatedEffect(item, modifier)))
            .DistinctBy(static effect => (effect.Item, effect.Particle));

        /// <summary>
        /// The particles the equipped items only create in the loadout screen, e.g. the eye of Rictus Ripper's demon form,
        /// which are exported only when ticked by hand, see <see cref="CharacterExportOptions.ItemEffects"/>.
        /// </summary>
        public IEnumerable<CreatedEffect> LoadoutOnlyEffects => Items
            .SelectMany(static item => item.Modifiers
                .Where(static modifier => modifier is { Type: "particle_create", LoadoutOnly: true, Modifier: { } particle }
                    && particle.EndsWith(".vpcf", StringComparison.OrdinalIgnoreCase))
                .Select(modifier => new CreatedEffect(item, modifier)))
            .DistinctBy(static effect => (effect.Item, effect.Particle));

        /// <summary>
        /// The control points the equipped items set on particles, by particle as a package source path and then by
        /// control point, e.g. the color an arcana style gives its effects.
        /// </summary>
        public Dictionary<string, Dictionary<int, Vector3>> ParticleControlPoints
        {
            get
            {
                var controlPoints = new Dictionary<string, Dictionary<int, Vector3>>(StringComparer.OrdinalIgnoreCase);

                foreach (var modifier in Items.SelectMany(static item => item.Modifiers))
                {
                    if (modifier is not { LoadoutOnly: false, ControlPoint: { } controlPoint, Asset: { } particle }
                        || !particle.EndsWith(".vpcf", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var path = NormalizePath(particle);

                    if (!controlPoints.TryGetValue(path, out var values))
                    {
                        values = [];
                        controlPoints.Add(path, values);
                    }

                    values[controlPoint.Number] = controlPoint.Value;
                }

                return controlPoints;
            }
        }

        /// <summary>
        /// Whether the game shows an effect with the equipped items. Items made to go with an arcana come with a version
        /// of the effect for each arcana level, and the one for the closest level at or below the equipped one shows,
        /// e.g. an arm's glow for arcana level 1 also shows at level 2 when there is none made for it.
        /// </summary>
        public bool IsShown(CreatedEffect effect)
        {
            if (effect.Modifier.RequiredArcanaLevel is not { } required)
            {
                return true;
            }

            var arcanaLevel = ArcanaLevel;
            var shownLevel = effect.Item.Modifiers
                .Where(modifier => modifier.Type == effect.Modifier.Type && modifier.RequiredArcanaLevel <= arcanaLevel)
                .Max(static modifier => modifier.RequiredArcanaLevel);

            return required == shownLevel;
        }

        /// <summary>
        /// The body group choices the equipped items set on a model, by body group name. The arcana body group is
        /// always included, so models that have one get it set to <see cref="ArcanaLevel"/>.
        /// </summary>
        public Dictionary<string, int> GetBodyGroupChoices(string model)
        {
            var choices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [ArcanaBodyGroup] = ArcanaLevel,
            };

            foreach (var modifier in Items.SelectMany(static item => item.Modifiers))
            {
                if (modifier is { Type: "bodygroup_visibility", Modifier: { Length: > 0 } bodyGroup, Value: { } value } && IsSamePath(modifier.Asset, model))
                {
                    choices[bodyGroup] = value;
                }
            }

            return choices;
        }

        /// <summary>
        /// Models the equipped items add to the hero besides their own, which have no slot of their own.
        /// </summary>
        public IEnumerable<(EquippedItem Item, string Model)> AdditionalWearables => Items
            .SelectMany(static item => item.Modifiers
                .Where(static modifier => modifier.Type == "additional_wearable" && IsModelPath(modifier.Asset))
                .Select(modifier => (item, modifier.Asset!)));

        /// <summary>
        /// The models the hero is shown with: its own model or the one an item swaps it for, the ones items swap its other
        /// variants for, then the models of the items it wears, as package source paths.
        /// </summary>
        public IEnumerable<string> WornModels => new[] { HeroModel }
            .Concat(VariantModelSwaps.Select(static swap => swap.Model))
            .Concat(Items.Where(item => IsWornByHero(item.Item.Slot)).Select(GetItemModel))
            .OfType<string>()
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The models the hero stands on in the loadout screen, which the equipped items bring, with the material group
        /// the item's style shows them with.
        /// </summary>
        public IEnumerable<(string Model, int Skin)> Pedestals => Items
            .SelectMany(static item => item.Modifiers)
            .Where(static modifier => modifier.Type == "portrait_background_model" && IsModelPath(modifier.Asset))
            .Select(static modifier => (Model: modifier.Asset!, Skin: modifier.Value ?? 0))
            .DistinctBy(static pedestal => pedestal.Model, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The version of an icon the equipped items show, the game's own one when none of them swaps it.
        /// </summary>
        public IconChoice GetIcon(IconSlot slot)
        {
            // The persona's icons are the base the items worn in its slots swap again, e.g. a persona helmet's own
            // ability icon, however the slots are ordered
            var icon = Items
                .OrderByDescending(static item => item.Modifiers.Any(static modifier => modifier.Type == "persona"))
                .SelectMany(static item => item.Modifiers)
                .LastOrDefault(modifier => modifier.Type == slot.ModifierType && modifier.Modifier != null
                    && string.Equals(modifier.Asset, slot.SwappedAsset, StringComparison.OrdinalIgnoreCase))?
                .Modifier;

            return slot.Choices.FirstOrDefault(choice => choice.Icon.Equals(icon, StringComparison.OrdinalIgnoreCase)) ?? slot.Default;
        }

        /// <summary>
        /// The version of a sound event the equipped items play, the game's own one when none of them swaps it.
        /// </summary>
        public SoundChoice GetSound(SoundSlot slot)
        {
            var sound = Items
                .SelectMany(static item => item.Modifiers)
                .LastOrDefault(modifier => modifier is { Type: "sound", LoadoutOnly: false, Modifier: not null }
                    && string.Equals(modifier.Asset, slot.Event, StringComparison.OrdinalIgnoreCase))?
                .Modifier;

            return slot.Choices.FirstOrDefault(choice => choice.Event.Equals(sound, StringComparison.OrdinalIgnoreCase)) ?? slot.Default;
        }

        /// <summary>
        /// The response criteria the equipped items set, which switches the hero to another voice, e.g. an arcana's, or
        /// null when the hero keeps its own.
        /// </summary>
        public string? VoiceCriteria => Items
            .SelectMany(static item => item.Modifiers)
            .LastOrDefault(static modifier => modifier is { Type: "response_criteria", LoadoutOnly: false, Asset.Length: > 0 })?
            .Asset;

        /// <summary>
        /// The item that swaps the hero's own model, such as an arcana or a persona.
        /// </summary>
        public EquippedItem? HeroModelItem => Items.LastOrDefault(item => GetHeroModelSwap(item) != null);

        /// <summary>
        /// The model the hero is shown with.
        /// </summary>
        public string? HeroModel => HeroModelItem is { } item ? GetHeroModelSwap(item) : Hero.Model;

        /// <summary>
        /// How much bigger the worn items make the hero in matches than its own scale, e.g. a persona's model made at
        /// another size. The game only applies it with the items equipped, so it has to be in the models written over the
        /// hero's. 1 when no item changes it.
        /// </summary>
        public float HeroScale => Items
            .Where(item => !IsAppliedByGame(item))
            .SelectMany(static item => item.Modifiers)
            .LastOrDefault(modifier => modifier is { Type: "hero_scale", LoadoutOnly: false, ModelScale: > 0 } && (modifier.Asset == null || IsHeroEntity(modifier.Asset)))?
            .ModelScale / Hero.ModelScale ?? 1f;

        /// <summary>
        /// The material group of the hero's model. The item that swaps the hero's model picks it with its "model_skin"
        /// modifier, or else its style's skin applies to that model, and to the hero's own model when the item has no
        /// model of its own. Items can also pick the hero's skin while wearing a model of their own, e.g. an arcana hair
        /// that sets the hero's body alight.
        /// </summary>
        public int HeroSkin => HeroModelItemSkin is { } skin and not 0
            ? skin
            : HeroSkinModifier
                ?? Items.LastOrDefault(item => item.Model == null && item.Skin != 0 && IsWornByHero(item.Item.Slot))?.Skin
                ?? 0;

        // A style's skin is for the item's own model when it has one, e.g. an arcana weapon that also swaps the hero's
        private int? HeroModelItemSkin => HeroModelItem is not { } item
            ? null
            : item.Model == null ? item.Skin : item.ModelSkin ?? item.Skin;

        private int? HeroSkinModifier => Items
            .Where(item => IsWornByHero(item.Item.Slot))
            .SelectMany(static item => item.Modifiers)
            .LastOrDefault(static modifier => modifier is { Type: "model_skin", Asset: null, LoadoutOnly: false, Value: > 0 })?
            .Value;

        /// <summary>
        /// The activity modifiers applied to the hero's models: <see cref="PickedActivityModifiers"/> when set, otherwise
        /// <see cref="WornActivityModifiers"/>.
        /// </summary>
        public List<ActivityModifier> ActivityModifiers => PickedActivityModifiers is { } picked ? [.. picked] : WornActivityModifiers;

        /// <summary>
        /// The activity modifiers to apply in place of the ones the worn items set, e.g. leaving out an arcana head's or
        /// adding the attack of a totem that is not worn. Null applies <see cref="WornActivityModifiers"/>.
        /// </summary>
        public IReadOnlyList<ActivityModifier>? PickedActivityModifiers { get; set; }

        /// <summary>The item sets the hero's items belong to, see <see cref="GetSetMates"/>.</summary>
        public IReadOnlyList<ItemSet> Sets { get; init; } = [];

        /// <summary>
        /// The other equipped items of the sets an item belongs to, or named as parts of the same set, e.g. "Rictus Ripper -
        /// Head" for "Rictus Ripper - Demon", which is sold apart from the set.
        /// </summary>
        public IEnumerable<EquippedItem> GetSetMates(EquippedItem item)
        {
            static string? GetSetName(string name) => name.LastIndexOf(" - ", StringComparison.Ordinal) is > 0 and var dash ? name[..dash] : null;

            var setName = GetSetName(item.Item.Name);

            return Items.Where(other => other != item
                && (Sets.Any(set => set.Items.Contains(item.Item) && set.Items.Contains(other.Item))
                    || (setName != null && setName.Equals(GetSetName(other.Item.Name), StringComparison.OrdinalIgnoreCase))));
        }

        /// <summary>
        /// The activity modifiers the items worn by the hero set on it, which make the hero play the sequences made for
        /// them, e.g. an arcana's spawn and teleport animations.
        /// </summary>
        public List<ActivityModifier> WornActivityModifiers => [.. Items
            .Where(item => IsWornByHero(item.Item.Slot))
            .SelectMany(static item => item.Modifiers)
            .Where(IsActivityModifier)
            .Select(ToActivityModifier)
            .Distinct()];

        /// <summary>Whether an item's asset modifier sets an activity modifier on the hero outside the loadout screen.</summary>
        public static bool IsActivityModifier(AssetModifier modifier) => modifier is { Type: "activity", LoadoutOnly: false, Modifier.Length: > 0 };

        /// <summary>The activity modifier an item's asset modifier sets, see <see cref="IsActivityModifier"/>.</summary>
        public static ActivityModifier ToActivityModifier(AssetModifier modifier) => new(
            modifier.Asset is null || modifier.Asset.Equals("ALL", StringComparison.OrdinalIgnoreCase) ? null : modifier.Asset,
            modifier.Modifier!);

        /// <summary>
        /// The model an item shows. Items can swap their own model for a style, and other items can swap it for a
        /// version made to fit them, e.g. a refit of a head that would clip with an arcana.
        /// </summary>
        public string? GetItemModel(EquippedItem item)
        {
            var model = item.Model;

            if (model == null)
            {
                return null;
            }

            foreach (var modifier in Items.SelectMany(static equipped => equipped.Modifiers))
            {
                if (modifier is { Type: "model", Modifier: not null } && IsSamePath(modifier.Asset, model))
                {
                    return modifier.Modifier;
                }
            }

            return model;
        }

        private string? GetHeroModelSwap(EquippedItem item)
            => item.Modifiers.LastOrDefault(modifier => modifier is { Type: "entity_model", Modifier: not null } && IsHeroEntity(modifier.Asset))?.Modifier;

        public static bool IsSamePath(string? a, string? b)
            => a != null && b != null && NormalizePath(a).Equals(NormalizePath(b), StringComparison.OrdinalIgnoreCase);

        private static bool IsModelPath(string? path) => path != null && path.EndsWith(".vmdl", StringComparison.OrdinalIgnoreCase);

        public static string NormalizePath(string path) => path.Replace('\\', '/').TrimStart('/');

        [GeneratedRegex(@"_persona_\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex PersonaSlotRegex();
    }
}
