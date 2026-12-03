// Character export feature of BetterSource2Viewer.
// Copyright (c) 2026 J0nathan550 (https://t.me/j0nvpk).
// Selling mods made of its exports, and crediting it, is governed by LICENSE.md in this directory.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GUI.Forms;
using GUI.Utils;
using ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.IO;
using ValveResourceFormat.ResourceTypes;
using ValveResourceFormat.Serialization.KeyValues;
using VmdlExtractor;

namespace GUI.Types.Exporter.CharacterAssets
{
    /// <summary>
    /// Exports a Dota 2 hero wearing a chosen set of cosmetic items, as read from the package's items_game.txt, into an
    /// addon. Sources go into its content folder, laid out like the package: models through the custom model extractor
    /// so they recompile as is, everything else through the built-in decompiler. Icons go into its game folder as the
    /// compiled images the game has, renamed over the hero's own.
    /// </summary>
    static partial class CharacterAssetsExporter
    {
        /// <summary>
        /// Whether the package has the items_game.txt and hero scripts an export is read from.
        /// </summary>
        public static bool CanExport(VrfGuiContext? context)
            => context?.CurrentPackage is { } package && ItemsGameCatalog.IsAvailable(package);

        /// <summary>
        /// Asks for a hero and its items from the context's package, then exports them.
        /// </summary>
        public static async Task ExportAsync(VrfGuiContext context)
        {
            if (context.CurrentPackage == null)
            {
                return;
            }

            var vpkPath = context.FileName;

            if (string.IsNullOrEmpty(vpkPath) || !File.Exists(vpkPath))
            {
                await AppMessageDialogs.ShowMessageAsync(
                    "Character assets can only be exported from a package opened from disk.",
                    "Cannot export character assets",
                    MessageIcon.Warning).ConfigureAwait(true);
                return;
            }

            using var package = new Package();
            package.OptimizeEntriesForBinarySearch(StringComparison.OrdinalIgnoreCase);

            try
            {
                package.Read(vpkPath);
            }
            catch (Exception ex)
            {
                Log.Error(nameof(CharacterAssetsExporter), $"Failed to open VPK: {ex.Message}");
                return;
            }

            var catalog = await LoadCatalogAsync(package).ConfigureAwait(true);

            if (catalog == null)
            {
                return;
            }

            if (catalog.Heroes.Count == 0)
            {
                await AppMessageDialogs.ShowMessageAsync(
                    "No heroes were found in the package's hero scripts.",
                    "Cannot export character assets",
                    MessageIcon.Warning).ConfigureAwait(true);
                return;
            }

            CharacterLoadout loadout;
            CharacterExportOptions options;
            string contentRoot;
            string? gameRoot;

            using (var form = new CharacterSelectForm(catalog, context, package))
            {
                if (await form.ShowDialogAsync().ConfigureAwait(true) != DialogResult.OK || form.SelectedHero == null || form.ContentFolder == null)
                {
                    return;
                }

                loadout = form.CreateLoadout();
                options = form.Options;
                contentRoot = form.ContentFolder;
                gameRoot = form.GameFolder;
            }

            await WatermarkUnlock.VerifyAsync().ConfigureAwait(true);
            await RunInDialogAsync(vpkPath, package, loadout, options, contentRoot, gameRoot).ConfigureAwait(true);
        }

        /// <summary>The folder under both "content" and "game" that holds the game's addons.</summary>
        public const string AddonsFolderName = "dota_addons";

        /// <summary>
        /// Whether a name works as an addon folder name: lowercase letters, digits and underscores.
        /// </summary>
        public static bool IsValidAddonName(string name) => AddonNameRegex().IsMatch(name);

        [GeneratedRegex("^[a-z0-9_]+$")]
        private static partial Regex AddonNameRegex();

        /// <summary>
        /// The content and game folders of an addon named <paramref name="addonName"/> in the game's install folder,
        /// "dota 2 beta/content/dota_addons/name" and "dota 2 beta/game/dota_addons/name".
        /// </summary>
        public static (string Content, string Game) GetAddonFolders(string gameInstallFolder, string addonName) => (
            Path.Combine(gameInstallFolder, "content", AddonsFolderName, addonName),
            Path.Combine(gameInstallFolder, "game", AddonsFolderName, addonName));

        /// <summary>
        /// Splits a content folder laid out like "dota 2 beta/content/dota_addons/name" into the install folder and the addon name.
        /// </summary>
        public static bool TryParseAddonFolder(string contentFolder, out string gameInstallFolder, out string addonName)
        {
            gameInstallFolder = string.Empty;
            addonName = string.Empty;

            if (!Path.IsPathFullyQualified(contentFolder))
            {
                return false;
            }

            var name = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentFolder));
            var addons = Path.GetDirectoryName(name);
            var content = Path.GetDirectoryName(addons);
            var install = Path.GetDirectoryName(content);

            if (install == null || addons == null || content == null
                || !Path.GetFileName(addons).Equals(AddonsFolderName, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(content).Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            gameInstallFolder = install;
            addonName = Path.GetFileName(name);
            return true;
        }

        /// <summary>
        /// The game's install folder ("dota 2 beta") that a file inside it, such as the opened VPK, belongs to.
        /// </summary>
        public static string? FindGameInstallFolder(string? path)
        {
            for (var folder = string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(Path.GetFullPath(path)); folder != null; folder = Path.GetDirectoryName(folder))
            {
                if (Directory.Exists(Path.Combine(folder, "game", "dota")))
                {
                    return folder;
                }
            }

            return null;
        }

        /// <summary>
        /// Creates the addon's content and game folders up front, so the game finds the addon even when the export
        /// writes nothing compiled into its game folder.
        /// </summary>
        private static void CreateAddonFolders(string contentRoot, string? gameRoot, IProgress<string> progress)
        {
            foreach (var folder in new[] { contentRoot, gameRoot ?? GetGameFolder(contentRoot) })
            {
                if (folder == null || Directory.Exists(folder))
                {
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(folder);
                    progress.Report($"Created \"{folder}\"");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    progress.Report($"Failed to create \"{folder}\": {e.Message}");
                }
            }
        }

        /// <summary>
        /// The game folder of an addon from its content folder, which mirror each other under the game's install:
        /// "content/dota_addons/name" goes with "game/dota_addons/name".
        /// </summary>
        public static string? GetGameFolder(string contentFolder)
        {
            var parts = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentFolder)).Split(Path.DirectorySeparatorChar);
            var content = Array.FindLastIndex(parts, static part => part.Equals("content", StringComparison.OrdinalIgnoreCase));

            if (content < 0)
            {
                return null;
            }

            parts[content] = "game";

