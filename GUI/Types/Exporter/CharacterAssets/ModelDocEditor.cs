using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ValveKeyValue;
using ValveResourceFormat.IO;
using ValveResourceFormat.Particles;
using ValveResourceFormat.ResourceTypes;
using ValveResourceFormat.Serialization.KeyValues;

namespace GUI.Types.Exporter.CharacterAssets
{
    /// <summary>
    /// A particle a model creates itself, as its "particle_cfg_list" game data.
    /// </summary>
    /// <param name="Name">Full path of the particle system.</param>
    /// <param name="Config">The particle's control point configuration that places it on the model, empty when it has none.</param>
    sealed record ModelParticle(string Name, string Config);

    /// <summary>
    /// An activity modifier set on a model, which makes it play the sequences made for it over the other ones of the activity.
    /// </summary>
    /// <param name="Activity">The activity it applies to, e.g. "ACT_DOTA_TAUNT", or null when it applies to every activity.</param>
    /// <param name="Name">The modifier, e.g. "arcana".</param>
    sealed record ActivityModifier(string? Activity, string Name);

    /// <summary>
    /// A sequence of the game's model an exported one is written over, see <see cref="ModelDocEditor.MatchSequenceOrder"/>.
    /// </summary>
    /// <param name="Name">The sequence's name.</param>
    /// <param name="Activity">The activity it plays for, or null when only played by name.</param>
    /// <param name="Modifiers">The activity modifiers it is made for.</param>
    /// <param name="Looping">Whether it loops.</param>
    /// <param name="Delta">Whether it is an additive blend, e.g. the turns layered on runs.</param>
    /// <param name="Multi">Whether it blends several poses, e.g. by the angle an aim pose parameter gives.</param>
    sealed record OriginalSequence(string Name, string? Activity, IReadOnlyList<string> Modifiers, bool Looping, bool Delta = false, bool Multi = false)
    {
        /// <summary>The pose parameters it blends its poses by, e.g. "aim".</summary>
        public IReadOnlyList<string> PoseParameters { get; init; } = [];
    }

    /// <summary>
    /// Edits decompiled .vmdl files in place, keeping the rest of the text exactly as the model extractor wrote it.
    /// </summary>
    static partial class ModelDocEditor
    {
        /// <summary>
        /// A model with nothing in it, written over a model to hide it wherever the game shows it.
        /// </summary>
        public const string EmptyModel = """
            <!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc41:version{12fc9d44-453a-4ae4-b4d9-7e2ac0bbd4e0} -->
            {
            	rootNode =
            	{
            		_class = "RootNode"
            		children = [  ]
            		model_archetype = ""
            		primary_associated_entity = ""
            		anim_graph_name = ""
            		base_model_name = ""
            	}
            }

            """;

        // Game data lists of particles a model creates when it spawns
        private static readonly string[] ParticleListKeys = ["particles_list", "particle_cfg_list"];

        private static readonly char[] NameSeparators = ['_', '-', ' '];

        /// <summary>
        /// Makes a material group the default one, so the model shows that skin without anything picking it.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="skin">Index of the material group, 0 being the default one.</param>
        public static string MakeMaterialGroupDefault(string vmdl, int skin)
        {
            var groups = GetRootChildren(vmdl)
                .FirstOrDefault(static node => node.GetStringProperty("_class") == "MaterialGroupList")?
                .GetArray("children");

            if (groups == null || skin <= 0 || skin >= groups.Count)
            {
                throw new InvalidDataException($"The model has no material group {skin}");
            }

            var remaps = new List<MaterialRemap>();

            // The skin's remaps win over anything the default group already remapped the same material to
            AddRemaps(remaps, groups[skin]);
            AddRemaps(remaps, groups[0]);

            return SetDefaultRemaps(vmdl, remaps);
        }

        /// <summary>
        /// Adds material swaps to the model's default material group, creating the group when the model has none. Swaps
        /// the group already has for the same material are kept.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="materialRemaps">The material each material is swapped for.</param>
        public static string AddDefaultMaterialRemaps(string vmdl, IReadOnlyDictionary<string, string> materialRemaps)
        {
            if (materialRemaps.Count == 0)
            {
                return vmdl;
            }

            var remaps = new List<MaterialRemap>();
            var groups = GetRootChildren(vmdl)
                .FirstOrDefault(static node => node.GetStringProperty("_class") == "MaterialGroupList")?
                .GetArray("children");

            if (groups is { Count: > 0 })
            {
                AddRemaps(remaps, groups[0]);
            }

            foreach (var (from, to) in materialRemaps.OrderBy(static remap => remap.Key, StringComparer.OrdinalIgnoreCase))
            {
                AddRemap(remaps, new MaterialRemap("BaseMaterialRemap", from, to));
            }

            if (groups is { Count: > 0 })
            {
                return SetDefaultRemaps(vmdl, remaps);
            }

            var entries = new StringBuilder();

            foreach (var (remapClass, from, to) in remaps)
            {
                entries.Append(CultureInfo.InvariantCulture, $$"""

                    {
                        _class = "{{remapClass}}"
                        from = "{{from}}"
                        to = "{{to}}"
                    },
                    """);
            }

            var node = $$"""

                {
                    _class = "MaterialGroupList"
                    children =
                    [
                        {
                            _class = "DefaultMaterialGroup"
                            remaps =
                            [{{Indent(entries.ToString(), 4)}}
                            ]
                        },
                    ]
                },
                """;

            var rootChildren = RootNodeChildrenRegex().Match(vmdl);

            if (!rootChildren.Success)
            {
                throw new InvalidDataException("The model's root node was not found");
            }

            return Validate(vmdl.Insert(rootChildren.Index + rootChildren.Length, Indent(node, 3)));
        }

        /// <summary>
        /// Points a model at copies of materials kept elsewhere: the swaps of its material groups that go to one of them,
        /// and its meshes' own through swaps in the default group.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="copies">The copy of each material, by package source path.</param>
        public static string RedirectMaterials(string vmdl, IReadOnlyDictionary<string, string> copies)
        {
            if (copies.Count == 0)
            {
                return vmdl;
            }

            vmdl = RemapTargetRegex().Replace(vmdl, match => copies.TryGetValue(CharacterLoadout.NormalizePath(match.Groups["to"].Value), out var copy)
                ? $"{match.Groups["prefix"].Value}{copy}\""
                : match.Value);

            // Materials the default group already swaps keep that swap, its target was redirected above
            return AddDefaultMaterialRemaps(vmdl, copies);
        }

        /// <summary>
        /// Picks body group choices, like the game does when it switches a body group, e.g. the arcana one to the
        /// arcana level. The other choices are removed along with the meshes only they show, so the model shows the
        /// picked meshes without anything having to switch the body group. The arcana body group keeps its first choice
        /// too: a full mesh of the item the model shows by default, which <see cref="AddDefaultMaterialRemaps"/> gives
        /// the style's materials. Models reduced to the picked style alone render partly transparent in game.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="choices">The index of the choice to pick, by body group name. Groups the model does not have are skipped.</param>
        /// <param name="details">Receives a description of every choice that was picked.</param>
        /// <param name="keepArcanaDefault">
        /// Whether the arcana body group keeps its first choice. Without it the picked choice is all that is left, with
        /// its own materials, like the game shows the item at the arcana level, which models merged into another one
        /// need, e.g. Earthshaker's arcana head: <see cref="MergeModel"/> only takes the first choice of a body group.
        /// </param>
        public static string SelectBodyGroupChoices(string vmdl, IReadOnlyDictionary<string, int> choices, ICollection<string>? details = null,
            bool keepArcanaDefault = true)
        {
            var bodyGroups = GetBodyGroups(GetRootChildren(vmdl));
            var removedChoices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var removedMeshes = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (name, index) in choices)
            {
                var bodyGroup = bodyGroups.FirstOrDefault(group => group.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

                if (bodyGroup == null || bodyGroup.Choices.Count < 2)
                {
                    continue;
                }

                // Items with fewer choices than there are arcana levels show their last choice for the higher levels
                var picked = Math.Min(index, bodyGroup.Choices.Count - 1);

                // The first choice is the one shown already
                if (picked <= 0)
                {
                    continue;
                }

                var keepFirst = keepArcanaDefault && bodyGroup.Name.Equals(CharacterLoadout.ArcanaBodyGroup, StringComparison.OrdinalIgnoreCase);
                var kept = bodyGroup.Choices.Where((_, choiceIndex) => choiceIndex == picked || (keepFirst && choiceIndex == 0));

                var keptMeshes = bodyGroups
                    .Where(group => group != bodyGroup)
                    .SelectMany(static group => group.Choices)
                    .Concat(kept)
                    .SelectMany(static choice => choice.Meshes)
                    .ToHashSet(StringComparer.Ordinal);

                var others = bodyGroup.Choices.Where((_, choiceIndex) => choiceIndex != picked && !(keepFirst && choiceIndex == 0)).ToList();

                if (others.Count == 0)
                {
                    continue;
                }

                removedChoices[bodyGroup.Name] = [.. others.Select(static choice => choice.Name)];
                removedMeshes.UnionWith(others.SelectMany(static choice => choice.Meshes).Where(mesh => !keptMeshes.Contains(mesh)));

                details?.Add($"{bodyGroup.Name} body group shows {bodyGroup.Choices[picked].Name}");
            }

            if (removedChoices.Count == 0)
            {
                return vmdl;
            }

            var objects = FindObjects(vmdl);
            var spans = new List<(int Start, int End)>();

            foreach (var (start, end) in objects)
            {
                if (MeshReferenceRegex().Match(vmdl, start) is { Success: true } reference)
                {
                    if (removedMeshes.Contains(reference.Groups["name"].Value))
                    {
                        spans.Add((start, end));
                    }

                    continue;
                }

                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header)
                {
                    continue;
                }

                var nodeClass = header.Groups["class"].Value;
                var nodeName = header.Groups["name"].Value;

                if (nodeClass == "RenderMeshFile" && removedMeshes.Contains(nodeName))
                {
                    spans.Add((start, end));
                }
                else if (nodeClass == "BodyGroup" && removedChoices.TryGetValue(nodeName, out var removedChoiceNames))
                {
                    // Choices are only told apart within their own group, different groups often name them the same
                    foreach (var (choiceStart, choiceEnd) in objects)
                    {
                        if (choiceStart > start && choiceEnd <= end
                            && ObjectHeaderRegex().Match(vmdl, choiceStart) is { Success: true } choiceHeader
                            && choiceHeader.Groups["class"].Value == "BodyGroupChoice"
                            && removedChoiceNames.Contains(choiceHeader.Groups["name"].Value))
                        {
                            spans.Add((choiceStart, choiceEnd));
                        }
                    }
                }
            }

            foreach (var (start, end) in spans.OrderByDescending(static span => span.Start))
            {
                var lineStart = GetLineStart(vmdl, start);
                vmdl = vmdl.Remove(lineStart, GetLineEnd(vmdl, end) - lineStart);
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Picks body group choices like <see cref="SelectBodyGroupChoices"/>, but disables the other choices and the
        /// meshes only they show instead of removing them, so they can be turned back on in ModelDoc. Only their
        /// levels of detail references go, which the compiler rejects for disabled meshes. The "_dummy" choices, which
        /// hold another full copy of the item, are removed along with their meshes.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="choices">The index of the choice to pick, by body group name. Groups the model does not have are skipped.</param>
        /// <param name="details">Receives a description of every choice that was picked.</param>
        public static string DisableBodyGroupChoices(string vmdl, IReadOnlyDictionary<string, int> choices, ICollection<string>? details = null)
        {
            var bodyGroups = GetBodyGroups(GetRootChildren(vmdl));
            var disabledChoices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var removedChoices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var otherMeshes = new HashSet<string>(StringComparer.Ordinal);
            var keptMeshes = new HashSet<string>(StringComparer.Ordinal);

            foreach (var bodyGroup in bodyGroups)
            {
                var index = choices.FirstOrDefault(choice => choice.Key.Equals(bodyGroup.Name, StringComparison.OrdinalIgnoreCase)).Value;

                if (index <= 0 || bodyGroup.Choices.Count < 2)
                {
                    keptMeshes.UnionWith(bodyGroup.Choices.SelectMany(static choice => choice.Meshes));
                    continue;
                }

                // Items with fewer choices than there are arcana levels show their last choice for the higher levels
                var picked = bodyGroup.Choices[Math.Min(index, bodyGroup.Choices.Count - 1)];
                var others = bodyGroup.Choices.Where(choice => choice != picked).ToList();
                var dummies = others.Where(IsDummy).ToList();

                keptMeshes.UnionWith(picked.Meshes);
                otherMeshes.UnionWith(others.SelectMany(static choice => choice.Meshes));
                disabledChoices[bodyGroup.Name] = [.. others.Except(dummies).Select(static choice => choice.Name)];
                removedChoices[bodyGroup.Name] = [.. dummies.Select(static choice => choice.Name)];

                details?.Add($"{bodyGroup.Name} body group shows {picked.Name}" +
                    (others.Count > dummies.Count ? $", {others.Count - dummies.Count} other choices disabled" : string.Empty) +
                    (dummies.Count > 0 ? ", _dummy removed" : string.Empty));
            }

            if (disabledChoices.Count == 0)
            {
                return vmdl;
            }

            // Meshes of the choices that stay, even disabled, are only disabled
            var disabledChoiceMeshes = bodyGroups
                .Where(group => disabledChoices.ContainsKey(group.Name))
                .SelectMany(group => group.Choices.Where(choice => disabledChoices[group.Name].Contains(choice.Name)))
                .SelectMany(static choice => choice.Meshes)
                .ToHashSet(StringComparer.Ordinal);
            var removedMeshes = otherMeshes.Where(mesh => !keptMeshes.Contains(mesh) && !disabledChoiceMeshes.Contains(mesh)).ToHashSet(StringComparer.Ordinal);
            var disabledMeshes = otherMeshes.Where(mesh => !keptMeshes.Contains(mesh) && !removedMeshes.Contains(mesh)).ToHashSet(StringComparer.Ordinal);

            var objects = FindObjects(vmdl);
            var removals = new List<(int Start, int End)>();
            var disables = new List<Match>();

            void AddChoiceEdits(int start, int end, HashSet<string> names, bool remove)
            {
                // Choices are only told apart within their own group, different groups often name them the same
                foreach (var (choiceStart, choiceEnd) in objects)
                {
                    if (choiceStart > start && choiceEnd <= end
                        && ObjectHeaderRegex().Match(vmdl, choiceStart) is { Success: true } choiceHeader
                        && choiceHeader.Groups["class"].Value == "BodyGroupChoice"
                        && names.Contains(choiceHeader.Groups["name"].Value))
                    {
                        if (remove)
                        {
                            removals.Add((choiceStart, choiceEnd));
                        }
                        else if (!IsDisabled(choiceStart, choiceEnd))
                        {
                            disables.Add(choiceHeader);
                        }
                    }
                }
            }

            bool IsDisabled(int start, int end) => DisabledRegex().Match(vmdl, start, end - start).Success;

            foreach (var (start, end) in objects)
            {
                // Levels of detail cannot reference disabled meshes, the compiler does not know them
                if (MeshReferenceRegex().Match(vmdl, start) is { Success: true } reference)
                {
                    if (removedMeshes.Contains(reference.Groups["name"].Value) || disabledMeshes.Contains(reference.Groups["name"].Value))
                    {
                        removals.Add((start, end));
                    }

                    continue;
                }

                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header || !header.Groups["name"].Success)
                {
                    continue;
                }

                var nodeClass = header.Groups["class"].Value;
                var nodeName = header.Groups["name"].Value;

                if (nodeClass == "RenderMeshFile" && removedMeshes.Contains(nodeName))
                {
                    removals.Add((start, end));
                }
                else if (nodeClass == "RenderMeshFile" && disabledMeshes.Contains(nodeName) && !IsDisabled(start, end))
                {
                    disables.Add(header);
                }
                else if (nodeClass == "BodyGroup" && disabledChoices.TryGetValue(nodeName, out var disabledNames))
                {
                    AddChoiceEdits(start, end, disabledNames, remove: false);
                    AddChoiceEdits(start, end, removedChoices[nodeName], remove: true);
                }
            }

            var edits = removals
                .Select(span => (Start: GetLineStart(vmdl, span.Start), End: GetLineEnd(vmdl, span.End), Text: string.Empty))
                .Concat(disables.Select(header =>
                {
                    var index = header.Index + header.Length;
                    return (Start: index, End: index, Text: $"\n{new string('\t', GetIndentation(vmdl, header.Index) + 1)}disabled = true");
                }));

            foreach (var (start, end, text) in edits.OrderByDescending(static edit => edit.Start))
            {
                vmdl = string.Concat(vmdl.AsSpan(0, start), text, vmdl.AsSpan(end));
            }

            return Validate(vmdl);
        }