            return string.Join(Path.DirectorySeparatorChar, parts);
        }

        private static async Task<ItemsGameCatalog?> LoadCatalogAsync(Package package)
        {
            ItemsGameCatalog? catalog = null;

            using var dialog = new GenericProgressForm { Text = "Reading items_game.txt..." };

            dialog.OnProcess = cancellationToken =>
            {
                try
                {
                    catalog = ItemsGameCatalog.Load(package, dialog, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    catalog = null;
                }
                return Task.CompletedTask;
            };

            await dialog.ShowDialogAsync().ConfigureAwait(true);

            return catalog;
        }

        private static async Task RunInDialogAsync(string vpkPath, Package package, CharacterLoadout loadout, CharacterExportOptions options,
            string contentRoot, string? gameRoot)
        {
            var hero = loadout.Hero;
            var items = loadout.Items;

            using var dialog = new CustomVmdlExtractProgressForm
            {
                StayOpenOnCompletion = true,
                Text = $"Exporting {hero.DisplayName}...",
            };

            dialog.AppendLine($"Exporting {hero.DisplayName} with {items.Count} item{(items.Count == 1 ? "" : "s")} to \"{contentRoot}\"");

            if (gameRoot != null)
            {
                dialog.AppendLine($"Compiled files go to \"{gameRoot}\"");
            }

            foreach (var item in items)
            {
                dialog.AppendLine($"  [{item.Item.Slot}] {item.Item.Name}{(item.StyleName != null ? $" ({item.StyleName})" : string.Empty)}");
            }

            dialog.OnProcess = cancellationToken =>
            {
                Export(vpkPath, package, loadout, options, contentRoot, gameRoot, dialog, cancellationToken);
                return Task.CompletedTask;
            };

            await dialog.ShowDialogAsync().ConfigureAwait(true);
        }

        /// <param name="contentRoot">The addon's content folder, which gets the sources.</param>
        /// <param name="gameRoot">The addon's game folder, which gets the compiled icons, or null to leave them out.</param>
        internal static void Export(string vpkPath, Package package, CharacterLoadout loadout, CharacterExportOptions options,
            string contentRoot, string? gameRoot, IProgress<string> progress, CancellationToken cancellationToken)
        {
            var startTimestamp = Stopwatch.GetTimestamp();

            Log.Info(nameof(CharacterAssetsExporter), $"Character export of {loadout.Hero.Name} started to \"{contentRoot}\"");

            CreateAddonFolders(contentRoot, gameRoot, progress);

            // The vendored extractor reports through the console, which goes to the export log while it runs
#pragma warning disable RS0030
            var originalOut = Console.Out;
            var originalError = Console.Error;
            using var stdOutWriter = new CustomVmdlExporter.LogTextWriter(isError: false, progress);
            using var stdErrWriter = new CustomVmdlExporter.LogTextWriter(isError: true, progress);
            Console.SetOut(stdOutWriter);
            Console.SetError(stdErrWriter);
#pragma warning restore RS0030

            try
            {
                using var fileLoader = new GameFileLoader(package, vpkPath);

                progress.Report("Collecting dependencies...");

                var plan = new CharacterDependencyCollector(package, fileLoader, progress).Collect(loadout, options, cancellationToken);

                progress.Report($"Found {plan.Models.Count} models, {plan.Materials.Count} materials, {plan.Resources.Count} particles and sound events, {plan.RawFiles.Count} other files and {plan.IconReplacements.Count} icons");

                foreach (var missing in plan.Missing)
                {
                    progress.Report($"  ! not found: {missing}");
                }

                var writtenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var failed = 0;

                failed += ExportModels(plan.Models, vpkPath, contentRoot, fileLoader, progress, cancellationToken);
                failed += ExportMaterials(plan, contentRoot, fileLoader, loadout, options, progress, writtenFiles, cancellationToken);
                failed += ExportResources(plan.Resources, contentRoot, fileLoader, progress, writtenFiles, cancellationToken);
                failed += ExportRawFiles(plan.RawFiles, contentRoot, fileLoader, progress, writtenFiles, cancellationToken);
                failed += ApplyParticleRedirects(plan.ParticleRedirects, contentRoot, fileLoader, progress);
                failed += ApplyControlPoints(plan.ParticleControlPoints, contentRoot, progress);
                failed += ApplyGemColorTint(plan, contentRoot, progress);
                failed += ApplyReplacements(plan, contentRoot, fileLoader, progress);
                failed += ApplyMaterialCopies(plan, contentRoot, progress);
                if (options.ParticleRecolorOptions.Count > 0)
                {
                    progress.Report("Applying Prismatic particle recolors (VPCF-Editor)...");
                    var processedParticles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var (particlePath, targetColor) in options.ParticleRecolorOptions)
                    {
                        try
                        {
                            VpcfColorEditor.RecolorParticleSystem(
                                particlePath,
                                targetColor,
                                contentRoot,
                                fileLoader,
                                processedParticles,
                                progress);
                        }
                        catch (Exception ex)
                        {
                            progress.Report($"  ! Failed to recolor particle '{particlePath}': {ex.Message}");
                        }
                    }
                }
                failed += ApplySoundReplacements(plan.SoundEventEdits, contentRoot, fileLoader, progress);
                failed += ExportResources(plan.Resources, contentRoot, fileLoader, progress, writtenFiles, cancellationToken);
                failed += ExportIcons(plan.IconReplacements, gameRoot, fileLoader, progress, cancellationToken);
                failed += ExportSprites(plan.SpriteReplacements, gameRoot, package, progress);
                failed += ExportDefaultItems(plan.DefaultItemSwaps, gameRoot, package, progress);
                failed += ExportPortraits(plan.PortraitReplacements, gameRoot, package, progress);

                foreach (var note in plan.Notes)
                {
                    progress.Report($"  - {note}");
                }

                var completedText = $"Export completed in {GenericProgressForm.FormatTime(Stopwatch.GetElapsedTime(startTimestamp))}";

                if (failed > 0)
                {
                    completedText += $", {failed} file{(failed == 1 ? "" : "s")} failed";
                }

                if (plan.Missing.Count > 0)
                {
                    completedText += $", {plan.Missing.Count} reference{(plan.Missing.Count == 1 ? " was" : "s were")} not found";
                }

                Log.Info(nameof(CharacterAssetsExporter), completedText);
                progress.Report(completedText);
            }
            finally
            {
#pragma warning disable RS0030
                Console.SetOut(originalOut);
                Console.SetError(originalError);
#pragma warning restore RS0030
            }
        }

        internal static int ExportModels(List<string> models, string vpkPath, string outputRoot, GameFileLoader fileLoader,
            IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (models.Count == 0)
            {
                return 0;
            }

            progress.Report($"Exporting {models.Count} models with the custom VMDL extractor...");

            var targets = new List<(string RelativePath, Resource Resource)>(models.Count);
            var failed = 0;

            try
            {
                foreach (var model in models)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var resource = fileLoader.LoadFile(model);

                    if (resource == null)
                    {
                        failed++;
                        progress.Report($"  FAILED {model}: could not be read");
                        continue;
                    }

                    targets.Add((model, resource));
                }

                var result = CustomModelExporter.ExtractModels(targets, outputRoot, fileLoader, new CustomModelExportOptions
                {
                    DonorVpkPath = vpkPath,
                });

                foreach (var failure in result.Failures)
                {
                    progress.Report($"  FAILED {failure.File}: {failure.Error}");
                    Log.Error(nameof(CharacterAssetsExporter), $"{failure.File}: {failure.Error}");
                }

                progress.Report($"  {result.Succeeded} models exported");

                return failed + result.Failures.Count;
            }
            finally
            {
                foreach (var (_, resource) in targets)
                {
                    resource.Dispose();
                }
            }
        }

        private static int ApplyReplacements(CharacterExportPlan plan, string outputRoot, IFileLoader fileLoader, IProgress<string> progress)
        {
            if (plan.ModelReplacements.Count == 0 && plan.ParticleReplacements.Count == 0 && plan.SkippedSharedParticles.Count == 0 && plan.UnplacedModels.Count == 0
                && plan.HiddenModels.Count == 0)
            {
                return 0;
            }

            progress.Report("Replacing the hero's default assets...");

            var failed = 0;
            var renamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var replacement in plan.ModelReplacements)
            {
                try
                {
                    var details = new List<string>();

                    if (replacement.Rename && !CharacterLoadout.IsSamePath(replacement.Source, replacement.Target))
                    {
                        details.Add("renamed");
                    }

                    var vmdl = replacement.Rename
                        ? ReadRenamedModel(outputRoot, replacement.Source, replacement.Skin, replacement.BodyGroups, progress, details)
                        : ReadModel(outputRoot, replacement.Source, replacement.Skin, replacement.BodyGroups, plan.StyleMaterialRemaps.GetValueOrDefault(replacement.Source), progress, details);

                    vmdl = InlineOwnInclude(vmdl, replacement, outputRoot, progress, details);

                    if (replacement.ActivityModifiers.Count > 0)
                    {
                        try
                        {
                            vmdl = ModelDocEditor.ApplyActivityModifiers(vmdl, replacement.ActivityModifiers, details);
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: activity modifiers were not applied: {e.Message}");
                        }
                    }

                    foreach (var merged in replacement.Merged)
                    {
                        try
                        {
                            var mergedVmdl = merged.PickedChoicesOnly
                                ? ReadModel(outputRoot, merged.Model, merged.Skin, merged.BodyGroups, materialRemaps: null, progress, details: null, keepArcanaDefault: false)
                                : ReadModel(outputRoot, merged.Model, merged.Skin, merged.BodyGroups, plan.StyleMaterialRemaps.GetValueOrDefault(merged.Model), progress, details: null);

                            var prefix = Path.GetFileNameWithoutExtension(merged.Model);

                            vmdl = ModelDocEditor.MergeModel(vmdl, mergedVmdl, prefix);
                            details.Add($"with the meshes of {merged.Model}");

                            if (merged.AnimatedBones.Count > 0)
                            {
                                try
                                {
                                    vmdl = ModelDocEditor.AddLayeredAnimations(vmdl, mergedVmdl, prefix, merged.AnimatedBones, merged.GestureModifiers, details);
                                }
                                catch (Exception e)
                                {
                                    progress.Report($"  ! {replacement.Target}: the animations of {merged.Model} were not added: {e.Message}");
                                }
                            }
                            else
                            {
                                try
                                {
                                    vmdl = ModelDocEditor.AddClothEffectEvents(vmdl, mergedVmdl, details);
                                }
                                catch (Exception e)
                                {
                                    progress.Report($"  ! {replacement.Target}: the cloth effect events of {merged.Model} were not added: {e.Message}");
                                }
                            }
                        }
                        catch (Exception e)
                        {
                            failed++;
                            progress.Report($"  FAILED to add {merged.Model} to {replacement.Target}: {e.Message}");
                            Log.Error(nameof(CharacterAssetsExporter), $"Failed to add '{merged.Model}' to '{replacement.Target}': {e}");
                        }
                    }

                    if (plan.RemovedModelParticles.Count > 0)
                    {
                        try
                        {
                            vmdl = ModelDocEditor.RemoveParticles(vmdl, plan.RemovedModelParticles, details);
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: particles were not taken out: {e.Message}");
                        }
                    }

                    if (replacement.Particles.Count > 0)
                    {
                        try
                        {
                            var particles = replacement.Particles.Select(particle => ModelDocEditor.ResolveParticle(fileLoader, particle)).ToList();

                            vmdl = ModelDocEditor.AddParticles(vmdl, particles);

                            foreach (var particle in particles)
                            {
                                details.Add($"creates {particle.Name}{(particle.Config.Length > 0 ? $" with its {particle.Config} config" : string.Empty)}");
                            }
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: particles were not added: {e.Message}");
                        }
                    }

                    foreach (var chain in CharacterAnimations.GetChains(replacement.Source))
                    {
                        try
                        {
                            vmdl = AddChainedAnimation(fileLoader, outputRoot, vmdl, replacement.Source, chain);
                            details.Add($"{chain.Name} plays {string.Join(" then ", chain.Parts)}");
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: {chain.Name} was not added: {e.Message}");
                        }
                    }

                    // Also for the model itself, layered animations add sequences the compiler numbers in among its own
                    if (GetSequences(fileLoader, replacement.Target) is { Count: > 0 } original)
                    {
                        try
                        {
                            vmdl = ModelDocEditor.AddConstantLayer(vmdl, original, GetFrameCounts(fileLoader, replacement.Source), details);
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: the constant layer was not added: {e.Message}");
                        }

                        try
                        {
                            vmdl = ModelDocEditor.MatchSequenceOrder(vmdl, original, replacement.ActivityModifiers, replacement.RangedAttack,
                                CharacterAnimations.GetPickedSequences(replacement.Source), details);
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: sequences were not numbered like the original's: {e.Message}");
                        }
                    }

                    if (replacement.Watermark)
                    {
                        try
                        {
                            var loopLengths = GetLoopLengths(fileLoader, replacement.Source);
                            var lifetimes = new SortedSet<int>();

                            // Sequences whose loop length is unknown are left out, a particle that outlives the loop would pile up
                            vmdl = ModelDocEditor.AddLoadoutParticle(vmdl, (sequence, looping) =>
                            {
                                if (!looping)
                                {
                                    return ExportWatermark.Particle;
                                }

                                if (!loopLengths.TryGetValue(sequence, out var milliseconds))
                                {
                                    return null;
                                }

                                lifetimes.Add(milliseconds);
                                return ExportWatermark.GetLoopParticle(milliseconds);
                            }, ExportWatermark.Config, details);

                            ExportWatermark.Write(outputRoot, lifetimes);
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: the watermark was not added: {e.Message}");
                        }
                    }

                    if (replacement.Scale != 1f)
                    {
                        try
                        {
                            vmdl = ModelDocEditor.SetScale(vmdl, replacement.Scale);
                            details.Add(string.Create(CultureInfo.InvariantCulture, $"scaled by {replacement.Scale:0.###}"));
                        }
                        catch (Exception e)
                        {
                            progress.Report($"  ! {replacement.Target}: the model was not scaled: {e.Message}");
                        }
                    }

                    var targetPath = GetOutputPath(outputRoot, Path.ChangeExtension(replacement.Target, "vmdl"));
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.WriteAllText(targetPath, vmdl);

                    if (replacement.Rename && !CharacterLoadout.IsSamePath(replacement.Source, replacement.Target))
                    {
                        renamed.Add(replacement.Source);
                    }

                    progress.Report($"  {replacement.Target} <- {replacement.Source}{(details.Count > 0 ? $" ({string.Join(", ", details)})" : string.Empty)}");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {replacement.Target} <- {replacement.Source}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to replace '{replacement.Target}': {e}");
                }
            }

            foreach (var hidden in plan.HiddenModels)
            {
                try
                {
                    var targetPath = GetOutputPath(outputRoot, hidden);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.WriteAllText(targetPath, ModelDocEditor.EmptyModel);

                    progress.Report($"  {hidden} <- empty model, nothing is worn in its place");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED to hide {hidden}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to hide '{hidden}': {e}");
                }
            }

            // Only once every replacement is written, another one may have been made from the same model
            var written = plan.ModelReplacements.Select(static replacement => replacement.Target).Concat(plan.HiddenModels);

            foreach (var source in renamed.Except(written, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(GetExportedPath(outputRoot, source, "vmdl"));
                    progress.Report($"  - removed {source}, it was renamed");
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {source} was not removed after being renamed: {e.Message}");
                }
            }

            foreach (var replacement in plan.ParticleReplacements)
            {
                try
                {
                    var targetPath = GetOutputPath(outputRoot, replacement.Target);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.Copy(GetExportedPath(outputRoot, replacement.Source, "vpcf"), targetPath, overwrite: true);

                    progress.Report($"  {replacement.Target} <- {replacement.Source}");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {replacement.Target} <- {replacement.Source}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to replace '{replacement.Target}': {e}");
                }
            }

            foreach (var unplaced in plan.UnplacedModels)
            {
                progress.Report($"  - {unplaced} is not worn by the hero and has no default model to write it over, it was exported as is");
            }

            foreach (var skipped in plan.SkippedSharedParticles)
            {
                progress.Report($"  - left {skipped.Target} alone, every hero uses it (it would become {skipped.Source})");
            }

            return failed;
        }

        /// <summary>
        /// Models that borrow the animations of the one they are written over, e.g. Tiny's bodies that include his model
        /// of the same Grow level, would include themselves and stand in their bind pose, so they get those animations
        /// as their own. The model written over is still the game's own here, its include was exported with the item.
        /// </summary>
        private static string InlineOwnInclude(string vmdl, ModelReplacement replacement, string outputRoot, IProgress<string> progress, List<string> details)
        {
            var targetPath = GetOutputPath(outputRoot, Path.ChangeExtension(replacement.Target, "vmdl"));

            if (CharacterLoadout.IsSamePath(replacement.Source, replacement.Target) || !File.Exists(targetPath))
            {
                return vmdl;
            }

            try
            {
                var inlined = ModelDocEditor.InlineAnimIncludeModel(vmdl, File.ReadAllText(targetPath), replacement.Target);

                if (!ReferenceEquals(inlined, vmdl))
                {
                    details.Add($"with the animations of {replacement.Target} it includes");
                }

                return inlined;
            }
            catch (Exception e)
            {
                progress.Report($"  ! {replacement.Target}: the animations it includes from itself were not added: {e.Message}");
                return vmdl;
            }
        }

        /// <summary>
        /// Writes the file of a chain of a model's animations, and adds the animation that plays it to the model's text.
        /// </summary>
        private static string AddChainedAnimation(IFileLoader fileLoader, string outputRoot, string vmdl, string model, AnimationChain chain)
        {
            using var resource = fileLoader.LoadFileCompiled(CharacterLoadout.NormalizePath(model));

            if (resource?.DataBlock is not Model modelData)
            {
                throw new InvalidDataException("The model could not be loaded");
            }

            var animations = modelData.GetAllAnimations(fileLoader).ToList();
            var parts = chain.Parts
                .Select(name => animations.FirstOrDefault(animation => animation.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"The model has no animation called {name}"))
                .ToList();
            var chained = new ChainedAnimation(chain.Name, parts, modelData.Skeleton, modelData.FlexControllers);
            var (text, sourceFile) = ModelDocEditor.AddChainedAnimation(vmdl, chain.Name, [.. chain.Parts.Zip(chained.PartStartFrames)], chained.FrameCount - 1);

            var outputPath = GetOutputPath(outputRoot, sourceFile);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, ModelExtract.ToDmxAnim(modelData, chained));

            return text;
        }

        /// <summary>
        /// The number of frames of each of a model's sequences, by name.
        /// </summary>
        private static Dictionary<string, int> GetFrameCounts(IFileLoader fileLoader, string model)
        {
            using var resource = fileLoader.LoadFileCompiled(CharacterLoadout.NormalizePath(model));
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (resource?.DataBlock is not Model modelData)
            {
                return counts;
            }

            foreach (var animation in modelData.GetAllAnimations(fileLoader))
            {
                counts.TryAdd(animation.Name, animation.FrameCount);
            }

            return counts;
        }

        /// <summary>
        /// How long one loop of each of a model's animations plays, in milliseconds, by name.
        /// </summary>
        private static Dictionary<string, int> GetLoopLengths(IFileLoader fileLoader, string model)
        {
            using var resource = fileLoader.LoadFileCompiled(CharacterLoadout.NormalizePath(model));
            var lengths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (resource?.DataBlock is not Model modelData)
            {
                return lengths;
            }

            foreach (var animation in modelData.GetAllAnimations(fileLoader))
            {
                // The last frame is the first one again, which a loop does not hold
                if (animation.Fps > 0 && animation.FrameCount > 1)
                {
                    lengths.TryAdd(animation.Name, (int)MathF.Round((animation.FrameCount - 1) / animation.Fps * 1000f));
                }
            }

            return lengths;
        }

        /// <summary>
        /// A compiled model's sequences in the order they are numbered by, with the activity and modifiers of each.
        /// </summary>
        public static List<OriginalSequence> GetSequences(IFileLoader fileLoader, string model)
        {
            using var resource = fileLoader.LoadFileCompiled(CharacterLoadout.NormalizePath(model));

            if (resource?.GetBlockByType(BlockType.ASEQ) is not KeyValuesOrNTRO { Data: { } sequenceData })
            {
                return [];
            }

            var descriptions = new Dictionary<string, OriginalSequence>(StringComparer.Ordinal);
            var poseParameters = (sequenceData.GetArray("m_localPoseParamArray") ?? []).Select(static pose => pose.GetStringProperty("m_sName")).ToList();

            foreach (var sequence in sequenceData.GetArray("m_localS1SeqDescArray") ?? [])
            {
                var name = sequence.GetStringProperty("m_sName");
                var activities = (sequence.GetArray("m_activityArray") ?? []).Select(static activity => activity.GetStringProperty("m_name")).ToList();
                var activity = activities.FirstOrDefault(static activity => activity.StartsWith("ACT_", StringComparison.Ordinal));
                var modifiers = activities.Where(static activity => activity.Length > 0 && !activity.StartsWith("ACT_", StringComparison.Ordinal)).ToList();
                var flags = sequence.GetSubCollection("m_flags");
                var looping = flags?.GetBooleanProperty("m_bLooping") ?? false;
                var delta = flags?.GetBooleanProperty("m_bLegacyDelta") ?? false;
                var multi = flags?.GetBooleanProperty("m_bMulti") ?? false;
                var poses = (sequence.GetSubCollection("m_fetch")?.GetIntegerArray("m_nLocalPose") ?? [])
                    .Where(index => index >= 0 && index < poseParameters.Count)
                    .Select(index => poseParameters[(int)index])
                    .ToList();

                descriptions.TryAdd(name, new OriginalSequence(name, activity, modifiers, looping, delta, multi) { PoseParameters = poses });
            }

            return [.. (sequenceData.GetArray<string>("m_localSequenceNameArray") ?? [])
                .Select(name => descriptions.GetValueOrDefault(name) ?? new OriginalSequence(name, null, [], false))];
        }

        /// <summary>
        /// Writes the game versions of the particles that reference particles written over, pointed at copies of those,
        /// see <see cref="CharacterExportPlan.ParticleRedirects"/>. Runs before the replacements, which copy the swapped
        /// in particles as they are written here.
        /// </summary>
        private static int ApplyParticleRedirects(List<ParticleRedirect> redirects, string outputRoot, GameFileLoader fileLoader, IProgress<string> progress)
        {
            if (redirects.Count == 0)
            {
                return 0;
            }

            progress.Report("Keeping the parts of swapped in particles on the particles they replace...");

            var failed = 0;

            foreach (var redirect in redirects)
            {
                try
                {
                    using var resource = fileLoader.LoadFile(redirect.Particle + GameFileLoader.CompiledFileSuffix) ?? throw new FileNotFoundException("Could not be read");
                    using var contentFile = FileExtract.Extract(resource, fileLoader);

                    var text = ParticleFixes.Apply(redirect.Particle, Encoding.UTF8.GetString(contentFile.Data ?? throw new InvalidDataException("Could not be decompiled")));

                    foreach (var (target, copy) in redirect.Redirects)
                    {
                        text = text.Replace($"\"{target}\"", $"\"{copy}\"", StringComparison.OrdinalIgnoreCase);
                    }

                    var outputPath = GetOutputPath(outputRoot, redirect.Output);
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                    File.WriteAllText(outputPath, text);

                    var details = redirect.Redirects.Select(static pair => $"plays {pair.Value} instead of {pair.Key}");

                    progress.Report(redirect.Output == redirect.Particle
                        ? $"  {redirect.Output} ({string.Join(", ", details)})"
                        : $"  {redirect.Output} <- the game's {redirect.Particle}{(redirect.Redirects.Count > 0 ? $" ({string.Join(", ", details)})" : string.Empty)}");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {redirect.Output} <- {redirect.Particle}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to write '{redirect.Output}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Writes the control points the equipped items set into the exported particles, see
        /// <see cref="CharacterExportPlan.ParticleControlPoints"/>. Runs before the replacements, which copy the particles
        /// with them.
        /// </summary>
        private static int ApplyControlPoints(Dictionary<string, Dictionary<int, Vector3>> particles, string outputRoot, IProgress<string> progress)
        {
            if (particles.Count == 0)
            {
                return 0;
            }

            progress.Report("Setting the control points items set on their particles...");

            var failed = 0;

            foreach (var (particle, controlPoints) in particles)
            {
                try
                {
                    var path = GetExportedPath(outputRoot, particle, "vpcf");
                    File.WriteAllText(path, ModelDocEditor.SetControlPoints(File.ReadAllText(path), controlPoints));

                    var values = controlPoints.OrderBy(static controlPoint => controlPoint.Key)
                        .Select(static controlPoint => string.Create(CultureInfo.InvariantCulture,
                            $"CP{controlPoint.Key} = {controlPoint.Value.X} {controlPoint.Value.Y} {controlPoint.Value.Z}"));

                    progress.Report($"  {particle} ({string.Join(", ", values)})");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {particle}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to set the control points of '{particle}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Writes the sound event files over their decompiled sources with the chosen sounds and voice lines written over
        /// the hero's own.
        /// </summary>
        private static int ApplySoundReplacements(List<SoundEventEdit> edits, string outputRoot, GameFileLoader fileLoader, IProgress<string> progress)
        {
            if (edits.Count == 0)
            {
                return 0;
            }

            progress.Report("Replacing the hero's sounds...");

            var failed = 0;

            foreach (var edit in edits)
            {
                try
                {
                    using var resource = fileLoader.LoadFile(edit.File + GameFileLoader.CompiledFileSuffix) ?? throw new FileNotFoundException("Could not be read");

                    var targetPath = GetOutputPath(outputRoot, edit.File);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.WriteAllText(targetPath, edit.Apply(resource));

                    progress.Report($"  {edit.File}:");

                    foreach (var detail in edit.Details)
                    {
                        progress.Report($"    {detail}");
                    }
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {edit.File}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to replace sounds in '{edit.File}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Reads an exported model, with the skin and body group choices the loadout shows it with made its defaults.
        /// </summary>
        /// <param name="keepArcanaDefault">
        /// Whether the arcana body group may keep its first choice, see <see cref="ModelDocEditor.SelectBodyGroupChoices"/>.
        /// It only does with style materials to give it, otherwise it would show the default style: the picked choice is
        /// left alone with its own materials, like the game shows it.
        /// </param>
        private static string ReadModel(string outputRoot, string model, int skin, Dictionary<string, int> bodyGroups,
            IReadOnlyDictionary<string, string>? materialRemaps, IProgress<string> progress, List<string>? details, bool keepArcanaDefault = true)
        {
            var vmdl = File.ReadAllText(GetExportedPath(outputRoot, model, "vmdl"));

            if (skin != 0)
            {
                try
                {
                    vmdl = ModelDocEditor.MakeMaterialGroupDefault(vmdl, skin);
                    details?.Add($"skin {skin} as default");
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {model}: skin {skin} was not made the default: {e.Message}");
                }
            }

            if (bodyGroups.Count > 0)
            {
                try
                {
                    vmdl = ModelDocEditor.SelectBodyGroupChoices(vmdl, bodyGroups, details, keepArcanaDefault && materialRemaps is { Count: > 0 });
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {model}: body groups were not picked: {e.Message}");
                }
            }

            if (materialRemaps is { Count: > 0 })
            {
                try
                {
                    vmdl = ModelDocEditor.AddDefaultMaterialRemaps(vmdl, materialRemaps);
                    details?.Add($"shown with the style's materials ({string.Join(", ", materialRemaps.Values.Select(Path.GetFileNameWithoutExtension))})");
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {model}: the style's materials were not applied: {e.Message}");
                }
            }

            return vmdl;
        }

        /// <summary>
        /// Reads an exported model to be renamed over another, with the skin the loadout shows it with made its default
        /// and only the body group choices the loadout picks enabled, see <see cref="CharacterExportOptions.RenameModels"/>.
        /// </summary>
        private static string ReadRenamedModel(string outputRoot, string model, int skin, Dictionary<string, int> bodyGroups,
            IProgress<string> progress, List<string> details)
        {
            var vmdl = File.ReadAllText(GetExportedPath(outputRoot, model, "vmdl"));

            if (skin != 0)
            {
                try
                {
                    vmdl = ModelDocEditor.MakeMaterialGroupDefault(vmdl, skin);
                    details.Add($"skin {skin} as default");
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {model}: skin {skin} was not made the default: {e.Message}");
                }
            }

            if (bodyGroups.Count > 0)
            {
                try
                {
                    vmdl = ModelDocEditor.DisableBodyGroupChoices(vmdl, bodyGroups, details);
                }
                catch (Exception e)
                {
                    progress.Report($"  ! {model}: body group choices were not disabled: {e.Message}");
                }
            }

            return vmdl;
        }

        private static string GetExportedPath(string outputRoot, string sourcePath, string extension)
        {
            var path = GetOutputPath(outputRoot, Path.ChangeExtension(sourcePath, extension));

            return File.Exists(path) ? path : throw new FileNotFoundException($"\"{Path.ChangeExtension(sourcePath, extension)}\" was not exported");
        }

        /// <summary>
        /// Decompiles the materials with their textures, so the addon compiles its own copies rather than using the
        /// game's, which some item materials render semi-transparent with.
        /// </summary>
        /// 
        internal static int ExportResources(List<string> resources, string outputRoot, GameFileLoader fileLoader,
            IProgress<string> progress, HashSet<string> writtenFiles, CancellationToken cancellationToken)
        {
            if (resources.Count == 0)
            {
                return 0;
            }

            progress.Report($"Decompiling {resources.Count} particles, sound events and sounds...");

            var failed = 0;

            foreach (var path in resources)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    using var resource = fileLoader.LoadFile(path) ?? throw new FileNotFoundException("Could not be read");

                    ExportResource(resource, StripCompiledSuffix(path), outputRoot, fileLoader, progress, writtenFiles);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {path}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to export '{path}': {e}");
                }
            }

            return failed;
        }

        private static void ExportResource(Resource resource, string sourcePath, string outputRoot, IFileLoader fileLoader,
            IProgress<string> progress, HashSet<string> writtenFiles)
        {
            using var contentFile = FileExtract.Extract(resource, fileLoader);

            var mainPath = Path.ChangeExtension(sourcePath, FileExtract.GetExtension(resource));

            if (contentFile.Data != null)
            {
                WriteFile(outputRoot, mainPath, contentFile.Data, progress, writtenFiles);
            }

            WriteSubFiles(outputRoot, GetFolder(sourcePath), contentFile, progress, writtenFiles);

            foreach (var additionalFile in contentFile.AdditionalFiles)
            {
                var additionalPath = additionalFile.FileName.Replace('\\', '/');

                if (additionalFile.Data != null)
                {
                    WriteFile(outputRoot, additionalPath, additionalFile.Data, progress, writtenFiles);
                }

                WriteSubFiles(outputRoot, GetFolder(additionalPath), additionalFile, progress, writtenFiles);
            }
        }

        private static void WriteSubFiles(string outputRoot, string folder, ContentFile contentFile, IProgress<string> progress, HashSet<string> writtenFiles)
        {
            foreach (var subFile in contentFile.SubFiles)
            {
                var subFilePath = folder.Length == 0 ? subFile.FileName : $"{folder}/{subFile.FileName}";

                if (subFile.Extract == null || writtenFiles.Contains(GetOutputPath(outputRoot, subFilePath)))
                {
                    continue;
                }

                var data = subFile.Extract();

                if (data.Length > 0)
                {
                    WriteFile(outputRoot, subFilePath, data, progress, writtenFiles);
                }
            }
        }

        internal static int ExportRawFiles(List<string> files, string outputRoot, GameFileLoader fileLoader,
            IProgress<string> progress, HashSet<string> writtenFiles, CancellationToken cancellationToken)
        {
            var failed = 0;

            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    WriteFile(outputRoot, path, ReadRaw(fileLoader, path), progress, writtenFiles);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {path}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to export '{path}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Copies the compiled icons into the game folder under the names of the ones they replace. The game only reads
        /// panorama images compiled, and these already are.
        /// </summary>
        private static int ExportIcons(List<IconReplacement> icons, string? gameRoot, GameFileLoader fileLoader,
            IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (icons.Count == 0)
            {
                return 0;
            }

            if (gameRoot == null)
            {
                progress.Report($"  ! {icons.Count} icon{(icons.Count == 1 ? " was" : "s were")} not replaced, no game folder was chosen");
                return 0;
            }

            progress.Report($"Replacing {icons.Count} icons in \"{gameRoot}\"...");

            var failed = 0;

            foreach (var icon in icons)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var outputPath = GetOutputPath(gameRoot, icon.Target);
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                    File.WriteAllBytes(outputPath, ReadRaw(fileLoader, icon.Source));

                    progress.Report($"  {icon.Target} <- {icon.Source}");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {icon.Target} <- {icon.Source}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to replace '{icon.Target}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Writes a copy of the game's sprite sheet definitions into the game folder, with the replaced sprites cut out
        /// where their replacements are.
        /// </summary>
        private static int ExportSprites(List<SpriteReplacement> sprites, string? gameRoot, Package package, IProgress<string> progress)
        {
            if (sprites.Count == 0)
            {
                return 0;
            }

            return EditGameText(CharacterIcons.SpriteSheetFile, gameRoot, package, progress, (original, current) =>
            {
                var (text, missing) = CharacterIcons.ReplaceSprites(original, current, sprites);

                foreach (var sprite in sprites)
                {
                    progress.Report(missing.Contains(sprite)
                        ? $"  FAILED {sprite.Target} <- {sprite.Source}: not in {CharacterIcons.SpriteSheetFile}"
                        : sprite.Source == sprite.Target ? $"  {sprite.Target} restored" : $"  {sprite.Target} <- {sprite.Source}");
                }

                return (text, missing.Count);
            });
        }

        /// <summary>
        /// The file the game takes each model's HUD portrait camera and lights from, by model path.
        /// </summary>
        public const string PortraitsFile = "scripts/npc/portraits.txt";

        /// <summary>
        /// Writes a copy of the portrait settings into the game folder, with each replaced model's settings taken from the
        /// model written over it, see <see cref="CharacterExportOptions.Portraits"/>. Models without settings of their own
        /// keep the replaced model's.
        /// </summary>
        private static int ExportPortraits(List<(string Source, string Target)> replacements, string? gameRoot, Package package, IProgress<string> progress)
        {
            if (gameRoot == null || replacements.Count == 0
                || package.FindEntry(PortraitsFile) is not { } entry)
            {
                return 0;
            }

            package.ReadEntry(entry, out var originalBytes);
            var withSettings = replacements.Where(replacement => FindPortrait(Encoding.UTF8.GetString(originalBytes), replacement.Source) != null).ToList();

            if (withSettings.Count == 0)
            {
                return 0;
            }

            return EditGameText(PortraitsFile, gameRoot, package, progress, (original, current) =>
            {
                foreach (var (source, target) in withSettings)
                {
                    var (start, end) = FindPortrait(original, source)!.Value;

                    // The source's block under the target's name
                    var block = string.Concat($"\t\"{target}\"", original.AsSpan(GetLineEnd(original, start), end - GetLineEnd(original, start)));

                    if (FindPortrait(current, target) is { } existing)
                    {
                        current = string.Concat(current.AsSpan(0, existing.Start), block, current.AsSpan(existing.End));
                    }
                    else
                    {
                        var close = current.LastIndexOf('}', StringComparison.Ordinal);
                        current = current.Insert(close, block + "\n");
                    }

                    progress.Report($"  portrait of {target} <- {source}");
                }

                return (current, 0);
            });
        }

        /// <summary>
        /// Where a model's top level block in the portrait settings starts, at its name, and ends, after its closing brace.
        /// </summary>
        private static (int Start, int End)? FindPortrait(string text, string model)
        {
            var name = Regex.Match(text, $@"^\t""{Regex.Escape(model)}""[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (!name.Success)
            {
                return null;
            }

            var open = text.IndexOf('{', name.Index + name.Length, StringComparison.Ordinal);

            if (open < 0)
            {
                return null;
            }

            var depth = 0;
            var inString = false;

            for (var i = open; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case '"':
                        inString = !inString;
                        break;
                    case '{' when !inString:
                        depth++;
                        break;
                    case '}' when !inString:
                        if (--depth == 0)
                        {
                            return (name.Index, i + 1);
                        }

                        break;
                }
            }

            return null;
        }

        /// <summary>
        /// Where the line a text index is on ends, before its line break.
        /// </summary>
        private static int GetLineEnd(string text, int index)
        {
            var end = text.IndexOf('\n', index, StringComparison.Ordinal);
            return end < 0 ? text.Length : end;
        }

        private static int ExportDefaultItems(List<DefaultItemSwap> swaps, string? gameRoot, Package package, IProgress<string> progress)
        {
            if (swaps.Count == 0)
            {
                return 0;
            }

            return EditGameText(ItemsGameCatalog.ItemsGamePath, gameRoot, package, progress, (original, current) =>
            {
                var (text, missing) = ItemsGameEditor.ReplaceDefaultItems(original, current, swaps);

                foreach (var swap in swaps)
                {
                    progress.Report(missing.Contains(swap)
                        ? $"  FAILED {swap.Description}: its definition was not found"
                        : $"  {swap.Description}");
                }

                return (text, missing.Count);
            });
        }

        /// <summary>
        /// Rewrites one of the game's text files into the game folder. A copy an earlier export wrote there is rewritten
        /// rather than started over from the game's own, so exports of other heroes into the same folder are kept.
        /// </summary>
        /// <param name="edit">Rewrites the current text, given the game's own text to take things from, and counts what failed.</param>
        private static int EditGameText(string path, string? gameRoot, Package package, IProgress<string> progress,
            Func<string, string, (string Text, int Failed)> edit)
        {
            if (gameRoot == null)
            {
                progress.Report($"  ! {path} was not written, no game folder was chosen");
                return 0;
            }

            try
            {
                // Read from the package rather than the search paths, where a mod's copy could stand in for the game's
                var entry = package.FindEntry(path) ?? throw new FileNotFoundException($"\"{path}\" was not found in the package");
                package.ReadEntry(entry, out var originalBytes);
                var original = Encoding.UTF8.GetString(originalBytes);

                var outputPath = GetOutputPath(gameRoot, path);
                var hasCopy = File.Exists(outputPath);
                var current = hasCopy ? File.ReadAllText(outputPath) : original;

                progress.Report(hasCopy ? $"Updating the copy of {path} in \"{gameRoot}\"..." : $"Writing a copy of {path} to \"{gameRoot}\"...");

                var (text, failed) = edit(original, current);

                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                File.WriteAllText(outputPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                return failed;
            }
            catch (Exception e)
            {
                progress.Report($"  FAILED {path}: {e.Message}");
                Log.Error(nameof(CharacterAssetsExporter), $"Failed to write '{path}': {e}");

                return 1;
            }
        }

        private static byte[] ReadRaw(GameFileLoader fileLoader, string path)
        {
            using var stream = fileLoader.GetFileStream(path) ?? throw new FileNotFoundException("Could not be read");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);

            return buffer.ToArray();
        }
        /// <summary>
        /// Decompiles the materials with their textures, so the addon compiles its own copies rather than using the
        /// game's, which some item materials render semi-transparent with.
        /// </summary>
        private static int ExportMaterials(CharacterExportPlan plan, string outputRoot, GameFileLoader fileLoader,
            CharacterLoadout loadout, CharacterExportOptions options,
            IProgress<string> progress, HashSet<string> writtenFiles, CancellationToken cancellationToken)
        {
            var materials = plan.Materials;
            var copies = plan.MaterialCopies;
            var frozenParams = plan.FrozenMaterialParams;

            if (materials.Count == 0)
            {
                return 0;
            }

            progress.Report($"Exporting {materials.Count} materials with the custom VMAT exporter...");

            // Сопоставляем каждый экспортируемый материал с цветом
            var materialRecolors = CollectRecolorMaterials(loadout, options, materials, progress);

            var failed = 0;

            foreach (var material in materials)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    using var resource = fileLoader.LoadFile(material) ?? throw new FileNotFoundException("Could not be read");

                    var cleanMatRelative = StripCompiledSuffix(material);
                    var copy = copies.GetValueOrDefault(CharacterLoadout.NormalizePath(cleanMatRelative));
                    var vmatPath = GetOutputPath(outputRoot, Path.ChangeExtension(copy ?? cleanMatRelative, "vmat"));
                    progress.Report(copy == null ? $"  {material}" : $"  {material} -> {copy}");

                    var normalizedMat = CharacterLoadout.NormalizePath(Path.ChangeExtension(cleanMatRelative, "vmat"));
                    var recolor = materialRecolors.GetValueOrDefault(normalizedMat);

                    // Copies only change settings, so they use the game's textures rather than shipping their own,
                    // unless their color texture is recolored
                    if ((copy != null || plan.GameTextureMaterials.Contains(material)) && recolor == null)
                    {
                        WriteMaterialOnGameTextures(resource, vmatPath, fileLoader);
                    }
                    else
                    {
                        // Экспортируем стандартный VMAT и его текстуры на диск
                        CustomVmatExporter.ExportMaterial(resource, vmatPath, outputRoot, fileLoader, progress, writtenFiles, cancellationToken);
                    }

                    if (copy != null && options.AlphaTestMaterials)
                    {
                        SetAlphaTest(vmatPath);
                    }

                    if (frozenParams.TryGetValue(CharacterLoadout.NormalizePath(cleanMatRelative), out var frozen))
                    {
                        RemoveDynamicParams(vmatPath, frozen);
                    }

                    if (plan.GemColor is { } gemColor && plan.GemColorMaterials.Contains(CharacterLoadout.NormalizePath(cleanMatRelative)))
                    {
                        File.WriteAllText(vmatPath, CharacterGemColor.BakeIntoMaterial(File.ReadAllText(vmatPath), gemColor));
                    }

                    // Применяем перекраску
                    if (recolor != null)
                    {
                        ApplyRecolorToExportedVmat(vmatPath, outputRoot, recolor, progress, writtenFiles);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {material}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to export '{material}': {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Связывает каждый экспортируемый VMAT с нужным цветом без единого пропуска.
        /// </summary>
        private static Dictionary<string, ItemRecolorOption> CollectRecolorMaterials(
            CharacterLoadout loadout, CharacterExportOptions options, List<string> exportedMaterials, IProgress<string> progress)
        {
            var recolors = new Dictionary<string, ItemRecolorOption>(StringComparer.OrdinalIgnoreCase);

            if (options.RecolorOptions.Count == 0)
            {
                return recolors;
            }

            // Основной цвет (для тела и как fallback для всего, что не распозналось отдельно)
            ItemRecolorOption? primaryRecolor = null;
            string[] bodyPriorities = ["body", "armor", "shoulder", "chest", "head", "weapon"];
            foreach (var slot in bodyPriorities)
            {
                if (options.RecolorOptions.TryGetValue(slot, out var r) && r.Enabled)
                {
                    primaryRecolor = r;
                    break;
                }
            }
            primaryRecolor ??= options.RecolorOptions.Values.FirstOrDefault(r => r.Enabled);

            foreach (var material in exportedMaterials)
            {
                var cleanMat = CharacterLoadout.NormalizePath(Path.ChangeExtension(StripCompiledSuffix(material), "vmat"));
                var fileName = Path.GetFileNameWithoutExtension(cleanMat);

                ItemRecolorOption? matchedRecolor = null;
                string matchReason = "";

                // 1. Прямой поиск: имя слота есть в названии VMAT (head, belt и т.д.)
                foreach (var (slotName, recolor) in options.RecolorOptions)
                {
                    if (!recolor.Enabled) continue;

                    if (fileName.Contains(slotName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedRecolor = recolor;
                        matchReason = $"slot '{slotName}'";
                        break;
                    }
                }

                // 2. Поиск по словам из названий надетых предметов
                // Например: "Witch Doctor's Bag" -> слово 'bag' находит witchdoctor_bag_color
                // "Death Ward" -> слово 'ward' находит witchdoctor_ward
                if (matchedRecolor == null)
                {
                    foreach (var item in loadout.Items)
                    {
                        var slotName = item.Item.Slot ?? "";
                        if (!options.RecolorOptions.TryGetValue(slotName, out var recolor) || !recolor.Enabled)
                        {
                            continue;
                        }

                        var words = item.Item.Name.Split([' ', '\'', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
                        foreach (var word in words)
                        {
                            if (word.Length >= 3 && fileName.Contains(word, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedRecolor = recolor;
                                matchReason = $"item '{item.Item.Name}' (Slot: {slotName})";
                                break;
                            }
                        }

                        if (matchedRecolor != null) break;
                    }
                }

                // 3. Материал тела героя (любое вхождение body, base, torso)
                if (matchedRecolor == null && (fileName.Contains("body", StringComparison.OrdinalIgnoreCase)
                                           || fileName.Contains("base", StringComparison.OrdinalIgnoreCase)
                                           || fileName.Contains("torso", StringComparison.OrdinalIgnoreCase)))
                {
                    matchedRecolor = primaryRecolor;
                    matchReason = "hero body";
                }

                // 4. ЖЕЛЕЗНЫЙ FALLBACK: если ни одно условие выше не сработало, 
                // но пользователь перекрашивает персонажа — красим в основной цвет!
                if (matchedRecolor == null && primaryRecolor != null)
                {
                    matchedRecolor = primaryRecolor;
                    matchReason = "primary recolor fallback";
                }

                if (matchedRecolor != null)
                {
                    recolors[cleanMat] = matchedRecolor;
                    progress.Report($"  Mapped: {fileName} -> {matchReason}");
                }
            }

            return recolors;
        }

        /// <summary>
        /// Считывает текстовый VMDL файл с диска и вытаскивает из него все используемые пути к .vmat.
        /// </summary>
        private static List<string> ExtractVmatsFromVmdl(string vmdlDiskPath)
        {
            var list = new List<string>();
            if (!File.Exists(vmdlDiskPath))
            {
                return list;
            }

            var text = File.ReadAllText(vmdlDiskPath);
            var matches = Regex.Matches(text, @"""([^""]+\.vmat)""", RegexOptions.IgnoreCase);

            foreach (Match m in matches)
            {
                var path = CharacterLoadout.NormalizePath(m.Groups[1].Value);
                if (!list.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(path);
                }
            }

            return list;
        }

        /// <summary>
        /// Decompiles a material pointing straight at the game's compiled textures, which the compiler takes as they are,
        /// so nothing but the material itself is written.
        /// </summary>
        private static void WriteMaterialOnGameTextures(Resource resource, string vmatPath, IFileLoader fileLoader)
        {
            if (resource.DataBlock is not Material material)
            {
                throw new InvalidDataException("File is not a material");
            }

            var vmat = new MaterialExtract(resource, fileLoader).ToValveMaterial();
            vmat = CompiledTexturesRegex().Replace(vmat, string.Empty);
            vmat = TextureInputRegex().Replace(vmat, string.Empty);

            var textures = string.Concat(material.TextureParams.Select(static texture =>
                $"\t\"{texture.Key}\"\t\"{texture.Value}{GameFileLoader.CompiledFileSuffix}\"\n"));

            vmat = ShaderLineRegex().Replace(vmat, match => match.Value + textures, 1);

            Directory.CreateDirectory(Path.GetDirectoryName(vmatPath)!);
            File.WriteAllText(vmatPath, vmat);
        }

        /// <summary>
        /// Takes dynamic params out of an exported material, so they keep the value the material sets for them, see
        /// <see cref="CharacterExportPlan.FrozenMaterialParams"/>.
        /// </summary>
        private static void RemoveDynamicParams(string vmatPath, IEnumerable<string> names)
        {
            var vmat = File.ReadAllText(vmatPath);

            foreach (var name in names)
            {
                // Dynamic params are the only ones nested a level deeper than the material's own
                vmat = Regex.Replace(vmat, $@"^\t\t""{Regex.Escape(name)}""[ \t]+""[^\r\n]*\r?\n", string.Empty, RegexOptions.Multiline | RegexOptions.CultureInvariant);
            }

            File.WriteAllText(vmatPath, vmat);
        }

        /// <summary>
        /// Turns alpha testing on in an exported material, see <see cref="CharacterExportOptions.AlphaTestMaterials"/>.
        /// </summary>
        private static void SetAlphaTest(string vmatPath)
        {
            var vmat = File.ReadAllText(vmatPath);
            var feature = AlphaTestRegex().Match(vmat);

            vmat = feature.Success
                ? string.Concat(vmat.AsSpan(0, feature.Groups["value"].Index), "1", vmat.AsSpan(feature.Groups["value"].Index + feature.Groups["value"].Length))
                : ShaderLineRegex().Replace(vmat, match => $"{match.Value}{match.Groups["indent"].Value}\"F_ALPHA_TEST\"\t\"1\"\n", 1);

            File.WriteAllText(vmatPath, vmat);
        }

        /// <summary>
        /// Points every model the export wrote at the copies of the materials, see <see cref="CharacterExportPlan.MaterialCopies"/>.
        /// </summary>
        private static int ApplyMaterialCopies(CharacterExportPlan plan, string outputRoot, IProgress<string> progress)
        {
            if (plan.MaterialCopies.Count == 0)
            {
                return 0;
            }

            progress.Report("Pointing the models at the material copies...");

            var failed = 0;
            var models = plan.Models.Select(StripCompiledSuffix)
                .Concat(plan.ModelReplacements.Select(static replacement => replacement.Target))
                .Select(static model => Path.ChangeExtension(CharacterLoadout.NormalizePath(model), "vmdl"))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var model in models)
            {
                var path = GetOutputPath(outputRoot, model);

                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    File.WriteAllText(path, ModelDocEditor.RedirectMaterials(File.ReadAllText(path), plan.MaterialCopies));
                    progress.Report($"  {model}");
                }
                catch (Exception e)
                {
                    failed++;
                    progress.Report($"  FAILED {model}: {e.Message}");
                    Log.Error(nameof(CharacterAssetsExporter), $"Failed to point '{model}' at the material copies: {e}");
                }
            }

            return failed;
        }

        /// <summary>
        /// Перекрашивает текстуру цвета на 100% и обновляет VMAT на диске.
        /// </summary>
        private static void ApplyRecolorToExportedVmat(
            string vmatPath, string outputRoot, ItemRecolorOption recolor,
            IProgress<string> progress, HashSet<string> writtenFiles)
        {
            try
            {
                if (!File.Exists(vmatPath))
                {
                    return;
                }

                var vmatText = File.ReadAllText(vmatPath);
                var colorRelPath = VmatTextureRecolorer.FindColorTexturePath(vmatText);

                if (string.IsNullOrEmpty(colorRelPath))
                {
                    return;
                }

                var colorDiskPath = GetOutputPath(outputRoot, colorRelPath);
                if (!File.Exists(colorDiskPath))
                {
                    return;
                }

                var colorBytes = File.ReadAllBytes(colorDiskPath);

                // Перекрашиваем 100% площади текстуры
                var recoloredBytes = VmatTextureRecolorer.RecolorDiffuse(colorBytes, recolor.Color);

                var dir = Path.GetDirectoryName(colorRelPath)?.Replace('\\', '/') ?? "";
                var nameWithoutExt = Path.GetFileNameWithoutExtension(colorRelPath);
                var newTexRelPath = string.IsNullOrEmpty(dir) ? $"{nameWithoutExt}_recolor.png" : $"{dir}/{nameWithoutExt}_recolor.png";
                var newDiskPath = GetOutputPath(outputRoot, newTexRelPath);

                // Записываем _recolor.png
                File.WriteAllBytes(newDiskPath, recoloredBytes);
                writtenFiles.Add(newDiskPath);
                progress.Report($"    + {newTexRelPath} (recolored)");

                // Обновляем ссылку TextureColor в VMAT
                var updatedVmatText = VmatTextureRecolorer.RedirectColorTextureInVmat(vmatText, newTexRelPath);
                File.WriteAllText(vmatPath, updatedVmatText);
                progress.Report($"    ✓ {Path.GetFileName(vmatPath)} -> {Path.GetFileName(newTexRelPath)}");
            }
            catch (Exception ex)
            {
                progress.Report($"  ! Failed to recolor {Path.GetFileName(vmatPath)}: {ex.Message}");
                Log.Error(nameof(CharacterAssetsExporter), $"Failed to recolor '{vmatPath}': {ex}");
            }
        }

        private static void WriteFile(string outputRoot, string relativePath, byte[] data, IProgress<string> progress, HashSet<string> writtenFiles)
        {
            var outputPath = GetOutputPath(outputRoot, relativePath);

            if (!writtenFiles.Add(outputPath))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, data);
            progress.Report($"+ {relativePath}");
        }

        internal static string GetOutputPath(string outputRoot, string relativePath)
        {
            var outputPath = Path.GetFullPath(Path.Combine(outputRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

            if (CustomVmatExporter.GetContentRelativePath(outputRoot, outputPath) == null)
            {
                throw new InvalidDataException($"\"{relativePath}\" points outside of the export folder");
            }

            return outputPath;
        }

        private static string GetFolder(string path) => Path.GetDirectoryName(path)?.Replace('\\', '/') ?? string.Empty;

        internal static string StripCompiledSuffix(string path)
            => path.EndsWith(GameFileLoader.CompiledFileSuffix, StringComparison.OrdinalIgnoreCase)
                ? path[..^GameFileLoader.CompiledFileSuffix.Length]
                : path;

        [GeneratedRegex(@"^[ \t]*""F_ALPHA_TEST""[ \t]+""(?<value>[^""]*)""", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
        private static partial Regex AlphaTestRegex();

        [GeneratedRegex(@"^(?<indent>[ \t]*)""shader""[ \t]+""[^""]*""[ \t]*\r?\n", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
        private static partial Regex ShaderLineRegex();

        [GeneratedRegex(@"^\t""Compiled Textures""\r?\n\t\{.*?^\t\}\r?\n", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Singleline)]
        private static partial Regex CompiledTexturesRegex();

        // The source images the decompiled material names for its textures, which are not written
        [GeneratedRegex(@"^\t""Texture[^""]*""[ \t]+""[^""]*""[ \t]*\r?\n", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
        private static partial Regex TextureInputRegex();
    }
}