        private static bool IsDummy(BodyGroupChoiceNode choice)
            => choice.Name.Equals("_dummy", StringComparison.OrdinalIgnoreCase)
                || (choice.Meshes.Length > 0 && choice.Meshes.All(static mesh => mesh.Equals("_dummy", StringComparison.OrdinalIgnoreCase)));

        /// <summary>
        /// Makes the model play what it plays with activity modifiers set, without anything setting them. Of the sequences
        /// of an activity that only differ in those modifiers, the ones with the most of them win like they do in game:
        /// they lose the modifiers so they become the plain sequences, and the others no longer play for the activity.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="modifiers">The modifiers to apply.</param>
        /// <param name="details">Receives a description of what now plays.</param>
        public static string ApplyActivityModifiers(string vmdl, IReadOnlyCollection<ActivityModifier> modifiers, ICollection<string>? details = null)
        {
            if (modifiers.Count == 0)
            {
                return vmdl;
            }

            var objects = FindObjects(vmdl);
            var sequences = new List<(Group Activity, List<(string Name, int Start, int End)> Modifiers)>();

            foreach (var (start, end) in objects)
            {
                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header || header.Groups["class"].Value != "AnimFile")
                {
                    continue;
                }

                var children = objects.Where(child => child.Start > start && child.End <= end).ToList();
                var sequenceModifiers = new List<(string Name, int Start, int End)>();
                Group? activity = null;

                foreach (var (childStart, childEnd) in children)
                {
                    if (ObjectHeaderRegex().Match(vmdl, childStart) is { Success: true } childHeader
                        && childHeader.Groups["class"].Value == "ActivityModifier"
                        && ActivityNameRegex().Match(vmdl, childStart, childEnd - childStart) is { Success: true } modifierName)
                    {
                        sequenceModifiers.Add((modifierName.Groups["name"].Value, childStart, childEnd));
                    }
                }

                // The sequence's own activity, as opposed to its modifiers' names
                for (var match = ActivityNameRegex().Match(vmdl, start, end - start); match.Success; match = match.NextMatch())
                {
                    if (!children.Any(child => match.Index > child.Start && match.Index < child.End))
                    {
                        activity = match.Groups["name"];
                        break;
                    }
                }

                if (activity is { Length: > 0 })
                {
                    sequences.Add((activity, sequenceModifiers));
                }
            }

            var edits = new List<(int Start, int End)>();
            var appliedNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var played = 0;
            var replaced = 0;

            var candidates = sequences.Select(sequence =>
            {
                var active = modifiers
                    .Where(modifier => modifier.Activity == null || modifier.Activity.Equals(sequence.Activity.Value, StringComparison.OrdinalIgnoreCase))
                    .Select(static modifier => modifier.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var matched = sequence.Modifiers.Where(modifier => active.Contains(modifier.Name)).ToList();
                var others = sequence.Modifiers
                    .Where(modifier => !active.Contains(modifier.Name))
                    .Select(static modifier => modifier.Name.ToUpperInvariant())
                    .Order(StringComparer.Ordinal);

                return (sequence.Activity, sequence.Modifiers, Matched: matched, Key: $"{sequence.Activity.Value.ToUpperInvariant()}|{string.Join('|', others)}");
            });

            foreach (var group in candidates.GroupBy(static candidate => candidate.Key, StringComparer.Ordinal))
            {
                var best = group.Max(static candidate => candidate.Matched.Count);

                if (best == 0)
                {
                    continue;
                }

                foreach (var candidate in group)
                {
                    if (candidate.Matched.Count == best)
                    {
                        played++;
                        appliedNames.UnionWith(candidate.Matched.Select(static modifier => modifier.Name));
                        edits.AddRange(candidate.Matched.Select(modifier => (GetLineStart(vmdl, modifier.Start), GetLineEnd(vmdl, modifier.End))));
                    }
                    else
                    {
                        // Still there to be played by name, just not picked for the activity any more
                        replaced++;
                        edits.Add((candidate.Activity.Index, candidate.Activity.Index + candidate.Activity.Length));
                        edits.AddRange(candidate.Modifiers.Select(modifier => (GetLineStart(vmdl, modifier.Start), GetLineEnd(vmdl, modifier.End))));
                    }
                }
            }

            if (edits.Count == 0)
            {
                return vmdl;
            }

            foreach (var (start, end) in edits.OrderByDescending(static edit => edit.Start))
            {
                vmdl = vmdl.Remove(start, end - start);
            }

            details?.Add($"{played} sequences made for the {string.Join(", ", appliedNames)} activity modifiers play by default" +
                (replaced > 0 ? $" over {replaced} others" : string.Empty));

            return Validate(vmdl);
        }

        /// <summary>
        /// Adds another model's meshes to this one, for items that have no model of the hero's own to be written over
        /// but should still show on it. Wearables share the hero's skeleton, so their meshes follow it once they are
        /// part of it. Their attachments and the remaps of their default material group come along, so particles and
        /// skins they use keep working. Meshes the other model hides by default are left out.
        /// </summary>
        /// <param name="vmdl">The .vmdl text of the model that gets the meshes.</param>
        /// <param name="otherVmdl">The .vmdl text of the model whose meshes are added, already with its skin and body groups picked.</param>
        /// <param name="prefix">Prepended to the names of meshes that clash with this model's meshes.</param>
        public static string MergeModel(string vmdl, string otherVmdl, string prefix)
        {
            vmdl = AddCloth(vmdl, otherVmdl, prefix);

            var children = GetRootChildren(vmdl);
            var otherChildren = GetRootChildren(otherVmdl);

            var meshNames = GetNodeNames(children, "RenderMeshList");
            var attachmentNames = GetNodeNames(children, "AttachmentList");
            var lodGroups = GetLodGroups(children);
            var otherLodGroups = GetLodGroups(otherChildren);

            // Only the first choice of a body group is shown by default
            var hiddenMeshes = GetBodyGroups(otherChildren)
                .SelectMany(static group => group.Choices.Skip(1).SelectMany(static choice => choice.Meshes)
                    .Except(group.Choices[0].Meshes, StringComparer.Ordinal))
                .ToHashSet(StringComparer.Ordinal);

            var meshes = new StringBuilder();
            var attachments = new StringBuilder();
            var lodReferences = lodGroups.Select(static _ => new List<string>()).ToList();

            foreach (var (start, end) in FindObjects(otherVmdl))
            {
                if (ObjectHeaderRegex().Match(otherVmdl, start) is not { Success: true } header)
                {
                    continue;
                }

                var name = header.Groups["name"];

                if (header.Groups["class"].Value == "RenderMeshFile" && !hiddenMeshes.Contains(name.Value))
                {
                    var newName = meshNames.Contains(name.Value) ? $"{prefix}_{name.Value}" : name.Value;

                    meshes.Append('\n').Append(GetNodeText(otherVmdl, start, end, name, newName));

                    foreach (var lod in GetLodTargets(lodGroups, otherLodGroups, name.Value))
                    {
                        lodReferences[lod].Add(newName);
                    }
                }
                else if (header.Groups["class"].Value == "Attachment" && !attachmentNames.Contains(name.Value))
                {
                    attachments.Append('\n').Append(GetNodeText(otherVmdl, start, end, name, name.Value));
                }
            }

            if (meshes.Length == 0)
            {
                throw new InvalidDataException("The model has no meshes to add");
            }

            var renderMeshList = RenderMeshListChildrenRegex().Match(vmdl);

            if (!renderMeshList.Success)
            {
                throw new InvalidDataException("The model's render mesh list was not found");
            }

            var insertions = new List<(int Index, string Text)>
            {
                (renderMeshList.Index + renderMeshList.Length, meshes.ToString()),
            };

            if (attachments.Length > 0 && AttachmentListChildrenRegex().Match(vmdl) is { Success: true } attachmentList)
            {
                insertions.Add((attachmentList.Index + attachmentList.Length, attachments.ToString()));
            }

            var lodIndex = 0;

            foreach (var (start, end) in FindObjects(vmdl))
            {
                if (lodIndex >= lodGroups.Count
                    || ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header
                    || header.Groups["class"].Value is not ("LODGroup" or "LODGroupAll"))
                {
                    continue;
                }

                var references = lodReferences[lodIndex++];
                var meshReferences = MeshReferencesRegex().Match(vmdl, start, end - start);

                if (references.Count == 0 || !meshReferences.Success)
                {
                    continue;
                }

                var indent = new string('\t', GetIndentation(vmdl, start) + 2);
                var text = new StringBuilder();

                foreach (var reference in references)
                {
                    text.Append(CultureInfo.InvariantCulture, $"\n{indent}{{\n{indent}\tmesh_name = \"{reference}\"\n{indent}}},");
                }

                insertions.Add((meshReferences.Index + meshReferences.Length, text.ToString()));
            }

            foreach (var (index, text) in insertions.OrderByDescending(static insertion => insertion.Index))
            {
                vmdl = vmdl.Insert(index, text);
            }

            // Materials the other model's skin swaps have to be swapped on its meshes here too
            var otherRemaps = new List<MaterialRemap>();

            if (GetMaterialGroups(otherChildren) is [var otherDefaultGroup, ..])
            {
                AddRemaps(otherRemaps, otherDefaultGroup);
            }

            if (otherRemaps.Count > 0 && GetMaterialGroups(children) is not [_, ..])
            {
                // Without material groups of its own the model gets a default one for them, or they would be lost
                vmdl = AddDefaultMaterialRemaps(vmdl, otherRemaps.ToDictionary(static remap => remap.From, static remap => remap.To, StringComparer.OrdinalIgnoreCase));
            }
            else if (otherRemaps.Count > 0 && GetMaterialGroups(children) is [var defaultGroup, ..])
            {
                var remaps = new List<MaterialRemap>();
                AddRemaps(remaps, defaultGroup);

                foreach (var remap in otherRemaps)
                {
                    AddRemap(remaps, remap);
                }

                vmdl = SetDefaultRemaps(vmdl, remaps);
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Layers a model's constant layer, e.g. the blades Spectre's arcana keeps floating above her head, on its other
        /// sequences, when the model it is written over has none. The game plays an ACT_DOTA_CONSTANT_LAYER sequence over
        /// everything, but picks it from the original, which then plays nothing. Each sequence gets it in the frames its
        /// own AE_DOTA_SUPPRESS_CONSTANT_LAYER events leave it on, e.g. after an attack has thrown the blades.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="original">The original model's sequences.</param>
        /// <param name="frameCounts">The number of frames of each of this model's sequences, by name.</param>
        /// <param name="details">Receives a description of what was layered.</param>
        public static string AddConstantLayer(string vmdl, IReadOnlyList<OriginalSequence> original, IReadOnlyDictionary<string, int> frameCounts,
            ICollection<string>? details = null)
        {
            const string ConstantLayer = "ACT_DOTA_CONSTANT_LAYER";

            if (original.Any(static sequence => sequence.Activity == ConstantLayer))
            {
                return vmdl;
            }

            var nodes = GetAnimFiles(vmdl, blends: true);

            if (nodes.FirstOrDefault(static node => node.Activity == ConstantLayer) is not { } layer)
            {
                return vmdl;
            }

            var insertions = new List<(int Index, string Text)>();

            foreach (var node in nodes)
            {
                if (node.Activity is not { Length: > 0 } || node.Activity == ConstantLayer || node.Delta
                    || !frameCounts.TryGetValue(node.Name.Value, out var frames) || frames < 2)
                {
                    continue;
                }

                var last = frames - 1;
                var text = vmdl[node.Start..node.End];
                var events = SuppressConstantLayerRegex().Matches(text)
                    .Select(static match => (Frame: int.Parse(match.Groups["frame"].Value, CultureInfo.InvariantCulture), Suppress: match.Groups["suppress"].Value == "true"))
                    .OrderBy(static change => change.Frame)
                    .ToList();

                // The frames the layer is on in, it starts on until an event turns it off
                var windows = new List<(int Start, int End)>();
                var on = true;
                var start = 0;

                foreach (var (frame, suppress) in events.Append((Frame: last, Suppress: true)))
                {
                    var at = Math.Clamp(frame, 0, last);

                    if (on && suppress && at - start >= 2)
                    {
                        windows.Add((start, at));
                    }

                    if (on == suppress)
                    {
                        on = !suppress;
                        start = at;
                    }
                }

                if (windows.Count == 0)
                {
                    continue;
                }

                var lineStart = GetLineStart(vmdl, node.Start);
                var depth = vmdl.AsSpan(lineStart, node.Start - lineStart).Count('\t');
                var layers = new StringBuilder();

                foreach (var (from, to) in windows)
                {
                    // Fades in and out where an animation hands the blades over, not at the ends of a loop
                    var peak = from == 0 ? 0 : Math.Min(from + 3, to);
                    var tail = to == last ? last : Math.Max(to - 3, peak);

                    layers.Append(CultureInfo.InvariantCulture, $$"""

                        {
                            _class = "AnimBlendLayer"
                            anim_name = "{{layer.Name.Value}}"
                            spline = false
                            xfade = false
                            no_blend = false
                            local_space = false
                            start_frame = {{from}}
                            peak_frame = {{peak}}
                            tail_frame = {{tail}}
                            end_frame = {{to}}
                        },
                        """);
                }

                if (node.ChildrenIndex is { } childrenIndex)
                {
                    insertions.Add((childrenIndex, Indent(layers.ToString(), depth + 2)));
                }
                else
                {
                    var end = vmdl.LastIndexOf('}', node.End - 1, StringComparison.Ordinal);
                    insertions.Add((GetLineStart(vmdl, end), Indent($"    children =\n    [{layers}\n    ]\n", depth)));
                }
            }

            foreach (var (index, text) in insertions.OrderByDescending(static insertion => insertion.Index))
            {
                vmdl = vmdl.Insert(index, text);
            }

            if (insertions.Count > 0)
            {
                details?.Add($"{layer.Name.Value} layered on {insertions.Count} sequences, the original has no constant layer");
            }

            // What the layer moves may only show in body groups the game switches on for the item, e.g. the blades, which
            // only the loadout's own events switch on otherwise. They show by default instead
            var enabled = EnableBodyGroupRegex().Matches(vmdl).Select(static match => match.Groups["name"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var choices = GetBodyGroups(GetRootChildren(vmdl))
                .Where(group => enabled.Contains(group.Name) && group.Choices is [{ Meshes.Length: 0 }, ..])
                .Select(static group => (group.Name, Index: group.Choices.FindIndex(static choice => choice.Meshes.Length > 0)))
                .Where(static group => group.Index > 0)
                .ToDictionary(static group => group.Name, static group => group.Index, StringComparer.OrdinalIgnoreCase);

            if (choices.Count > 0)
            {
                vmdl = SelectBodyGroupChoices(vmdl, choices, details);
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Adds an animation that plays others one after another, see <see cref="ChainedAnimation"/>. It is a copy of the
        /// first one's node that plays the chain's file, with the events and bone parent changes of the others moved to
        /// where they play in it. Their layers are left out, the first one's already apply to the whole chain.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="name">The chain's name.</param>
        /// <param name="parts">The chained animations' names, with the frame each starts on.</param>
        /// <param name="endFrame">The chain's last frame.</param>
        /// <returns>The text with the chain added, and the file it plays, which goes next to the first animation's.</returns>
        public static (string Vmdl, string SourceFile) AddChainedAnimation(string vmdl, string name, IReadOnlyList<(string Name, int StartFrame)> parts,
            int endFrame)
        {
            var animations = GetAnimFiles(vmdl);

            if (animations.Any(animation => animation.Name.Value.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"The model already has an animation called {name}");
            }

            var nodes = parts
                .Select(part => animations.FirstOrDefault(animation => animation.Name.Value.Equals(part.Name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"The model has no animation called {part.Name}"))
                .ToList();
            var first = nodes[0];

            if (first.SourceFileValue is not { } sourceFileValue || first.ChildrenIndex is not { } childrenIndex)
            {
                throw new InvalidDataException($"{first.Name.Value} has no file or children of its own");
            }

            var sourceFile = $"{sourceFileValue.Value[..(sourceFileValue.Value.LastIndexOf('/', StringComparison.Ordinal) + 1)]}{name}.dmx";
            var objects = FindObjects(vmdl);
            var children = new StringBuilder();

            foreach (var (node, startFrame) in nodes.Zip(parts.Select(static part => part.StartFrame)).Skip(1))
            {
                var nested = objects.Where(child => child.Start > node.Start && child.End < node.End).ToList();

                foreach (var (start, end) in nested.Where(child => !nested.Any(other => other.Start < child.Start && other.End > child.End)))
                {
                    if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header
                        || header.Groups["class"].Value is not ("AnimEvent" or "LocalHierarchy"))
                    {
                        continue;
                    }

                    var childText = ChildFrameRegex().Replace(vmdl[GetLineStart(vmdl, start)..end], match =>
                        string.Concat(match.Groups["key"].Value, (int.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture) + startFrame)
                            .ToString(CultureInfo.InvariantCulture)));

                    children.Append('\n').Append(childText).Append(',');
                }
            }

            var lineStart = GetLineStart(vmdl, first.Start);
            var edits = new List<(int Index, int Length, string Text)>
            {
                (first.Name.Index, first.Name.Length, name),
                (sourceFileValue.Index, sourceFileValue.Length, sourceFile),
                (childrenIndex, 0, children.ToString()),
            };

            if (first.EndFrameValue is { } endFrameValue)
            {
                edits.Add((endFrameValue.Index, endFrameValue.Length, endFrame.ToString(CultureInfo.InvariantCulture)));
            }

            var text = new StringBuilder(vmdl[lineStart..first.End]);

            foreach (var (index, length, replacement) in edits.OrderByDescending(static edit => edit.Index))
            {
                text.Remove(index - lineStart, length).Insert(index - lineStart, replacement);
            }

            var animationList = AnimationListChildrenRegex().Match(vmdl);

            if (!animationList.Success)
            {
                throw new InvalidDataException("The model's animation list was not found");
            }

            vmdl = vmdl.Insert(animationList.Index + animationList.Length, $"\n{text},");

            return (Validate(vmdl), sourceFile);
        }

        /// <summary>
        /// Numbers a model's sequences like those of the model it is written over. A mod only changes what the client
        /// shows, the server still picks sequences from the original by number, e.g. one of two runs for each of Death
        /// Prophet's Exorcism spirits, so each of the original's numbers has to play this model's version of that
        /// sequence. That is the sequence of the same activity whose modifiers are closest to the original's, not
        /// counting the ones the items set, e.g. an arcana's totem attack for the hero's, or a totem's own version of it
        /// when the loadout wears that totem. Sequences without an activity go by their name, and only fall back to the
        /// plain idle, never to one made for a modifier. The number's sequence is a copy of that version, or that version
        /// itself when nothing else needs it, and an AnimOrder keeps the original's numbering. When the original has
        /// several versions of the same activity and modifiers, each plays a different one of this model's where it can.
        /// </summary>
        /// <param name="vmdl">The .vmdl text, with <see cref="ApplyActivityModifiers"/> already applied.</param>
        /// <param name="original">The original model's sequences in order.</param>
        /// <param name="appliedModifiers">The activity modifiers the loadout sets, which this model now plays by default.</param>
        /// <param name="rangedAttack">
        /// Whether the hero attacks from range, which picks the versions of an attack made for that over the ones the game
        /// only plays by distance, e.g. the whip over the sword of Razor's arcana, or null when not a hero's model.
        /// </param>
        /// <param name="picked">
        /// This model's sequence each of the original's plays instead of the closest one, by the original's name, see
        /// <see cref="CharacterAnimations.GetPickedSequences"/>.
        /// </param>
        /// <param name="details">Receives a description of what the original's sequences play.</param>
        public static string MatchSequenceOrder(string vmdl, IReadOnlyList<OriginalSequence> original, IReadOnlyCollection<ActivityModifier> appliedModifiers,
            bool? rangedAttack = null, IReadOnlyDictionary<string, string>? picked = null, ICollection<string>? details = null)
        {
            var sequences = GetSequenceNames(vmdl);
            var animations = GetAnimFiles(vmdl);

            if (original.Count == 0 || !animations.Any(static animation => animation.Looping))
            {
                return vmdl;
            }

            // Parts of blends are numbered as sequences of their own too, e.g. "@turns_lookFrame_0"
            var parts = animations.Select(static animation => animation.Name.Value).Except(sequences, StringComparer.OrdinalIgnoreCase).ToList();
            var topLevel = animations.Where(animation => sequences.Contains(animation.Name.Value, StringComparer.OrdinalIgnoreCase)).ToList();
            var modifiers = animations.ToDictionary(static animation => animation, animation => GetModifierNames(vmdl, animation));
            var nameTokens = new SequenceNameTokens(topLevel.Select(static animation => animation.Name.Value), original.Select(static sequence => sequence.Name));

            // Sequence names are compared ignoring case, the model's own spelling is kept
            string? FindOwn(string name) => sequences.Concat(parts).FirstOrDefault(own => own.Equals(name, StringComparison.OrdinalIgnoreCase));
            AnimFileNode? FindNode(string name) => animations.FirstOrDefault(animation => animation.Name.Value.Equals(name, StringComparison.OrdinalIgnoreCase));

            // The compiler makes "@name" by itself for a sequence with layers, it is only put in its place
            bool IsLayered(string name) => name.StartsWith('@', StringComparison.Ordinal) && FindOwn(name) == null
                && (FindOwn(name[1..]) != null || original.Any(sequence => sequence.Name.Equals(name[1..], StringComparison.OrdinalIgnoreCase)));

            AnimFileNode? FindIdle(string? state) => topLevel
                .Where(animation => animation.Activity == "ACT_DOTA_IDLE"
                    && (state == null ? modifiers[animation].Count == 0 : modifiers[animation].Contains(state, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(animation => modifiers[animation].Count)
                .ThenByDescending(static animation => animation.ActivityWeight)
                .FirstOrDefault();

            var plainIdle = FindIdle(null)
                ?? topLevel.Where(static animation => animation.Activity == "ACT_DOTA_IDLE")
                    .OrderBy(animation => modifiers[animation].Count)
                    .ThenByDescending(static animation => animation.ActivityWeight)
                    .FirstOrDefault()
                ?? topLevel.FirstOrDefault(static animation => animation.Looping)
                ?? animations.First(static animation => animation.Looping);

            // This model's own blends, e.g. of aim poses, which the original's blends are numbered as, see FindBlend
            var blends = GetAnimFiles(vmdl, blends: true)
                .Where(node => node.IsBlend && sequences.Contains(node.Name.Value, StringComparer.OrdinalIgnoreCase)
                    && !original.Any(sequence => sequence.Name.Equals(node.Name.Value, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var blend in blends)
            {
                modifiers[blend] = GetModifierNames(vmdl, blend);
            }

            // The game picks some versions by itself, e.g. by how far the target is, a mod can only pick the one made
            // for how the hero attacks
            // What each of the original's sequences plays, by name
            var played = new Dictionary<string, AnimFileNode>(StringComparer.OrdinalIgnoreCase);

            var otherAttack = rangedAttack switch
            {
                true => "melee",
                false => "ranged",
                null => null,
            };

            AnimFileNode PickSource(OriginalSequence sequence)
            {
                if (picked?.GetValueOrDefault(sequence.Name) is { } pickedName && FindNode(pickedName) is { } pickedNode)
                {
                    return pickedNode;
                }

                var own = FindNode(sequence.Name);

                if (sequence.Activity is not { Length: > 0 } activity)
                {
                    if (own != null)
                    {
                        return own;
                    }

                    // Parts of blends, e.g. "@turns_lookFrame_0", are poses only another part may stand for
                    var named = topLevel
                        .Where(animation => animation.Name.Value.StartsWith('@', StringComparison.Ordinal) == sequence.Name.StartsWith('@', StringComparison.Ordinal))
                        .Select(animation => (Animation: animation, Score: nameTokens.Compare(sequence.Name, animation.Name.Value, modifiers[animation])))
                        .Where(static candidate => candidate.Score.Action > 0)
                        .OrderBy(static candidate => candidate.Score.Foreign)
                        .ThenByDescending(static candidate => candidate.Score.Action + candidate.Score.State)
                        .ThenByDescending(static candidate => candidate.Score.Action)
                        .ThenByDescending(static candidate => candidate.Score.Number)
                        .ThenBy(candidate => candidate.Animation.Looping != sequence.Looping)
                        .ThenBy(static candidate => candidate.Score.Extra)
                        .Select(static candidate => candidate.Animation)
                        .FirstOrDefault();

                    return named ?? SequenceNameTokens.GetStates(sequence.Name).Select(FindIdle).OfType<AnimFileNode>().FirstOrDefault() ?? plainIdle;
                }

                // Blends play as copies too, e.g. an arcana's ranged attacks blend by range
                return RankByModifiers(topLevel.Concat(blends), sequence, activity, own) ?? own ?? FindIdle(null) ?? plainIdle;
            }

            // The version of an activity whose modifiers are closest to the original's, as PickSource describes
            AnimFileNode? RankByModifiers(IEnumerable<AnimFileNode> candidates, OriginalSequence sequence, string activity, AnimFileNode? own)
            {
                // The items' modifiers are already played by default, see ApplyActivityModifiers, their versions lost them
                var applied = appliedModifiers
                    .Where(modifier => modifier.Activity == null || modifier.Activity.Equals(activity, StringComparison.OrdinalIgnoreCase))
                    .Select(static modifier => modifier.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                // The original's aggressive idle often stands in for its plain one, e.g. Crystal Maiden's has the same weight,
                // while a replacement's can be a rare pose of its own, e.g. her persona's crouching wolf. A model with the
                // original's sequence of its own keeps it
                var wanted = sequence.Modifiers
                    .Where(modifier => !applied.Contains(modifier)
                        && !(own == null && activity.Equals("ACT_DOTA_IDLE", StringComparison.OrdinalIgnoreCase) && modifier.Equals("aggressive", StringComparison.OrdinalIgnoreCase)))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                // When the original has no other version for the same state, the server only ever sends this number, so
                // it plays the version the game picks most rather than the one its name looks like, e.g. Skywrath Mage's
                // only run is called "run_glide" while his arcana mostly flaps its wings and rarely glides
                var versions = original.Where(other => activity.Equals(other.Activity, StringComparison.OrdinalIgnoreCase)
                    && other.Modifiers.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(sequence.Modifiers)).ToList();
                var onlyVersion = versions.Count == 1;

                // The server picks between the original's versions, e.g. Axe's two attacks, so each plays a different one
                // of this model's while there are enough, or a persona with six attacks would only ever show one
                var taken = versions.Where(other => other != sequence)
                    .Select(other => played.GetValueOrDefault(other.Name))
                    .OfType<AnimFileNode>()
                    .ToHashSet();

                return candidates
                    .Where(animation => activity.Equals(animation.Activity, StringComparison.OrdinalIgnoreCase))
                    .Select(animation =>
                    {
                        var animationModifiers = modifiers[animation];
                        var missing = wanted.Count(modifier => !animationModifiers.Contains(modifier, StringComparer.OrdinalIgnoreCase));
                        var extra = animationModifiers.Count(modifier => !wanted.Contains(modifier));
                        var score = nameTokens.Compare(sequence.Name, animation.Name.Value, animationModifiers);

                        return (Animation: animation, Missing: missing, Extra: extra, Score: score);
                    })
                    .OrderBy(candidate => otherAttack != null && modifiers[candidate.Animation].Any(modifier => modifier.Contains(otherAttack, StringComparison.OrdinalIgnoreCase)))
                    .ThenByDescending(candidate => sequence.PoseParameters.Count(pose => candidate.Animation.PoseParameters.Contains(pose, StringComparer.OrdinalIgnoreCase)))
                    .ThenBy(static candidate => candidate.Missing + candidate.Extra)
                    .ThenBy(static candidate => candidate.Extra)
                    .ThenBy(candidate => candidate.Animation.IsBlend != sequence.Multi)
                    .ThenBy(candidate => candidate.Animation != own)
                    .ThenBy(candidate => taken.Contains(candidate.Animation))
                    .ThenByDescending(candidate => onlyVersion ? candidate.Animation.ActivityWeight : 0)
                    .ThenByDescending(static candidate => candidate.Score.Action)
                    .ThenByDescending(static candidate => candidate.Score.Number)
                    .ThenByDescending(static candidate => candidate.Score.State)
                    .ThenBy(candidate => candidate.Animation.Looping != sequence.Looping)
                    .Select(static candidate => candidate.Animation)
                    .FirstOrDefault();
            }

            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            AnimFileNode? FindBlend(OriginalSequence sequence)
            {
                // One already numbered for another sequence is still the closest, it is copied then
                if (sequence.Activity is { Length: > 0 } activity)
                {
                    return RankByModifiers(blends.Where(blend => blend.Delta == sequence.Delta), sequence, activity, own: null);
                }

                return blends
                    .Where(blend => blend.Delta == sequence.Delta && !aliases.ContainsValue(blend.Name.Value))
                    .Select(blend => (Blend: blend, Score: nameTokens.Compare(sequence.Name, blend.Name.Value, modifiers[blend])))
                    .Where(static candidate => candidate.Score.Action > 0)
                    .OrderByDescending(static candidate => candidate.Score.Action + candidate.Score.State)
                    .ThenBy(static candidate => candidate.Score.Extra)
                    .Select(static candidate => candidate.Blend)
                    .FirstOrDefault();
            }

            var copies = new StringBuilder();
            var replacements = new List<(AnimFileNode Node, string Text)>();
            var remapped = new List<string>();
            var layered = new List<OriginalSequence>();
            var copied = 0;
            string? bindPoseNode = null;

            foreach (var sequence in original)
            {
                // Decided once what the sequence it belongs to plays is known, see below
                if (IsLayered(sequence.Name))
                {
                    layered.Add(sequence);
                    continue;
                }

                // The server sends the bind pose's number while it changes the hero's model, e.g. back from Terrorblade's
                // demon form, and the hero stood in it until the next activity. It plays the idle instead
                if (IsBindPose(sequence) && plainIdle.Looping)
                {
                    var ownPose = FindNode(sequence.Name);
                    // Without the idle's activity, or the client would pick it as one more idle and play the rare idle less
                    var idleText = ClearOwnActivity(GetNodeText(vmdl, plainIdle.Start, plainIdle.End, plainIdle.Name, ownPose?.Name.Value ?? sequence.Name));

                    if (ownPose != null && topLevel.Contains(ownPose))
                    {
                        replacements.Add((ownPose, idleText[..^1]));
                    }
                    else
                    {
                        // A bind pose node of the same name is moved out of the way, see below
                        bindPoseNode = FindOwn(sequence.Name);
                        copies.Append('\n').Append(idleText);
                        copied++;

                        if (bindPoseNode == null)
                        {
                            sequences.Add(sequence.Name);
                        }
                    }

                    played[sequence.Name] = plainIdle;
                    remapped.Add($"{sequence.Name} plays {plainIdle.Name.Value}");
                    continue;
                }

                // This model's own blend of that name already is the sequence, e.g. the hero's additive turn layer. A copy
                // of another animation would take its name and lay a full pose over everything the game layers it on
                if (FindNode(sequence.Name) == null && FindOwn(sequence.Name) != null)
                {
                    continue;
                }

                // Blends go to this model's blend of the same kind, e.g. the aim poses Razor turns to his target with
                var blend = (sequence.Delta || sequence.Multi) && FindOwn(sequence.Name) == null ? FindBlend(sequence) : null;

                // The original only turns its run to the target while the hero moves to attack, e.g. Razor during Static
                // Link, and walks facing ahead otherwise. Its plain run plays the same aim blend, so he faces the target
                // whenever the game sets the pose parameter. Not when the original has a run of its own for that state,
                // e.g. Windranger's Focus Fire, the game already plays that one
                if (blend == null && sequence is { Activity: "ACT_DOTA_RUN", Looping: true, Delta: false, Multi: false, Modifiers.Count: 0 }
                    && FindOwn(sequence.Name) == null
                    && original.FirstOrDefault(other => other.Multi && other.Activity == sequence.Activity && other.PoseParameters.Count > 0) is { } aimedRun
                    && !original.Any(other => !other.Multi && other.Activity == sequence.Activity
                        && other.Modifiers.Intersect(aimedRun.Modifiers, StringComparer.OrdinalIgnoreCase).Any()))
                {
                    blend = FindBlend(aimedRun);
                }

                if (blend != null && !aliases.ContainsValue(blend.Name.Value))
                {
                    aliases[sequence.Name] = blend.Name.Value;
                    remapped.Add($"{sequence.Name} plays {blend.Name.Value}");
                    continue;
                }

                var source = blend ?? PickSource(sequence);
                var own = FindNode(sequence.Name);

                played[sequence.Name] = source;

                if (own == source)
                {
                    continue;
                }

                // An additive layer or a gesture this model has no version of adds nothing rather than laying another
                // activity's whole pose over everything, e.g. the ones Razor's Static Link plays over the aim poses he turns
                // to his target with. Override activities are only played as gestures
                var neutral = sequence.Activity is { Length: > 0 } activity
                    && (sequence.Delta || activity.StartsWith("ACT_DOTA_OVERRIDE_", StringComparison.OrdinalIgnoreCase))
                    && source.SourceFile != null && !string.Equals(source.Activity, activity, StringComparison.OrdinalIgnoreCase);
                var text = neutral
                    ? GetNeutralLayerText(vmdl, source, own?.Name.Value ?? sequence.Name, sequence.Looping)
                    : GetNodeText(vmdl, source.Start, source.End, source.Name, own?.Name.Value ?? sequence.Name);

                // The game only picks the original's looping sequence once, e.g. a persona's idle made of short ones the
                // game chains would play one of them and freeze on its last frame
                if (!neutral && sequence.Looping && !source.Looping)
                {
                    text = LoopingRegex().Replace(text, "looping = true", 1);
                }

                if (own == null)
                {
                    copies.Append('\n').Append(text);
                    sequences.Add(sequence.Name);
                    copied++;
                }
                else if (topLevel.Contains(own))
                {
                    // Taken by a version the loadout no longer plays, e.g. the hero's plain cast with a totem's own worn
                    replacements.Add((own, text[..^1]));
                }
                else
                {
                    continue;
                }

                remapped.Add(neutral ? $"{sequence.Name} adds nothing" : $"{sequence.Name} plays {source.Name.Value}");
            }

            // The compiler only makes "@name" for a sequence with layers, without them the number needs a sequence of its own
            foreach (var sequence in layered)
            {
                var layeredName = sequence.Name[1..];
                var source = played.GetValueOrDefault(layeredName) ?? FindNode(layeredName);

                if (source == null && aliases.ContainsKey(layeredName))
                {
                    // What it belongs to plays this model's blend, which has no such sequence, a hidden one holds the number
                    source = PickSource(sequence);
                    copies.Append('\n').Append(GetPlaceholderText(vmdl, source, sequence.Name));
                }
                else if (source == null)
                {
                    // What it belongs to is numbered as another model's blend, so it is a part like any other
                    source = PickSource(sequence);
                    copies.Append('\n').Append(GetNodeText(vmdl, source.Start, source.End, source.Name, sequence.Name));
                    remapped.Add($"{sequence.Name} plays {source.Name.Value}");
                }
                else if (!AnimLayerRegex().IsMatch(vmdl[source.Start..source.End]))
                {
                    copies.Append('\n').Append(GetPlaceholderText(vmdl, source, sequence.Name));
                }
                else
                {
                    continue;
                }

                sequences.Add(sequence.Name);
                copied++;
            }

            foreach (var (node, text) in replacements.OrderByDescending(static replacement => replacement.Node.Start))
            {
                var lineStart = GetLineStart(vmdl, node.Start);
                vmdl = string.Concat(vmdl.AsSpan(0, lineStart), text, vmdl.AsSpan(node.End));
            }

            // The model's own bind pose keeps a name of its own, after the original's numbers
            if (bindPoseNode != null)
            {
                vmdl = BindPoseNodeRegex().Replace(vmdl, match => match.Groups["name"].Value.Equals(bindPoseNode, StringComparison.OrdinalIgnoreCase)
                    ? $"{match.Groups["prefix"].Value}{bindPoseNode}_reference\"" : match.Value);
            }

            var order = original.Select(sequence => aliases.GetValueOrDefault(sequence.Name) ?? FindOwn(sequence.Name) ?? $"@{FindOwn(sequence.Name[1..])}").ToList();
            order.AddRange(sequences.Except(order, StringComparer.OrdinalIgnoreCase));

            // Only one AnimOrder is compiled, the one the decompiled model may have is replaced
            foreach (var (start, end) in FindObjects(vmdl).Where(range => ObjectHeaderRegex().Match(vmdl, range.Start) is { Success: true } header
                && header.Groups["class"].Value == "AnimOrder").OrderByDescending(static range => range.Start))
            {
                var lineStart = GetLineStart(vmdl, start);
                vmdl = string.Concat(vmdl.AsSpan(0, lineStart), vmdl.AsSpan(GetLineEnd(vmdl, end)));
            }

            var animationList = AnimationListChildrenRegex().Match(vmdl);

            if (!animationList.Success)
            {
                throw new InvalidDataException("The model's animation list was not found");
            }

            var names = string.Join('\n', order.Select(static name => $"        \"{name}\","));
            var animOrder = $$"""

                {
                    _class = "AnimOrder"
                    anim_order =
                    [
                {{names}}
                    ]
                },
                """;

            vmdl = vmdl.Insert(animationList.Index + animationList.Length, copies + Indent(animOrder, 5));

            if (remapped.Count > 0)
            {
                details?.Add($"sequences numbered like the original's ({copied} copied): {string.Join(", ", remapped)}");
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Puts the animations of a model this one includes in place of the include, e.g. an item that borrows every
        /// sequence of the hero's model it is written over, whose include would then point at itself. Sequences this
        /// model has of its own keep their own version, as they do over included ones.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="includedVmdl">The included model's .vmdl text.</param>
        /// <param name="includedModel">The included model, as a package source path.</param>
        /// <returns>The text with the animations in place of the include, or as it was when it does not include the model.</returns>
        public static string InlineAnimIncludeModel(string vmdl, string includedVmdl, string includedModel)
        {
            bool IsIncludeOf(string text, (int Start, int End) range)
                => ObjectHeaderRegex().Match(text, range.Start) is { Success: true } header
                    && header.Groups["class"].Value == "AnimIncludeModel"
                    && IncludedModelRegex().Match(text, range.Start, range.End - range.Start) is { Success: true } model
                    && CharacterLoadout.IsSamePath(model.Groups["model"].Value, includedModel);

            var include = FindObjects(vmdl).FirstOrDefault(range => IsIncludeOf(vmdl, range));

            if (include == default)
            {
                return vmdl;
            }

            if (FindObjects(includedVmdl).Any(range => IsIncludeOf(includedVmdl, range)))
            {
                throw new InvalidDataException($"\"{includedModel}\" includes itself, it was written over already");
            }

            var ownSequences = GetSequenceNames(vmdl).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var objects = FindObjects(includedVmdl);
            var list = objects.FirstOrDefault(range => ObjectHeaderRegex().Match(includedVmdl, range.Start) is { Success: true } header
                && header.Groups["class"].Value == "AnimationList");

            if (list == default)
            {
                throw new InvalidDataException("The included model's animation list was not found");
            }

            var animations = objects.Where(range => range.Start > list.Start && range.End < list.End).ToList();

            (int Start, int End) GetParent((int Start, int End) range)
                => animations.Where(other => other.Start < range.Start && other.End >= range.End).DefaultIfEmpty(list).MaxBy(static other => other.Start);

            // Only one AnimOrder is compiled, the including model's own
            var removed = animations
                .Where(range => ObjectHeaderRegex().Match(includedVmdl, range.Start) is { Success: true } header
                    && (header.Groups["class"].Value == "AnimOrder" || (header.Groups["name"].Success && ownSequences.Contains(header.Groups["name"].Value)))
                    && ObjectHeaderRegex().Match(includedVmdl, GetParent(range).Start) is { Success: true } parent
                    && parent.Groups["class"].Value is "AnimationList" or "Folder")
                .ToList();

            var children = new StringBuilder();

            foreach (var child in animations.Where(range => GetParent(range) == list && !removed.Contains(range)))
            {
                var text = new StringBuilder(includedVmdl[GetLineStart(includedVmdl, child.Start)..GetLineEnd(includedVmdl, child.End)]);
                var offset = GetLineStart(includedVmdl, child.Start);

                foreach (var nested in removed.Where(range => range.Start > child.Start && range.End < child.End).OrderByDescending(static range => range.Start))
                {
                    var start = GetLineStart(includedVmdl, nested.Start) - offset;
                    text.Remove(start, GetLineEnd(includedVmdl, nested.End) - offset - start);
                }

                children.Append(text);
            }

            var includeStart = GetLineStart(vmdl, include.Start);

            return Validate(string.Concat(vmdl.AsSpan(0, includeStart), children.ToString(), vmdl.AsSpan(GetLineEnd(vmdl, include.End))));
        }

        /// <summary>
        /// Whether an original sequence is the model's bind pose, which plays no animation, e.g. "bindPose" or "bind_pose".
        /// </summary>
        private static bool IsBindPose(OriginalSequence sequence)
            => sequence.Activity is not { Length: > 0 } && !sequence.Delta && !sequence.Multi
                && sequence.Name.Replace("_", string.Empty, StringComparison.Ordinal).Equals("bindpose", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A hidden copy of an animation that plays for no activity, standing in for the "@name" sequence the compiler
        /// makes for a sequence with layers when this model's version of it has none.
        /// </summary>
        private static string GetPlaceholderText(string vmdl, AnimFileNode source, string name)
        {
            var lineStart = GetLineStart(vmdl, source.Start);
            var edits = new List<(int Index, int Length, string Text)> { (source.Name.Index, source.Name.Length, name) };

            if (source.ActivityValue is { } activity)
            {
                edits.Add((activity.Index, activity.Length, string.Empty));
            }

            if (source.HiddenValue is { } hidden)
            {
                edits.Add((hidden.Index, hidden.Length, "true"));
            }

            var text = new StringBuilder(vmdl[lineStart..source.End]);

            foreach (var (index, length, replacement) in edits.OrderByDescending(static edit => edit.Index))
            {
                text.Remove(index - lineStart, length).Insert(index - lineStart, replacement);
            }

            return text.Append(',').ToString();
        }

        /// <summary>
        /// A hidden additive animation that adds nothing: one frame of an animation with that same frame subtracted.
        /// </summary>
        private static string GetNeutralLayerText(string vmdl, AnimFileNode source, string name, bool looping)
        {
            var lineStart = GetLineStart(vmdl, source.Start);
            var depth = vmdl.AsSpan(lineStart, source.Start - lineStart).Count('\t');
            var looped = looping ? "true" : "false";

            return Indent($$"""
                {
                    _class = "AnimFile"
                    name = "{{name}}"
                    source_filename = "{{source.SourceFile}}"
                    looping = {{looped}}
                    delta = true
                    hidden = true
                    start_frame = {{source.StartFrame}}
                    end_frame = {{source.StartFrame}}
                    children =
                    [
                        {
                            _class = "AnimSubtract"
                            anim_name = "{{source.Name.Value}}"
                            frame_type = "FirstFrame"
                        },
                    ]
                },
                """, depth);
        }

        /// <summary>
        /// The names of the activity modifiers an animation has.
        /// </summary>
        private static List<string> GetModifierNames(string vmdl, AnimFileNode animation)
            => [.. animation.ActivityModifiers
                .Select(range => ActivityNameRegex().Match(vmdl, range.Start, range.End - range.Start))
                .Where(static match => match.Success && match.Groups["name"].Length > 0)
                .Select(static match => match.Groups["name"].Value)];

        /// <summary>
        /// Compares sequence names of two models by their words, e.g. "attack01_anim" and "drow_arc_attack", leaving out
        /// the words most of a model's names have, which name the model rather than the sequence.
        /// </summary>
        private sealed class SequenceNameTokens
        {
            // States the game sets by itself, which pick a version of a sequence rather than another sequence
            private static readonly string[] States = ["injured", "aggressive", "haste"];

            private readonly HashSet<string> ownModelWords;
            private readonly HashSet<string> originalModelWords;

            public SequenceNameTokens(IEnumerable<string> ownNames, IEnumerable<string> originalNames)
            {
                ownModelWords = GetModelWords(ownNames);
                originalModelWords = GetModelWords(originalNames);
            }

            /// <summary>
            /// How much a sequence of this model looks like one of the original by name and modifiers.
            /// </summary>
            /// <returns>
            /// The words for what is played they share, the numbers they share, which only tell variants apart, e.g.
            /// "attack2", how well the states they are made for agree, the words for what is played only the candidate
            /// has, and the words of its modifiers other than states the original lacks, e.g. a cosmetic's own version.
            /// </returns>
            public (int Action, int Number, int State, int Extra, int Foreign) Compare(string originalName, string name, IReadOnlyCollection<string> modifiers)
            {
                var wanted = Unglue(Split(originalName), originalModelWords).Except(originalModelWords).ToHashSet(StringComparer.Ordinal);
                var modifierWords = modifiers.SelectMany(Split).ToHashSet(StringComparer.Ordinal);
                var own = Unglue(Split(name), ownModelWords).Concat(modifierWords).Except(ownModelWords).ToHashSet(StringComparer.Ordinal);

                static bool IsAction(string word) => !States.Contains(word) && !char.IsAsciiDigit(word[0]);

                var action = wanted.Count(word => IsAction(word) && own.Contains(word));
                var number = wanted.Count(word => char.IsAsciiDigit(word[0]) && own.Contains(word));
                var extra = own.Count(word => IsAction(word) && !wanted.Contains(word));
                var state = States.Sum(word => wanted.Contains(word) == own.Contains(word) ? (wanted.Contains(word) ? 1 : 0) : -1);
                var foreign = modifierWords.Count(word => IsAction(word) && !wanted.Contains(word));

                return (action, number, state, extra, foreign);
            }

            /// <summary>
            /// The modifiers of the states a sequence name is made for, the combined one first, e.g. "injured_aggressive".
            /// </summary>
            public static IEnumerable<string> GetStates(string name)
            {
                var states = States.Where(Split(name).Contains).ToList();

                if (states.Count > 1)
                {
                    yield return string.Join('_', states);
                }

                foreach (var state in states)
                {
                    yield return state;
                }
            }

            /// <summary>
            /// Takes a model word off the front of words it is written together with, e.g. "turn" for the original demon's
            /// "demonturns", which another model calls "turns".
            /// </summary>
            private static IEnumerable<string> Unglue(IEnumerable<string> words, HashSet<string> modelWords)
            {
                foreach (var word in words)
                {
                    var prefix = modelWords.FirstOrDefault(modelWord => modelWord.Length >= 3 && word.Length - modelWord.Length >= 3
                        && word.StartsWith(modelWord, StringComparison.Ordinal));

                    yield return prefix == null ? word : word[prefix.Length..];
                }
            }

            private static HashSet<string> GetModelWords(IEnumerable<string> names)
            {
                var split = names.Select(static name => Split(name).Distinct().ToList()).ToList();

                return split.SelectMany(static words => words)
                    .GroupBy(static word => word, StringComparer.Ordinal)
                    .Where(group => group.Count() * 2 > split.Count && !States.Contains(group.Key))
                    .Select(static group => group.Key)
                    .Append("anim")
                    .ToHashSet(StringComparer.Ordinal);
            }

            /// <summary>
            /// The words of a name, with numbers apart and without leading zeros, e.g. "attack", "1" for "attack01".
            /// </summary>
            private static IEnumerable<string> Split(string name)
            {
                foreach (var part in name.ToLowerInvariant().Split(['_', '@', ' ', '-', '.'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var digits = part.Length;

                    while (digits > 0 && char.IsAsciiDigit(part[digits - 1]))
                    {
                        digits--;
                    }

                    // Plurals name the same thing, e.g. "turns" and "turn"
                    if (digits > 3 && digits == part.Length && part[^1] == 's' && part[^2] != 's')
                    {
                        yield return part[..^1];
                    }
                    else if (digits > 0)
                    {
                        yield return part[..digits];
                    }

                    if (digits < part.Length)
                    {
                        yield return part[digits..].TrimStart('0') is { Length: > 0 } number ? number : "0";
                    }
                }
            }
        }

        /// <summary>
        /// The names of the model's sequences in document order: the animation list's own nodes and those of its
        /// folders, but not what they contain.
        /// </summary>
        private static List<string> GetSequenceNames(string vmdl)
        {
            var objects = FindObjects(vmdl);
            var names = new List<string>();
            var containers = new List<(int Start, int End)>();

            foreach (var (start, end) in objects)
            {
                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header)
                {
                    continue;
                }

                var nodeClass = header.Groups["class"].Value;

                // Folders hold other things too, e.g. cloth chains
                if (nodeClass == "AnimationList" || (nodeClass == "Folder" && containers.Any(container => container.Start < start && container.End >= end)))
                {
                    containers.Add((start, end));
                    continue;
                }

                // A sequence is directly inside the animation list or a folder, the innermost object around it
                var parent = objects.Where(range => range.Start < start && range.End >= end).OrderByDescending(static range => range.Start).FirstOrDefault();

                if (header.Groups["name"].Success && nodeClass != "AnimOrder" && containers.Contains(parent))
                {
                    names.Add(header.Groups["name"].Value);
                }
            }

            return names;
        }

        /// <summary>
        /// Adds the cloth another model simulates on its bones to this one, e.g. a skirt that would otherwise only
        /// follow the bone it hangs from rigidly. Its chains go into this model's soft body, or into one of their own.
        /// </summary>
        private static string AddCloth(string vmdl, string otherVmdl, string prefix)
        {
            var objects = FindObjects(otherVmdl);
            var softbody = objects.FirstOrDefault(range => ObjectHeaderRegex().Match(otherVmdl, range.Start) is { Success: true } header
                && header.Groups["class"].Value == "Softbody");

            if (softbody == default)
            {
                return vmdl;
            }

            // Nodes named apart from their bone could clash with this model's, they are renamed wherever they are
            // referred to, e.g. by springs and vertex maps. The others are named after their bone, which stays
            var renamed = ClothNodeNameRegex().Matches(otherVmdl, softbody.Start)
                .Where(match => match.Index < softbody.End)
                .Select(static match => match.Groups["name"].Value)
                .Where(name => name.Length > 0 && !Regex.IsMatch(otherVmdl[softbody.Start..softbody.End],
                    $@"_class\s*=\s*""ClothNode""\s*name\s*=\s*""{Regex.Escape(name)}""[^{{}}]*?cloth_node_root_bone\s*=\s*""{Regex.Escape(name)}"""))
                .ToHashSet(StringComparer.Ordinal);
            var renamedRegex = renamed.Count == 0
                ? null
                : new Regex($@"(?<![\w$]){string.Join('|', renamed.OrderByDescending(static name => name.Length).Select(Regex.Escape))}(?!\w)",
                    RegexOptions.CultureInvariant);

            // Cloth simulated on proxy meshes names its nodes after the mesh's place among all of the model's proxy
            // meshes, which come after this model's own
            var proxyOffset = ProxyNodeRegex().Matches(vmdl).Select(static match => int.Parse(match.Groups["mesh"].Value, CultureInfo.InvariantCulture) + 1).DefaultIfEmpty(0).Max();

            string Rename(string text)
            {
                text = renamedRegex?.Replace(text, match => $"{prefix}_{match.Value}") ?? text;

                return proxyOffset == 0 ? text : ProxyNodeRegex().Replace(text, match =>
                    $"$cloth_m{int.Parse(match.Groups["mesh"].Value, CultureInfo.InvariantCulture) + proxyOffset}p");
            }

            vmdl = AddClothProxyMeshes(vmdl, otherVmdl, objects);

            if (SoftbodyChildrenRegex().Match(vmdl) is { Success: true } ownChildren)
            {
                var entries = new StringBuilder();
                var end = 0;

                // A model doc takes a single ClothParams node, so the merged model keeps this one's
                var hasClothParams = ClothParamsRegex().IsMatch(vmdl);
                var jointMaps = new List<(string? From, string To)>();

                foreach (var (start, objectEnd) in objects.Where(range => range.Start > softbody.Start && range.End < softbody.End).OrderBy(static range => range.Start))
                {
                    // Only the soft body's own children, not what they contain
                    if (start < end)
                    {
                        continue;
                    }

                    end = objectEnd;

                    var header = ObjectHeaderRegex().Match(otherVmdl, start);
                    var nodeClass = header.Success ? header.Groups["class"].Value : string.Empty;

                    if (hasClothParams && nodeClass == "ClothParams")
                    {
                        continue;
                    }

                    var text = Rename(otherVmdl[GetLineStart(otherVmdl, start)..objectEnd]);

                    if (nodeClass.StartsWith("ClothEffect", StringComparison.Ordinal) && header.Groups["name"].Success)
                    {
                        if (MergeClothEffect(vmdl, text, header.Groups["name"].Value, prefix, jointMaps) is not { } effect)
                        {
                            continue;
                        }

                        text = effect;
                    }

                    entries.Append('\n').Append(text).Append(',');
                }

                var merged = entries.ToString();

                foreach (var (from, to) in jointMaps)
                {
                    merged = AddJointVertexMap(merged, from, to);
                }

                return Validate(vmdl.Insert(ownChildren.Index + ownChildren.Length, merged));
            }

            var rootChildren = RootNodeChildrenRegex().Match(vmdl);

            if (!rootChildren.Success)
            {
                return vmdl;
            }

            var node = Rename(otherVmdl[GetLineStart(otherVmdl, softbody.Start)..softbody.End]);
            return Validate(vmdl.Insert(rootChildren.Index + rootChildren.Length, $"\n{node},"));
        }

        /// <summary>
        /// The text of another model's cloth effect to add to this one's soft body, null when this model already has
        /// one of that name. An effect without a vertex map stiffens all of the cloth, so it is given one that only the
        /// other model's joints are painted with, see <paramref name="jointMaps"/>. When this model has the effect,
        /// those joints are painted with its map instead, e.g. Tidehunter's arcana and its weapon both name their chain
        /// stiffening "weapon_chain_ClothEffectStiffen".
        /// </summary>
        /// <param name="jointMaps">
        /// Receives the vertex map the other model's joints get, for those painted with the first map, or all of them
        /// when it is null.
        /// </param>
        private static string? MergeClothEffect(string vmdl, string effect, string name, string prefix, List<(string? From, string To)> jointMaps)
        {
            var ownMap = VertexMapRegex().Match(effect) is { Success: true } map ? map.Groups["map"].Value : null;

            if (Regex.Match(vmdl, $@"_class\s*=\s*""ClothEffect\w*""\s*name\s*=\s*""{Regex.Escape(name)}""", RegexOptions.CultureInvariant) is { Success: true } existing)
            {
                var (start, end) = FindObjects(vmdl).Last(range => range.Start < existing.Index && range.End > existing.Index);

                if (VertexMapRegex().Match(vmdl, start, end - start) is { Success: true } existingMap)
                {
                    jointMaps.Add((ownMap, existingMap.Groups["map"].Value));
                }

                return null;
            }

            if (ownMap != null || ObjectHeaderRegex().Match(effect, effect.IndexOf('{', StringComparison.Ordinal)) is not { Success: true } header)
            {
                return effect;
            }

            var newMap = $"{prefix}_{name}";
            jointMaps.Add((null, newMap));

            var nameEnd = header.Groups["name"].Index + header.Groups["name"].Length + 1;
            var indent = new string('\t', GetLineIndentation(effect, header.Groups["name"].Index));

            return effect.Insert(nameEnd, $"\n{indent}vertex_map = \"{newMap}\"");
        }

        /// <summary>
        /// Paints the cloth chain joints in the text with another vertex map, the ones painted with
        /// <paramref name="from"/>, or all of them when it is null.
        /// </summary>
        private static string AddJointVertexMap(string text, string? from, string to) => ClothJointRegex().Replace(text, joint =>
        {
            var body = joint.Value;
            var maps = VertexMapRegex().Match(body);
            var names = maps.Success ? maps.Groups["map"].Value.Split(',', StringSplitOptions.TrimEntries) : [];

            if ((from != null && !names.Contains(from, StringComparer.Ordinal)) || names.Contains(to, StringComparer.Ordinal))
            {
                return body;
            }

            if (maps.Success)
            {
                return body.Insert(maps.Groups["map"].Index + maps.Groups["map"].Length, $",{to}");
            }

            var jointName = joint.Groups["name"];
            var nameEnd = jointName.Index + jointName.Length + 1 - joint.Index;
            var indent = new string('\t', GetLineIndentation(body, jointName.Index - joint.Index));

            return body.Insert(nameEnd, $"\n{indent}vertex_map = \"{to}\"");
        });

        /// <summary>
        /// Adds the cloth effect events of another model's sequences to this model's sequences of the same name. The
        /// game plays a wearable's sequence of the same name as the hero's, whose events switch on the wearable's cloth
        /// effects, e.g. the stiffening that holds the chain of Tidehunter's arcana anchor out while he swings it to
        /// teleport. Merged into the hero, nothing would switch them on. Events that switch an effect on are timed to
        /// the hero's sequence instead, otherwise it would stay on after it, e.g. leaving the chain stiff.
        /// </summary>
        /// <param name="vmdl">The .vmdl text of the model that gets the events, with the other model's cloth merged in.</param>
        /// <param name="otherVmdl">The .vmdl text of the model whose events are added.</param>
        /// <param name="details">Receives a description of what was added.</param>
        public static string AddClothEffectEvents(string vmdl, string otherVmdl, ICollection<string>? details = null)
        {
            var otherObjects = FindObjects(otherVmdl);
            var events = new Dictionary<string, List<(string Effect, string Text)>>(StringComparer.Ordinal);

            foreach (var animation in GetAnimFiles(otherVmdl))
            {
                foreach (var (start, end) in otherObjects.Where(range => range.Start > animation.Start && range.End < animation.End))
                {
                    if (ObjectHeaderRegex().Match(otherVmdl, start) is not { Success: true } header || header.Groups["class"].Value != "AnimEvent"
                        || ClothEffectEventRegex().Match(otherVmdl, start, end - start) is not { Success: true } clothEvent)
                    {
                        continue;
                    }

                    if (!events.TryGetValue(animation.Name.Value, out var list))
                    {
                        events[animation.Name.Value] = list = [];
                    }

                    var depth = GetIndentation(otherVmdl, start);
                    var lines = otherVmdl[GetLineStart(otherVmdl, start)..end].Split('\n')
                        .Select(line => line[Math.Min(depth, line.Length - line.TrimStart('\t').Length)..]);

                    list.Add((clothEvent.Groups["effect"].Value, string.Join('\n', lines)));
                }
            }

            if (events.Count == 0)
            {
                return vmdl;
            }

            var insertions = new List<(int Index, string Text)>();
            var effects = new HashSet<string>(StringComparer.Ordinal);

            foreach (var animation in GetAnimFiles(vmdl))
            {
                if (!events.TryGetValue(animation.Name.Value, out var list))
                {
                    continue;
                }

                var own = vmdl[animation.Start..animation.End];
                var added = list
                    .Where(added => !own.Contains($"FeEffectName = \"{added.Effect}\"", StringComparison.Ordinal)
                        && Regex.IsMatch(vmdl, $@"_class\s*=\s*""ClothEffect\w*""\s*name\s*=\s*""{Regex.Escape(added.Effect)}""", RegexOptions.CultureInvariant))
                    .ToList();

                if (added.Count == 0)
                {
                    continue;
                }

                // An effect switched on stays on for the hero, for whom no later sequence of the wearable switches it
                // off. Timed to the sequence's length it ends with it, and a looping one starts it again every loop
                var settings = own[..((animation.ChildrenIndex ?? animation.End) - animation.Start)];
                var duration = FramerateRegex().Match(settings) is { Success: true } framerate && EndFrameRegex().Match(settings) is { Success: true } endFrame
                    && float.Parse(framerate.Groups["value"].Value, CultureInfo.InvariantCulture) is > 0 and var rate
                        ? (int.Parse(endFrame.Groups["value"].Value, CultureInfo.InvariantCulture) - animation.StartFrame) / rate
                        : 0f;

                var depth = GetIndentation(vmdl, animation.Start);
                var text = string.Concat(added.Select(added => "\n" + MoveIndentation(TimeClothEffect(added.Text, duration), depth + 2) + ","));

                if (animation.ChildrenIndex is { } childrenIndex)
                {
                    insertions.Add((childrenIndex, text));
                }
                else
                {
                    var tabs = new string('\t', depth + 1);
                    insertions.Add((animation.Name.Index + animation.Name.Length + 1, $"\n{tabs}children =\n{tabs}[{text}\n{tabs}]"));
                }

                effects.UnionWith(added.Select(static added => added.Effect));
            }

            foreach (var (index, text) in insertions.OrderByDescending(static insertion => insertion.Index))
            {
                vmdl = vmdl.Insert(index, text);
            }

            if (insertions.Count > 0)
            {
                details?.Add($"{insertions.Count} sequences switch on {string.Join(", ", effects)}");
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Turns a cloth effect event that switches the effect on into one that holds it at full strength for
        /// <paramref name="duration"/> seconds, the way the hero's own events time theirs.
        /// </summary>
        private static string TimeClothEffect(string clothEvent, float duration)
        {
            if (duration <= 0f || clothEvent.Contains("peaktailend", StringComparison.Ordinal)
                || ClothEffectOperationRegex().Match(clothEvent) is not { Success: true } operation)
            {
                return clothEvent;
            }

            var seconds = duration.ToString("0.0#####", CultureInfo.InvariantCulture);
            var indent = new string('\t', GetLineIndentation(clothEvent, operation.Index));

            return string.Concat(clothEvent.AsSpan(0, operation.Index), $"Operation = 0\n{indent}peaktailend = [ 0.0, {seconds}, {seconds} ]",
                clothEvent.AsSpan(operation.Index + operation.Length));
        }

        /// <summary>The number of tabs the line holding <paramref name="index"/> starts with.</summary>
        private static int GetLineIndentation(string text, int index)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(index - 1, 0), StringComparison.Ordinal) + 1;
            var end = lineStart;

            while (end < text.Length && text[end] == '\t')
            {
                end++;
            }

            return end - lineStart;
        }

        /// <summary>Indents every line of text that starts at no indentation by <paramref name="depth"/> tabs.</summary>
        private static string MoveIndentation(string text, int depth)
        {
            var tabs = new string('\t', depth);
            return string.Join('\n', text.Split('\n').Select(line => line.Length == 0 ? line : tabs + line));
        }

        /// <summary>
        /// Adds the proxy meshes another model simulates cloth on to this one's, which sit apart from the soft body.
        /// Without them the cloth nodes named after their vertices are missing.
        /// </summary>
        private static string AddClothProxyMeshes(string vmdl, string otherVmdl, List<(int Start, int End)> otherObjects)
        {
            var list = otherObjects.FirstOrDefault(range => ObjectHeaderRegex().Match(otherVmdl, range.Start) is { Success: true } header
                && header.Groups["class"].Value == "ClothProxyMeshList");

            if (list == default)
            {
                return vmdl;
            }

            var entries = new StringBuilder();
            var end = 0;

            foreach (var (start, objectEnd) in otherObjects.Where(range => range.Start > list.Start && range.End < list.End).OrderBy(static range => range.Start))
            {
                // Only the list's own children, not what they contain
                if (start < end)
                {
                    continue;
                }

                end = objectEnd;
                entries.Append('\n').Append(otherVmdl[GetLineStart(otherVmdl, start)..objectEnd]).Append(',');
            }

            if (ClothProxyMeshListChildrenRegex().Match(vmdl) is { Success: true } ownList)
            {
                return vmdl.Insert(ownList.Index + ownList.Length, entries.ToString());
            }

            var rootChildren = RootNodeChildrenRegex().Match(vmdl);

            return rootChildren.Success
                ? vmdl.Insert(rootChildren.Index + rootChildren.Length, $"\n{otherVmdl[GetLineStart(otherVmdl, list.Start)..list.End]},")
                : vmdl;
        }

        /// <summary>
        /// Plays another model's animations on the bones its meshes add to this one, as layers of this model's
        /// sequences. The game only plays a wearable's own sequences while it is a model of its own, e.g. to turn a
        /// wind-up key, but it combines an addon hero's wearables into the hero, where nothing moves those bones. Each
        /// sequence plays the other model's sequence of the same activity, or else its idle one, masked to those bones
        /// so the rest of the hero moves as before.
        /// </summary>
        /// <param name="vmdl">The .vmdl text of the model that gets the animations, with the other model's meshes merged in.</param>
        /// <param name="otherVmdl">The .vmdl text of the model whose animations are added.</param>
        /// <param name="prefix">Prepended to the names of the added animations and of their bone mask.</param>
        /// <param name="bones">The other model's bones this model does not have.</param>
        /// <param name="gestureModifiers">
        /// Activity modifiers whose sequences play the other model's scripted gesture, see
        /// <see cref="MergedModel.GestureModifiers"/>, ahead of the sequence of the same activity.
        /// </param>
        /// <param name="details">Receives a description of what now plays.</param>
        public static string AddLayeredAnimations(string vmdl, string otherVmdl, string prefix, IReadOnlyCollection<string> bones,
            IReadOnlyCollection<string> gestureModifiers, ICollection<string>? details = null)
        {
            var otherAnimations = GetAnimFiles(otherVmdl)
                .Where(static animation => IsPlayed(animation) && !IsLoadoutAnimation(animation.Name.Value))
                .ToList();
            var idle = otherAnimations.FirstOrDefault(static animation => animation.Activity == "ACT_DOTA_IDLE")
                ?? otherAnimations.FirstOrDefault(static animation => animation.Looping)
                ?? throw new InvalidDataException("The model has no idle animation to play");
            var gesture = gestureModifiers.Count > 0
                ? otherAnimations.FirstOrDefault(static animation => animation.Looping
                    && animation.Activity?.StartsWith("ACT_SCRIPT_CUSTOM_", StringComparison.OrdinalIgnoreCase) == true)
                : null;

            var weightList = $"{prefix}_bones";
            var used = new Dictionary<string, AnimFileNode>(StringComparer.Ordinal);
            var insertions = new List<(int Index, string Text)>();

            foreach (var animation in GetAnimFiles(vmdl))
            {
                if (!IsPlayed(animation))
                {
                    continue;
                }

                var playsGesture = gesture != null && animation.ActivityModifiers
                    .Any(modifier => ActivityNameRegex().Match(vmdl, modifier.Start, modifier.End - modifier.Start) is { Success: true } name
                        && gestureModifiers.Contains(name.Groups["name"].Value, StringComparer.OrdinalIgnoreCase));

                var layer = (playsGesture ? gesture : null)
                    ?? otherAnimations.FirstOrDefault(other => other.Activity is { Length: > 0 } activity
                        && activity.Equals(animation.Activity, StringComparison.OrdinalIgnoreCase))
                    ?? idle;

                used.TryAdd(layer.Name.Value, layer);

                // Start and end at the same frame keep it at full weight throughout the sequence
                var node = $$"""
                    {
                        _class = "AnimBlendLayer"
                        anim_name = "{{prefix}}_{{layer.Name.Value}}"
                        spline = false
                        xfade = false
                        no_blend = false
                        local_space = true
                        start_frame = 0
                        peak_frame = 0
                        tail_frame = 0
                        end_frame = 0
                    },
                    """;

                var depth = GetIndentation(vmdl, animation.Start);

                insertions.Add(animation.ChildrenIndex is { } childrenIndex
                    ? (childrenIndex, "\n" + Indent(node, depth + 2))
                    : (animation.Name.Index + animation.Name.Length + 1, "\n" + Indent($"children =\n[\n{Indent(node, 1)}\n]", depth + 1)));
            }

            if (insertions.Count == 0)
            {
                throw new InvalidDataException("The model has no sequences to play the animations with");
            }

            var animations = new StringBuilder();

            foreach (var animation in used.Values)
            {
                animations.Append('\n').Append(CopyLayerAnimation(otherVmdl, animation, $"{prefix}_{animation.Name.Value}", weightList));
            }

            var animationList = AnimationListChildrenRegex().Match(vmdl);

            if (!animationList.Success)
            {
                throw new InvalidDataException("The model's animation list was not found");
            }

            insertions.Add((animationList.Index + animationList.Length, animations.ToString()));

            var weights = string.Join('\n', bones.Select(static bone => $$"""
                        {
                            bone = "{{bone}}"
                            weight = 1.0
                        },
                """));

            var weightListNode = $$"""

                {
                    _class = "WeightList"
                    name = "{{weightList}}"
                    weights =
                    [
                {{weights}}
                    ]
                    master_morph_weight = 0.0
                    morph_weights = [  ]
                    default_weight = 0.0
                },
                """;

            if (WeightListListChildrenRegex().Match(vmdl) is { Success: true } weightListList)
            {
                insertions.Add((weightListList.Index + weightListList.Length, Indent(weightListNode, 5)));
            }
            else if (RootNodeChildrenRegex().Match(vmdl) is { Success: true } rootChildren)
            {
                var listNode = $$"""

                    {
                        _class = "WeightListList"
                        children =
                        [{{Indent(weightListNode, 2)}}
                        ]
                    },
                    """;

                insertions.Add((rootChildren.Index + rootChildren.Length, Indent(listNode, 3)));
            }
            else
            {
                throw new InvalidDataException("The model's root node was not found");
            }

            foreach (var (index, text) in insertions.OrderByDescending(static insertion => insertion.Index))
            {
                vmdl = vmdl.Insert(index, text);
            }

            details?.Add($"{insertions.Count - 2} sequences play {string.Join(", ", used.Keys)} on {string.Join(", ", bones)}");

            return Validate(vmdl);
        }

        /// <summary>
        /// Whether the game plays the sequence: visible ones, and hidden ones it still picks by activity, e.g. Death
        /// Prophet's run. Hidden ones without an activity are only parts of other sequences.
        /// </summary>
        private static bool IsPlayed(AnimFileNode animation) => !animation.Hidden || animation.Activity is { Length: > 0 };

        /// <summary>
        /// A copy of an animation to be layered on other sequences: hidden and without an activity, so it is never
        /// played by itself, and masked to the bones it is layered on. Looping ones are timed by the clock rather than
        /// by those sequences.
        /// </summary>
        private static string CopyLayerAnimation(string vmdl, AnimFileNode animation, string name, string weightList)
        {
            var edits = new List<(int Index, int Length, string Text)>
            {
                (animation.Name.Index, animation.Name.Length, name),
            };

            var removed = animation.Looping ? animation.ActivityModifiers.Concat(animation.CycleOverrides) : animation.ActivityModifiers;

            foreach (var (start, end) in removed)
            {
                var lineStart = GetLineStart(vmdl, start);
                edits.Add((lineStart, GetLineEnd(vmdl, end) - lineStart, string.Empty));
            }

            var depth = GetIndentation(vmdl, animation.Start);

            // A layer's cycle follows the sequence it is layered on, which squeezes a whole loop into every sequence
            // of the hero, e.g. into a short attack. Taken from the clock it plays at its own speed instead. One-shot
            // animations, e.g. of dying, stay timed to the sequence so they play once along with it.
            if (animation.Looping)
            {
                var cycleOverride = """
                    {
                        _class = "AnimCycleOverride"
                        cycle_type = "Auto Cycle"
                        pose_param_name = ""
                    },
                    """;

                edits.Add(animation.ChildrenIndex is { } childrenIndex
                    ? (childrenIndex, 0, "\n" + Indent(cycleOverride, depth + 2))
                    : (animation.Name.Index + animation.Name.Length + 1, 0, "\n" + Indent($"children =\n[\n{Indent(cycleOverride, 1)}\n]", depth + 1)));
            }

            if (animation.ActivityValue is { } activity)
            {
                edits.Add((activity.Index, activity.Length, string.Empty));
            }

            if (animation.HiddenValue is { } hidden)
            {
                edits.Add((hidden.Index, hidden.Length, "true"));
            }

            if (animation.WeightListValue is { } weightListValue)
            {
                edits.Add((weightListValue.Index, weightListValue.Length, weightList));
            }
            else
            {
                var indent = new string('\t', depth + 1);
                edits.Add((animation.Name.Index + animation.Name.Length + 1, 0, $"\n{indent}weight_list_name = \"{weightList}\""));
            }

            var lineStartOfNode = GetLineStart(vmdl, animation.Start);
            var text = new StringBuilder(vmdl[lineStartOfNode..animation.End]);

            foreach (var (index, length, replacement) in edits.OrderByDescending(static edit => edit.Index))
            {
                text.Remove(index - lineStartOfNode, length).Insert(index - lineStartOfNode, replacement);
            }

            return text.Append(',').ToString();
        }

        /// <summary>
        /// The model's animations, with where their own settings are, as opposed to those of their children.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="blends">Whether to include the blends of animations, e.g. the 1DBlend an aim pose parameter drives.</param>
        private static List<AnimFileNode> GetAnimFiles(string vmdl, bool blends = false)
        {
            var objects = FindObjects(vmdl);
            var animations = new List<AnimFileNode>();

            foreach (var (start, end) in objects)
            {
                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header
                    || !header.Groups["name"].Success
                    || !(header.Groups["class"].Value == "AnimFile" || (blends && header.Groups["class"].Value.EndsWith("Blend", StringComparison.Ordinal))))
                {
                    continue;
                }

                var children = objects.Where(child => child.Start > start && child.End <= end).ToList();

                Match? FindOwn(Regex regex)
                {
                    for (var match = regex.Match(vmdl, start, end - start); match.Success; match = match.NextMatch())
                    {
                        if (!children.Any(child => match.Index > child.Start && match.Index < child.End))
                        {
                            return match;
                        }
                    }

                    return null;
                }

                var activity = FindOwn(ActivityNameRegex())?.Groups["name"];
                var hidden = FindOwn(HiddenRegex())?.Groups["value"];
                var looping = FindOwn(LoopingRegex())?.Groups["value"];
                var childrenArray = FindOwn(ChildrenArrayRegex());

                List<(int Start, int End)> ChildrenOfClass(string className) => [.. children
                    .Where(child => ObjectHeaderRegex().Match(vmdl, child.Start) is { Success: true } childHeader
                        && childHeader.Groups["class"].Value == className)];

                animations.Add(new AnimFileNode(start, end, header.Groups["name"], activity?.Value, hidden?.Value == "true", looping?.Value == "true",
                    childrenArray == null ? null : childrenArray.Index + childrenArray.Length)
                {
                    ActivityValue = activity,
                    HiddenValue = hidden,
                    WeightListValue = FindOwn(WeightListNameRegex())?.Groups["name"],
                    ActivityModifiers = ChildrenOfClass("ActivityModifier"),
                    CycleOverrides = ChildrenOfClass("AnimCycleOverride"),
                    IsBlend = header.Groups["class"].Value != "AnimFile",
                    Delta = FindOwn(DeltaRegex())?.Groups["value"].Value == "true",
                    PoseParameters = [.. PoseParameterRegex().Matches(vmdl[start..end])
                        .Where(match => !children.Any(child => start + match.Index > child.Start && start + match.Index < child.End))
                        .Select(static match => match.Groups["name"].Value)
                        .Where(static name => name.Length > 0)],
                    SourceFile = FindOwn(SourceFilenameRegex())?.Groups["file"].Value,
                    SourceFileValue = FindOwn(SourceFilenameRegex())?.Groups["file"],
                    EndFrameValue = FindOwn(EndFrameRegex())?.Groups["value"],
                    StartFrame = FindOwn(StartFrameRegex()) is { } startFrame ? int.Parse(startFrame.Groups["value"].Value, CultureInfo.InvariantCulture) : 0,
                    ActivityWeight = FindOwn(ActivityWeightRegex()) is { } weight ? int.Parse(weight.Groups["value"].Value, CultureInfo.InvariantCulture) : 1,
                });
            }

            return animations;
        }

        /// <param name="ChildrenIndex">Where its children array opens, null when it has none.</param>
        private sealed record AnimFileNode(int Start, int End, Group Name, string? Activity, bool Hidden, bool Looping, int? ChildrenIndex)
        {
            public Group? ActivityValue { get; init; }
            public Group? HiddenValue { get; init; }
            public Group? WeightListValue { get; init; }
            public Group? SourceFileValue { get; init; }
            public Group? EndFrameValue { get; init; }
            public List<(int Start, int End)> ActivityModifiers { get; init; } = [];
            public List<(int Start, int End)> CycleOverrides { get; init; } = [];

            /// <summary>Whether it blends other animations rather than playing one of its own.</summary>
            public bool IsBlend { get; init; }

            /// <summary>Whether it adds to what plays rather than replacing it.</summary>
            public bool Delta { get; init; }

            /// <summary>The pose parameters a blend blends its poses by, e.g. "aim".</summary>
            public List<string> PoseParameters { get; init; } = [];

            /// <summary>The animation file it plays, null for blends.</summary>
            public string? SourceFile { get; init; }

            /// <summary>The first frame of the file it plays.</summary>
            public int StartFrame { get; init; }

            /// <summary>How often the game picks it over the other versions of its activity.</summary>
            public int ActivityWeight { get; init; } = 1;
        }

        /// <summary>
        /// Adds particles to the model's game data, so the model creates them when it spawns.
        /// </summary>
        public static string AddParticles(string vmdl, IEnumerable<ModelParticle> particles)
        {
            var entries = new StringBuilder();

            foreach (var particle in particles)
            {
                entries.Append(CultureInfo.InvariantCulture, $$"""

                    {
                        _class = "GenericGameData"
                        name = "{{Path.GetFileNameWithoutExtension(particle.Name)}}"
                        game_class = "particle_cfg"
                        game_keys =
                        {
                            name = resource:"{{particle.Name}}"
                            config = "{{particle.Config}}"
                        }
                    },
                    """);
            }

            if (entries.Length == 0)
            {
                return vmdl;
            }

            // Into the model's game data when it has some, or into a new game data list otherwise
            var gameDataList = GameDataListChildrenRegex().Match(vmdl);

            if (gameDataList.Success)
            {
                return Validate(vmdl.Insert(gameDataList.Index + gameDataList.Length, Indent(entries.ToString(), 5)));
            }

            var rootChildren = RootNodeChildrenRegex().Match(vmdl);

            if (!rootChildren.Success)
            {
                throw new InvalidDataException("The model's root node was not found");
            }

            var node = $$"""

                {
                    _class = "GameDataList"
                    children =
                    [{{Indent(entries.ToString(), 2)}}
                    ]
                },
                """;

            return Validate(vmdl.Insert(rootChildren.Index + rootChildren.Length, Indent(node, 3)));
        }

        /// <summary>
        /// Makes every sequence the hero only plays in the loadout screen create a particle as it starts: the loadout
        /// idles, the rare ones the game picks at random, and the ones the loadout picks by its "loadout" activity
        /// modifier, e.g. the spawn. Each stops its particle when another sequence starts, so only one is ever shown.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="getParticle">
        /// The particle a sequence creates, by its name and whether it loops, or null to leave it out. A looping one creates
        /// it again every loop, so its particle has to end with the loop.
        /// </param>
        /// <param name="config">The particles' control point configuration that places them on the model.</param>
        /// <param name="details">Receives a description of what was added.</param>
        public static string AddLoadoutParticle(string vmdl, Func<string, bool, string?> getParticle, string config, ICollection<string>? details = null)
        {
            var insertions = new List<(int Index, string Text)>();

            foreach (var animation in GetAnimFiles(vmdl))
            {
                var isLoadout = animation.Activity?.StartsWith("ACT_DOTA_LOADOUT", StringComparison.Ordinal) == true
                    || animation.ActivityModifiers.Any(range => ActivityNameRegex().Match(vmdl, range.Start, range.End - range.Start).Groups["name"].Value == "loadout");

                if (!isLoadout || getParticle(animation.Name.Value, animation.Looping) is not { } particle
                    || vmdl.AsSpan(animation.Start, animation.End - animation.Start).Contains($"resource:\"{particle}\"", StringComparison.Ordinal))
                {
                    continue;
                }

                var particleEvent = $$"""
                    {
                    	_class = "AnimEvent"
                    	event_class = "AE_CL_CREATE_PARTICLE_EFFECT_CFG"
                    	event_frame = 0
                    	event_keys =
                    	{
                    		name = resource:"{{particle}}"
                    		detach_from_owner = false
                    		always_run = true
                    		stop_on_seq_change = true
                    		stop_immediately = true
                    		use_layer_sequence = true
                    		tags = null
                    		config = "{{config}}"
                    		aggregate = false
                    	}
                    }
                    """.ReplaceLineEndings("\n");

                var depth = GetIndentation(vmdl, animation.Start);
                var text = "\n" + MoveIndentation(particleEvent, depth + 2) + ",";

                if (animation.ChildrenIndex is { } childrenIndex)
                {
                    insertions.Add((childrenIndex, text));
                }
                else
                {
                    var tabs = new string('\t', depth + 1);
                    insertions.Add((animation.Name.Index + animation.Name.Length + 1, $"\n{tabs}children =\n{tabs}[{text}\n{tabs}]"));
                }
            }

            if (insertions.Count == 0)
            {
                details?.Add("no loadout sequences to create the watermark");
                return vmdl;
            }

            foreach (var (index, text) in insertions.OrderByDescending(static insertion => insertion.Index))
            {
                vmdl = vmdl.Insert(index, text);
            }

            details?.Add($"{insertions.Count} loadout sequence{(insertions.Count == 1 ? "" : "s")} create the watermark");

            return Validate(vmdl);
        }

        /// <summary>
        /// Scales the whole model, its meshes, skeleton, animations, attachments and physics alike.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="scale">How much bigger to make it, 1 leaves it as it is.</param>
        public static string SetScale(string vmdl, float scale)
        {
            if (scale == 1f)
            {
                return vmdl;
            }

            var modifier = string.Create(CultureInfo.InvariantCulture, $$"""

                {
                    _class = "ModelModifier_ScaleAndMirror"
                    scale = {{scale:0.######}}
                    mirror_x = false
                    mirror_y = false
                    mirror_z = false
                    flip_bone_forward = false
                    swap_left_and_right_bones = false
                },
                """);

            var modifierList = ModelModifierListChildrenRegex().Match(vmdl);

            if (modifierList.Success)
            {
                return Validate(vmdl.Insert(modifierList.Index + modifierList.Length, Indent(modifier, 5)));
            }

            var rootChildren = RootNodeChildrenRegex().Match(vmdl);

            if (!rootChildren.Success)
            {
                throw new InvalidDataException("The model's root node was not found");
            }

            var node = $$"""

                {
                    _class = "ModelModifierList"
                    children =
                    [{{Indent(modifier, 2)}}
                    ]
                },
                """;

            return Validate(vmdl.Insert(rootChildren.Index + rootChildren.Length, Indent(node, 3)));
        }

        /// <summary>
        /// The particles a compiled model creates itself when it spawns, from its "particles_list" and
        /// "particle_cfg_list" game data, as package source paths.
        /// </summary>
        public static List<string> GetOwnParticles(IFileLoader fileLoader, string model)
        {
            using var resource = fileLoader.LoadFileCompiled(model);

            if (resource?.DataBlock is not Model modelData)
            {
                return [];
            }

            var particles = new List<string>();
            var keyValues = modelData.KeyValues;

            foreach (var listKey in ParticleListKeys)
            {
                if (!keyValues.ContainsKey(listKey) || keyValues[listKey].ValueType != KVValueType.Array)
                {
                    continue;
                }

                foreach (var entry in keyValues.GetArray(listKey) ?? [])
                {
                    // The compiler keeps the keys of these entries quoted
                    foreach (var (key, value) in entry.Children)
                    {
                        if (key?.Trim('"') == "name"
                            && value.ValueType == KVValueType.String
                            && value.ToString() is { } name
                            && name.EndsWith(".vpcf", StringComparison.OrdinalIgnoreCase)
                            && !particles.Contains(CharacterLoadout.NormalizePath(name), StringComparer.OrdinalIgnoreCase))
                        {
                            particles.Add(CharacterLoadout.NormalizePath(name));
                        }
                    }
                }
            }

            return particles;
        }

        /// <summary>
        /// Takes particles out of the model's game data, so the model no longer creates them when it spawns.
        /// </summary>
        /// <param name="vmdl">The .vmdl text.</param>
        /// <param name="particles">The particles to take out, as package source paths.</param>
        /// <param name="details">Gets what was taken out, for the export log.</param>
        public static string RemoveParticles(string vmdl, IReadOnlySet<string> particles, ICollection<string>? details = null)
        {
            if (particles.Count == 0)
            {
                return vmdl;
            }

            var removals = new List<(int Start, int End)>();
            var removed = new List<string>();

            foreach (var (start, end) in FindObjects(vmdl))
            {
                if (ObjectHeaderRegex().Match(vmdl, start) is not { Success: true } header
                    || header.Groups["class"].Value != "GenericGameData"
                    || removals.Any(removal => start > removal.Start && end <= removal.End))
                {
                    continue;
                }

                var gameClass = GameClassRegex().Match(vmdl, start, end - start);

                if (!gameClass.Success || gameClass.Groups["class"].Value is not ("particle" or "particle_cfg"))
                {
                    continue;
                }

                foreach (Match path in QuotedParticlePathRegex().Matches(vmdl[start..end]))
                {
                    var particle = CharacterLoadout.NormalizePath(path.Groups["path"].Value);

                    if (particles.Contains(particle))
                    {
                        removals.Add((start, end));
                        removed.Add(particle);
                        break;
                    }
                }
            }

            if (removals.Count == 0)
            {
                return vmdl;
            }

            foreach (var (start, end) in removals.OrderByDescending(static removal => removal.Start))
            {
                var lineStart = GetLineStart(vmdl, start);
                vmdl = string.Concat(vmdl.AsSpan(0, lineStart), vmdl.AsSpan(GetLineEnd(vmdl, end)));
            }

            foreach (var particle in removed.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                details?.Add($"without {Path.GetFileNameWithoutExtension(particle)}");
            }

            return Validate(vmdl);
        }

        /// <summary>
        /// Whether a particle a model creates itself looks like staging for the loadout screen or hero selection rather than
        /// part of the hero, e.g. a glowing circle on the ground: it is set up for the loadout screen at the world origin,
        /// see <see cref="IsStagedForLoadout"/>, or its name says it is a ground circle, ring or pedestal effect.
        /// </summary>
        public static bool LooksLikeStaging(IFileLoader fileLoader, string particle)
        {
            var name = Path.GetFileNameWithoutExtension(particle);
            var words = name.Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries);

            if (words.Any(static word => word.Equals("loadout", StringComparison.OrdinalIgnoreCase)
                || word.Equals("pedestal", StringComparison.OrdinalIgnoreCase)
                || word.Equals("circle", StringComparison.OrdinalIgnoreCase)
                || word.Equals("ring", StringComparison.OrdinalIgnoreCase)
                || word.Equals("ground", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return IsStagedForLoadout(fileLoader, particle);
        }

        /// <summary>
        /// Picks the control point configuration a particle plays under in game, which drives all of its control points
        /// from the model's attachments: the "game" one, else one made for something other than the preview, else the
        /// preview one, which most item particles only have. Configurations staged for the loadout screen are skipped,
        /// see <see cref="IsStagedForLoadout"/>, so without another one the particle follows the model.
        /// </summary>
        public static ModelParticle ResolveParticle(IFileLoader fileLoader, string particle)
        {
            var names = GetControlPointConfigurations(fileLoader, particle)
                .Where(static configuration => !configuration.StagedForLoadout && configuration.Name.Length > 0)
                .Select(static configuration => configuration.Name)
                .ToList();

            var config = names.FirstOrDefault(static name => name.Equals("game", StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault(static name => !name.Equals("preview", StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault()
                ?? string.Empty;

            return new ModelParticle(particle, config);
        }

        /// <summary>
        /// Whether an animation is made for the loadout screen, e.g. a cape swept into a pose to be shown off, even when
        /// it is the model's idle one. Layered on the hero's sequences in game it would hold that pose throughout.
        /// </summary>
        public static bool IsLoadoutAnimation(string name) => name.Contains("loadout", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether a particle only comes with control point configurations for the loadout screen that put all of its
        /// control points at the world origin, where the hero stands in it. Created on a model in game, it stays behind
        /// at the map's origin, e.g. the ground glow of Drow Ranger's arcana.
        /// </summary>
        public static bool IsStagedForLoadout(IFileLoader fileLoader, string particle)
        {
            var configurations = GetControlPointConfigurations(fileLoader, particle);

            return configurations.Count > 0 && configurations.All(static configuration => configuration.StagedForLoadout);
        }

        /// <summary>
        /// Adds operators to a decompiled particle that set control points to fixed values, which the game otherwise sets
        /// on the particle when an item creates it, e.g. the color of an arcana style's effect. Children read the control
        /// points of the particle they are part of, so setting them on the particle the game creates is enough.
        /// </summary>
        /// <param name="vpcf">The .vpcf text.</param>
        /// <param name="controlPoints">The values to set, by control point.</param>
        public static string SetControlPoints(string vpcf, IReadOnlyDictionary<int, Vector3> controlPoints)
        {
            var operators = new StringBuilder();

            static string Format(float value) => value.ToString("0.0#####", CultureInfo.InvariantCulture);

            // Newer formats dropped the world location flag for a transform input, and an unknown key is ignored, which
            // leaves the value relative to the particle's first control point: offset by wherever the hero stands
            var formatVersion = ParticleFormatRegex().Match(vpcf) is { Success: true } format
                ? int.Parse(format.Groups["version"].ValueSpan, CultureInfo.InvariantCulture)
                : 0;
            var worldLocation = formatVersion >= TransformInputFormatVersion
                ? "m_transformInput = { m_nType = \"PT_TYPE_INVALID\" }"
                : "m_bUseWorldLocation = true";

            foreach (var (number, value) in controlPoints.OrderBy(static controlPoint => controlPoint.Key))
            {
                operators.Append(CultureInfo.InvariantCulture, $$"""

                    {
                        _class = "C_OP_SetSingleControlPointPosition"
                        m_nCP1 = {{number}}
                        m_vecCP1Pos = [ {{Format(value.X)}}, {{Format(value.Y)}}, {{Format(value.Z)}} ]
                        {{worldLocation}}
                    },
                    """);
            }

            if (operators.Length == 0)
            {
                return vpcf;
            }

            var preEmissionOperators = PreEmissionOperatorsRegex().Match(vpcf);
            string edited;

            if (preEmissionOperators.Success)
            {
                edited = vpcf.Insert(preEmissionOperators.Index + preEmissionOperators.Length, Indent(operators.ToString(), 2));
            }
            else
            {
                var rootEnd = vpcf.LastIndexOf('}', StringComparison.Ordinal);

                if (rootEnd < 0)
                {
                    throw new InvalidDataException("The particle's root was not found");
                }

                edited = vpcf.Insert(rootEnd, $"\tm_PreEmissionOperators = \n\t[{Indent(operators.ToString(), 2)}\n\t]\n");
            }

            // Better not to edit the particle at all than to break it
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(edited));
            KVObject root = KVDocumentExtensions.ParseKV3(stream);

            if (root.GetArray("m_PreEmissionOperators") is not { Count: > 0 })
            {
                throw new InvalidDataException("The control point operators were not added");
            }

            return edited;
        }

        private static List<(string Name, bool StagedForLoadout)> GetControlPointConfigurations(IFileLoader fileLoader, string particle)
        {
            using var resource = fileLoader.LoadFileCompiled(particle);

            if (resource?.DataBlock is not ParticleSystem particleSystem)
            {
                return [];
            }

            static bool IsAtWorldOrigin(KVObject driver)
                => driver.ContainsKey("m_iAttachType")
                    && driver.GetEnumValue<ParticleAttachment>("m_iAttachType") == ParticleAttachment.PATTACH_WORLDORIGIN;

            return [.. (particleSystem.GetUpgradedData().GetArray("m_controlPointConfigurations") ?? [])
                .Select(static configuration =>
                {
                    var name = configuration.GetStringProperty("m_name", string.Empty);
                    var drivers = configuration.GetArray("m_drivers") ?? [];

                    return (name, name.Contains("loadout", StringComparison.OrdinalIgnoreCase) && drivers.Count > 0 && drivers.All(IsAtWorldOrigin));
                })];
        }

        /// <summary>
        /// Indents text written with four spaces per level the way the model extractor does, with tabs.
        /// </summary>
        private static string Indent(string text, int depth)
        {
            var lines = text.Split('\n');

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];

                if (line.Length == 0)
                {
                    continue;
                }

                var spaces = line.Length - line.TrimStart(' ').Length;
                lines[i] = new string('\t', depth + spaces / 4) + line.TrimStart(' ');
            }

            return string.Join('\n', lines);
        }

        private static IReadOnlyList<KVObject> GetRootChildren(string vmdl)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(vmdl));
            KVObject root = KVDocumentExtensions.ParseKV3(stream);

            return root.GetSubCollection("rootNode")?.GetArray("children") ?? [];
        }

        /// <summary>
        /// Makes sure an edit left the file readable, it is better not to edit it at all than to break it.
        /// </summary>
        private static string Validate(string vmdl)
        {
            GetRootChildren(vmdl);
            return vmdl;
        }

        private sealed record MaterialRemap(string Class, string From, string To);

        private sealed record BodyGroupNode(string Name, List<BodyGroupChoiceNode> Choices);

        private sealed record BodyGroupChoiceNode(string Name, string[] Meshes);

        /// <param name="All">Whether this is the group of meshes shown at every level of detail.</param>
        private sealed record LodGroupNode(bool All, HashSet<string> Meshes);

        /// <summary>
        /// Adds a group's remaps, unless an earlier remap already swaps the same material.
        /// </summary>
        private static void AddRemaps(List<MaterialRemap> remaps, KVObject group)
        {
            foreach (var remap in group.GetArray("remaps") ?? [])
            {
                var from = remap.GetStringProperty("from");

                if (!string.IsNullOrEmpty(from))
                {
                    AddRemap(remaps, new MaterialRemap(remap.GetStringProperty("_class", "BaseMaterialRemap"), from, remap.GetStringProperty("to", string.Empty)));
                }
            }
        }

        private static void AddRemap(List<MaterialRemap> remaps, MaterialRemap remap)
        {
            if (!remaps.Any(existing => existing.From.Equals(remap.From, StringComparison.OrdinalIgnoreCase)))
            {
                remaps.Add(remap);
            }
        }

        private static string SetDefaultRemaps(string vmdl, List<MaterialRemap> remaps)
        {
            var text = new StringBuilder("[\n");

            foreach (var (remapClass, from, to) in remaps)
            {
                text.Append(CultureInfo.InvariantCulture, $"\t\t\t\t\t\t\t{{\n\t\t\t\t\t\t\t\t_class = \"{remapClass}\"\n\t\t\t\t\t\t\t\tfrom = \"{from}\"\n\t\t\t\t\t\t\t\tto = \"{to}\"\n\t\t\t\t\t\t\t}},\n");
            }

            text.Append("\t\t\t\t\t\t]");

            var match = DefaultMaterialGroupRemapsRegex().Match(vmdl);

            if (!match.Success)
            {
                throw new InvalidDataException("The model's default material group was not found");
            }

            var remapsArray = match.Groups["remaps"];

            return Validate(string.Concat(vmdl.AsSpan(0, remapsArray.Index), text.ToString(), vmdl.AsSpan(remapsArray.Index + remapsArray.Length)));
        }

        /// <summary>
        /// The nodes of a list node, e.g. the render meshes of the "RenderMeshList", looking into folders.
        /// </summary>
        private static IEnumerable<KVObject> GetListNodes(IReadOnlyList<KVObject> rootChildren, string listClass)
        {
            static IEnumerable<KVObject> Flatten(IEnumerable<KVObject> nodes)
                => nodes.SelectMany(static node => node.GetStringProperty("_class") == "Folder"
                    ? Flatten(node.GetArray("children") ?? [])
                    : [node]);

            return Flatten(rootChildren
                .Where(node => node.GetStringProperty("_class") == listClass)
                .SelectMany(static node => node.GetArray("children") ?? []));
        }

        private static HashSet<string> GetNodeNames(IReadOnlyList<KVObject> rootChildren, string listClass)
            => GetListNodes(rootChildren, listClass)
                .Select(static node => node.GetStringProperty("name", string.Empty))
                .ToHashSet(StringComparer.Ordinal);

        private static List<BodyGroupNode> GetBodyGroups(IReadOnlyList<KVObject> rootChildren)
            => [.. GetListNodes(rootChildren, "BodyGroupList")
                .Where(static node => node.GetStringProperty("_class") == "BodyGroup")
                .Select(static node => new BodyGroupNode(
                    node.GetStringProperty("name", string.Empty),
                    [.. (node.GetArray("children") ?? [])
                        .Where(static choice => choice.GetStringProperty("_class") == "BodyGroupChoice")
                        .Select(static choice => new BodyGroupChoiceNode(choice.GetStringProperty("name", string.Empty), choice.GetArray<string>("meshes") ?? []))]))
                .Where(static group => group.Choices.Count > 0)];

        private static List<LodGroupNode> GetLodGroups(IReadOnlyList<KVObject> rootChildren)
            => [.. GetListNodes(rootChildren, "LODGroupList")
                .Where(static node => node.GetStringProperty("_class") is "LODGroup" or "LODGroupAll")
                .Select(static node => new LodGroupNode(
                    node.GetStringProperty("_class") == "LODGroupAll",
                    (node.GetArray("mesh_references") ?? [])
                        .Select(static reference => reference.GetStringProperty("mesh_name", string.Empty))
                        .ToHashSet(StringComparer.Ordinal)))];

        private static IReadOnlyList<KVObject> GetMaterialGroups(IReadOnlyList<KVObject> rootChildren)
            => [.. GetListNodes(rootChildren, "MaterialGroupList")];

        /// <summary>
        /// Which of a model's levels of detail a mesh from another model goes into: the same level it is in there, or
        /// every level when it is shown at all of them there.
        /// </summary>
        private static List<int> GetLodTargets(List<LodGroupNode> lodGroups, List<LodGroupNode> otherLodGroups, string mesh)
        {
            var levels = lodGroups.Select((group, index) => (group, index)).Where(static lod => !lod.group.All).Select(static lod => lod.index).ToList();
            var allLevels = lodGroups.FindIndex(static group => group.All);
            var otherLevel = otherLodGroups.Where(static group => !group.All).ToList().FindIndex(group => group.Meshes.Contains(mesh));

            if (otherLevel >= 0 && levels.Count > 0)
            {
                return [levels[Math.Min(otherLevel, levels.Count - 1)]];
            }

            return allLevels >= 0 ? [allLevels] : levels;
        }

        /// <summary>
        /// Where every object in the text starts and ends, the end being past its closing brace, outer objects first.
        /// </summary>
        private static List<(int Start, int End)> FindObjects(string text)
        {
            var objects = new List<(int Start, int End)>();
            var open = new Stack<int>();

            // The header comment holds braces of its own
            var i = text.StartsWith("<!--", StringComparison.Ordinal) ? text.IndexOf("-->", StringComparison.Ordinal) + 3 : 0;

            for (; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case '"':
                        if (string.CompareOrdinal(text, i, "\"\"\"", 0, 3) == 0)
                        {
                            var end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                            i = end < 0 ? text.Length : end + 2;
                            break;
                        }

                        for (i++; i < text.Length && text[i] != '"'; i++)
                        {
                            if (text[i] == '\\')
                            {
                                i++;
                            }
                        }

                        break;

                    case '/' when i + 1 < text.Length && text[i + 1] == '/':
                        i = text.IndexOf('\n', i, StringComparison.Ordinal);
                        i = i < 0 ? text.Length : i;
                        break;

                    case '{':
                        open.Push(i);
                        break;

                    case '}' when open.Count > 0:
                        objects.Add((open.Pop(), i + 1));
                        break;
                }
            }

            objects.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            return objects;
        }

        /// <summary>
        /// Moves back over the indentation before a node.
        /// </summary>
        private static int GetLineStart(string text, int index)
        {
            while (index > 0 && text[index - 1] is ' ' or '\t')
            {
                index--;
            }

            return index;
        }

        /// <summary>
        /// Moves past the comma separating a node from the next one and the rest of its line.
        /// </summary>
        private static int GetLineEnd(string text, int index)
        {
            while (index < text.Length && text[index] is ' ' or '\t')
            {
                index++;
            }

            if (index < text.Length && text[index] == ',')
            {
                index++;
            }

            while (index < text.Length && text[index] is ' ' or '\t' or '\r')
            {
                index++;
            }

            return index < text.Length && text[index] == '\n' ? index + 1 : index;
        }

        private static int GetIndentation(string text, int index) => index - GetLineStart(text, index);

        /// <summary>
        /// A node's text with its indentation, to be copied into another model, renamed on the way.
        /// </summary>
        private static string GetNodeText(string text, int start, int end, Group name, string newName)
        {
            var lineStart = GetLineStart(text, start);
            var nodeText = name.Success
                ? string.Concat(text.AsSpan(lineStart, name.Index - lineStart), newName, text.AsSpan(name.Index + name.Length, end - name.Index - name.Length))
                : text[lineStart..end];

            return nodeText + ",";
        }

        /// <summary>
        /// A node's text without an activity of its own, the activities of its children are kept.
        /// </summary>
        private static string ClearOwnActivity(string nodeText)
        {
            var propertyIndentation = GetIndentation(nodeText, nodeText.IndexOf('{', StringComparison.Ordinal)) + 1;

            return ActivityNameRegex().Replace(nodeText, match => GetIndentation(nodeText, match.Index) == propertyIndentation
                ? "activity_name = \"\"" : match.Value);
        }

        [GeneratedRegex(@"\G\{\s*_class\s*=\s*""(?<class>[^""]*)""(?:\s*name\s*=\s*""(?<name>[^""]*)"")?", RegexOptions.CultureInvariant)]
        private static partial Regex ObjectHeaderRegex();

        [GeneratedRegex(@"(?<prefix>_class\s*=\s*""AnimBindPose""\s*name\s*=\s*"")(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex BindPoseNodeRegex();

        [GeneratedRegex(@"_class\s*=\s*""Anim\w*Layer""", RegexOptions.CultureInvariant)]
        private static partial Regex AnimLayerRegex();

        [GeneratedRegex(@"\bdisabled\s*=\s*true\b", RegexOptions.CultureInvariant)]
        private static partial Regex DisabledRegex();

        [GeneratedRegex(@"activity_name\s*=\s*""(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex ActivityNameRegex();

        [GeneratedRegex(@"\G\{\s*mesh_name\s*=\s*""(?<name>[^""]*)""\s*\}", RegexOptions.CultureInvariant)]
        private static partial Regex MeshReferenceRegex();

        [GeneratedRegex(@"mesh_references\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex MeshReferencesRegex();

        [GeneratedRegex(@"_class\s*=\s*""RenderMeshList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex RenderMeshListChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""AttachmentList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex AttachmentListChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""DefaultMaterialGroup""[^\[\]{}]*?remaps\s*=\s*(?<remaps>\[[^\[\]]*\])", RegexOptions.CultureInvariant)]
        private static partial Regex DefaultMaterialGroupRemapsRegex();

        [GeneratedRegex(@"_class\s*=\s*""GameDataList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex GameDataListChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""ModelModifierList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex ModelModifierListChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""AnimationList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex AnimationListChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""WeightListList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex WeightListListChildrenRegex();

        [GeneratedRegex(@"\bmodel\s*=\s*""(?<model>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex IncludedModelRegex();

        [GeneratedRegex(@"\bdelta\s*=\s*(?<value>true|false)\b", RegexOptions.CultureInvariant)]
        private static partial Regex DeltaRegex();

        [GeneratedRegex(@"\b(?:poseParam|row_pose_param_name|col_pose_param_name)\s*=\s*""(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex PoseParameterRegex();

        [GeneratedRegex(@"(?<prefix>\bto\s*=\s*"")(?<to>[^""]*\.vmat)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex RemapTargetRegex();

        [GeneratedRegex(@"event_class\s*=\s*""AE_DOTA_SUPPRESS_CONSTANT_LAYER""\s*event_frame\s*=\s*(?<frame>-?[0-9]+)\s*event_keys\s*=\s*\{\s*suppress\s*=\s*(?<suppress>true|false)", RegexOptions.CultureInvariant)]
        private static partial Regex SuppressConstantLayerRegex();

        [GeneratedRegex(@"event_class\s*=\s*""AE_CL_ENABLE_BODYGROUP""\s*event_frame\s*=\s*-?[0-9]+\s*event_keys\s*=\s*\{\s*name\s*=\s*""(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex EnableBodyGroupRegex();

        [GeneratedRegex(@"\bsource_filename\s*=\s*""(?<file>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex SourceFilenameRegex();

        [GeneratedRegex(@"\bstart_frame\s*=\s*(?<value>-?[0-9]+)", RegexOptions.CultureInvariant)]
        private static partial Regex StartFrameRegex();

        [GeneratedRegex(@"\bactivity_weight\s*=\s*(?<value>[0-9]+)", RegexOptions.CultureInvariant)]
        private static partial Regex ActivityWeightRegex();

        [GeneratedRegex(@"\bhidden\s*=\s*(?<value>true|false)\b", RegexOptions.CultureInvariant)]
        private static partial Regex HiddenRegex();

        [GeneratedRegex(@"\blooping\s*=\s*(?<value>true|false)\b", RegexOptions.CultureInvariant)]
        private static partial Regex LoopingRegex();

        [GeneratedRegex(@"\bchildren\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex ChildrenArrayRegex();

        [GeneratedRegex(@"\bweight_list_name\s*=\s*""(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex WeightListNameRegex();

        [GeneratedRegex(@"_class\s*=\s*""RootNode""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex RootNodeChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""Softbody""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex SoftbodyChildrenRegex();

        [GeneratedRegex(@"_class\s*=\s*""ClothProxyMeshList""\s*children\s*=\s*\[", RegexOptions.CultureInvariant)]
        private static partial Regex ClothProxyMeshListChildrenRegex();

        [GeneratedRegex(@"\$cloth_m(?<mesh>[0-9]+)p", RegexOptions.CultureInvariant)]
        private static partial Regex ProxyNodeRegex();

        [GeneratedRegex(@"_class\s*=\s*""ClothParams""", RegexOptions.CultureInvariant)]
        private static partial Regex ClothParamsRegex();

        [GeneratedRegex(@"(?<prefix>_class\s*=\s*""ClothNode""\s*name\s*=\s*"")(?<name>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex ClothNodeNameRegex();

        [GeneratedRegex(@"\bvertex_map\s*=\s*""(?<map>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex VertexMapRegex();

        [GeneratedRegex(@"\{\s*joint_name\s*=\s*""(?<name>[^""]*)""[^{}]*\}", RegexOptions.CultureInvariant)]
        private static partial Regex ClothJointRegex();

        [GeneratedRegex(@"event_class\s*=\s*""AE_CL_CLOTH_EFFECT""[^{}]*event_keys\s*=\s*\{[^{}]*?FeEffectName\s*=\s*""(?<effect>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex ClothEffectEventRegex();

        [GeneratedRegex(@"\bOperation\s*=\s*1\b", RegexOptions.CultureInvariant)]
        private static partial Regex ClothEffectOperationRegex();

        [GeneratedRegex(@"\bframerate\s*=\s*(?<value>[0-9.]+)", RegexOptions.CultureInvariant)]
        private static partial Regex FramerateRegex();

        [GeneratedRegex(@"\bend_frame\s*=\s*(?<value>-?[0-9]+)", RegexOptions.CultureInvariant)]
        private static partial Regex EndFrameRegex();

        [GeneratedRegex(@"\b(?<key>(?:event|start|peak|tail|end)_frame\s*=\s*)(?<value>-?[0-9]+)", RegexOptions.CultureInvariant)]
        private static partial Regex ChildFrameRegex();

        [GeneratedRegex(@"\bgame_class\s*=\s*""(?<class>[^""]*)""", RegexOptions.CultureInvariant)]
        private static partial Regex GameClassRegex();

        [GeneratedRegex(@"""(?<path>[^""]+\.vpcf)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex QuotedParticlePathRegex();

        // The particle format that replaced m_bUseWorldLocation with m_transformInput
        private const int TransformInputFormatVersion = 57;

        [GeneratedRegex(@"format:vpcf(?<version>\d+)", RegexOptions.CultureInvariant)]
        private static partial Regex ParticleFormatRegex();

        // Only the root's own, which the decompiler writes one tab in
        [GeneratedRegex(@"^\tm_PreEmissionOperators\s*=\s*\[", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
        private static partial Regex PreEmissionOperatorsRegex();
    }
}
