using System;
using AnimeStudio;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AnimeStudio.CLI.Properties;
using Newtonsoft.Json;
using static AnimeStudio.CLI.Studio;

namespace AnimeStudio.CLI 
{
    public class Program
    {
        public static void Main(string[] args)
        {
            if (RecoveryCli.TryRun(args, out var recoveryExitCode))
            {
                Environment.ExitCode = recoveryExitCode;
                return;
            }
            if (EndfieldVfsCli.TryRun(args, out var exitCode))
            {
                Environment.ExitCode = exitCode;
                return;
            }

            CommandLine.Init(args);
        }

        public static void Run(Options o)
        {
            try
            {
                if (o.FallbackCabMap != null &&
                    (!o.MapOp.HasFlag(MapOpType.CABMap) || !o.MapOp.HasFlag(MapOpType.Load)))
                    throw new ArgumentException("--fallback_cab_map requires --map_op CABMap,Load.");
                var game = GameManager.GetGame(o.GameName);

                // See https://github.com/Eleiyas/Z3-Asset-Map 
                var paths = File.Exists("./Maps/Z3-AssetIndex-Eleiyas.json")
                    ? JsonConvert.DeserializeObject<Dictionary<ulong, string>>(File.ReadAllText("./Maps/Z3-AssetIndex-Eleiyas.json"))
                    : new Dictionary<ulong, string>();

                Studio.Paths = paths;
                AssetsHelper.Paths = paths;

                if (game == null)
                {
                    Console.WriteLine("Invalid Game !!");
                    Console.WriteLine(GameManager.SupportedGames());
                    return;
                }

                if (game is UnityCNGame unityCNGame)
                {
                    UnityCN.SetKey(unityCNGame.Key);
                    Logger.Info($"[UnityCN] Selected Key is {unityCNGame.Key.Name} - {unityCNGame.Key.Key}");
                }

                Studio.Game = game;
                Logger.Default = new ConsoleLogger();
                Logger.Flags = o.LoggerFlags.Aggregate((e, x) => e |= x);
                Logger.FileLogging = Settings.Default.enableFileLogging;
                AssetsHelper.Minimal = Settings.Default.minimalAssetMap;
                AssetsHelper.SetUnityVersion(o.UnityVersion);
                if (o.CabMapDir != null)
                {
                    AssetsHelper.MapName = Path.GetFullPath(o.CabMapDir.FullName);
                }
                ExactOnlyGate.Enabled = !o.AllowPartialJson;
                if (o.SkipSourcesFile != null)
                {
                    var slots = JsonConvert.DeserializeObject<List<SkipSourceSlot>>(File.ReadAllText(o.SkipSourcesFile.FullName))
                        ?? throw new InvalidDataException($"--skip_sources_file {o.SkipSourcesFile.FullName} is not a JSON array");
                    Studio.ExportSkipSourceSlots = new HashSet<string>(
                        slots.Select(slot => Studio.SourceSlotKey(slot.Source, slot.Offset)),
                        StringComparer.Ordinal
                    );
                }
                Studio.MonoBehaviourTypeTreePriorityMode = o.MonoBehaviourTypeTreePriority;
                Exporter.ExportTexture2DNativePayloads = o.Texture2DNativePayload;
                Exporter.ExportModelTextures = !o.NoModelTextures;

                var typeFilterPlan = ConfigureTypeFilters(o);
                assetsManager.RequestedObjectTypes = typeFilterPlan.AssetSelectionTypes.Length == 0
                    ? null : new HashSet<ClassIDType>(typeFilterPlan.AssetSelectionTypes);

                assetsManager.Silent = o.Silent;
                assetsManager.Game = game;
                assetsManager.SpecifyUnityVersion = o.UnityVersion;
                assetsManager.DependencyFiles = (o.DependencyFiles ?? Array.Empty<FileInfo>()).Select(file => Path.GetFullPath(file.FullName)).ToArray();
                if (assetsManager.DependencyFiles.Any(path => !File.Exists(path)))
                    throw new FileNotFoundException("--dependency_files contains a missing file.");
                if (assetsManager.DependencyFiles.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != assetsManager.DependencyFiles.Length)
                    throw new ArgumentException("--dependency_files contains ambiguous duplicate filenames.");

                var exportTargets = CreateExportTargets(o, typeFilterPlan);
                if (exportTargets == null)
                {
                    return;
                }
                if (o.ObjectIndexJsonl != null && !HasIndexableJsonTarget(o, typeFilterPlan))
                {
                    Console.Error.WriteLine(
                        "--object_index_jsonl requires a JSON export target selecting MonoBehaviour or PlayableDirector."
                    );
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.DocumentStoreRoot != null && o.DocumentStore == null)
                {
                    throw new ArgumentException("--document_store_root requires --document_store.");
                }
                if (o.DocumentStore != null
                    && o.AssetExportType != ExportType.JSON
                    && o.SecondaryAssetExportType != ExportType.JSON
                    && o.AssetExportType != ExportType.Raw
                    && o.SecondaryAssetExportType != ExportType.Raw
                    && o.AssetExportType != ExportType.Convert
                    && o.SecondaryAssetExportType != ExportType.Convert)
                {
                    Console.Error.WriteLine("--document_store requires a JSON, Raw or Convert export target.");
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.SpriteImages != null
                    && o.AssetExportType != ExportType.Convert
                    && o.SecondaryAssetExportType != ExportType.Convert)
                {
                    Console.Error.WriteLine("--sprite_images requires a Convert export target.");
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.ManagedReferenceDiagnosticsJsonl != null && !HasMonoBehaviourJsonTarget(o, typeFilterPlan))
                {
                    Console.Error.WriteLine(
                        "--managed_reference_diagnostics_jsonl requires a JSON export target selecting MonoBehaviour."
                    );
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.ManagedReferenceDiagnosticsJsonl == null && !o.ManagedReferenceDiagnosticTypes.IsNullOrEmpty())
                {
                    Console.Error.WriteLine(
                        "--managed_reference_diagnostic_types requires --managed_reference_diagnostics_jsonl."
                    );
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.ManagedReferenceDiagnosticsIncludeExactMatches
                    && o.ManagedReferenceDiagnosticsJsonl == null)
                {
                    Console.Error.WriteLine(
                        "--managed_reference_diagnostics_include_exact_matches requires --managed_reference_diagnostics_jsonl."
                    );
                    Environment.ExitCode = 1;
                    return;
                }
                if (o.ManagedReferenceDiagnosticsIncludeExactMatches
                    && o.ManagedReferenceDiagnosticTypes.IsNullOrEmpty())
                {
                    Console.Error.WriteLine(
                        "--managed_reference_diagnostics_include_exact_matches requires at least one --managed_reference_diagnostic_types filter."
                    );
                    Environment.ExitCode = 1;
                    return;
                }
                using var objectIndex = ObjectIndexJsonlWriter.Open(o.ObjectIndexJsonl, o.Input);
                using var managedReferenceDiagnostics = ManagedReferenceDiagnosticsJsonlWriter.Open(
                    o.ManagedReferenceDiagnosticsJsonl,
                    o.Input,
                    o.ManagedReferenceDiagnosticTypes,
                    o.ManagedReferenceDiagnosticsIncludeExactMatches
                );
                using var rendererIndex = RendererIndexJsonlWriter.Open(o.RendererIndexJsonl, o.Input);
                using var exportManifest = ExportManifestJsonlWriter.Open(o.ExportManifestJsonl, o.Output);
                using var documentStore = UnityDocumentStoreWriter.Open(o.DocumentStore, root: o.DocumentStoreRoot);
                using var spriteImages = SpriteImageCheck.Open(o.SpriteImages);

                if (o.Key != default)
                {
                    MiHoYoBinData.Encrypted = true;
                    MiHoYoBinData.Key = o.Key;
                }

                if (o.AIFile != null && game.Type.IsGISubGroup())
                {
                    ResourceIndex.FromFile(o.AIFile.FullName);
                }

                if (o.DummyDllFolder != null)
                {
                    assemblyLoader.Load(o.DummyDllFolder.FullName);
                    Logger.Info(
                        $"[DummyDll] Loaded {assemblyLoader.LastLoadSuccessCount}/{assemblyLoader.LastLoadFileCount} assemblies " +
                        $"from {o.DummyDllFolder.FullName} ({assemblyLoader.LastLoadFailureCount} failed, {assemblyLoader.ModuleCount} modules available)"
                    );
                    if (!assemblyLoader.Loaded)
                    {
                        Logger.Warning($"[DummyDll] No usable assemblies were loaded from {o.DummyDllFolder.FullName}");
                    }
                }

                if (Studio.MonoBehaviourTypeTreePriorityMode == MonoBehaviourTypeTreePriority.ScriptFirst && !assemblyLoader.Loaded)
                {
                    Logger.Warning("[DummyDll] ScriptFirst MonoBehaviour TypeTree priority requested without usable DummyDlls; falling back to SerializedFirst.");
                    Studio.MonoBehaviourTypeTreePriorityMode = MonoBehaviourTypeTreePriority.SerializedFirst;
                }

                LoadFilterData(o);

                var inputFiles = new InputFileProvider(o.Input);
                RunMapOperations(o, game, typeFilterPlan, inputFiles);
                var indexComplete = ShouldRunAssetExport(o.MapOp);
                var exportHadErrors = false;
                if (ShouldRunAssetExport(o.MapOp)
                    && RunExportPlan(o, typeFilterPlan, exportTargets, inputFiles, out exportHadErrors))
                {
                    Environment.ExitCode = 1;
                }
                if (ShouldRunAssetExport(o.MapOp))
                {
                    indexComplete = !exportHadErrors;
                }
                objectIndex?.Complete(indexComplete);
                managedReferenceDiagnostics?.Complete(indexComplete);
                rendererIndex?.Complete(indexComplete);
                exportManifest?.Complete(indexComplete);
                if (!exportHadErrors && Environment.ExitCode == 0) documentStore?.Complete();
                spriteImages?.Complete();
                if (Properties.Settings.Default.scrapeMonos)
                {
                    File.WriteAllLines("./Maps/PathStrings_Sorted.txt", PathStrings.Distinct().OrderBy(p => p));
                    File.WriteAllLines("./Maps/VOStrings_Sorted.txt", VOStrings.Distinct().OrderBy(p => p));
                    File.WriteAllLines("./Maps/EventStrings_Sorted.txt", EventStrings.Distinct().OrderBy(p => p));
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                Environment.ExitCode = 1;
            }
        }


        private static TypeFilterPlan ConfigureTypeFilters(Options o)
        {
            var configuredTypes = JsonConvert.DeserializeObject<Dictionary<ClassIDType, (bool, bool)>>(Settings.Default.types)
                ?? new Dictionary<ClassIDType, (bool, bool)>();
            TypeFlags.SetTypes(configuredTypes);

            var primaryClassTypeFilter = Array.Empty<ClassIDType>();
            var secondaryClassTypeFilter = Array.Empty<ClassIDType>();
            var classTypeFilter = Array.Empty<ClassIDType>();
            if (!o.TypeFilter.IsNullOrEmpty() || !o.SecondaryTypeFilter.IsNullOrEmpty())
            {
                // When the CLI receives an explicit type list, treat it as the full parse/export surface
                // instead of layering it on top of the default settings from App.config.
                TypeFlags.SetTypes(new Dictionary<ClassIDType, (bool, bool)>());

                var classTypeFilterList = new List<ClassIDType>();

                ClassIDType[] ParseTypeFilter(string[] typeFilters, string label)
                {
                    var targetClassTypeFilterList = new List<ClassIDType>();
                    if (typeFilters.IsNullOrEmpty())
                    {
                        return targetClassTypeFilterList.ToArray();
                    }

                    for (int i = 0; i < typeFilters.Length; i++)
                    {
                        var typeStr = typeFilters[i];
                        var type = ClassIDType.UnknownType;
                        var flag = TypeFlag.Both;

                        try
                        {
                            if (typeStr.Contains(':'))
                            {
                                var param = typeStr.Split(':');

                                flag = (TypeFlag)Enum.Parse(typeof(TypeFlag), param[1], true);

                                typeStr = param[0];
                            }

                            type = (ClassIDType)Enum.Parse(typeof(ClassIDType), typeStr, true);

                            TypeFlags.SetType(type, flag.HasFlag(TypeFlag.Parse), flag.HasFlag(TypeFlag.Export));

                            if (!targetClassTypeFilterList.Contains(type))
                            {
                                targetClassTypeFilterList.Add(type);
                            }
                            if (!classTypeFilterList.Contains(type))
                            {
                                classTypeFilterList.Add(type);
                            }
                        }
                        catch(Exception)
                        {
                            Logger.Error($"{label} type {typeStr} has invalid format, skipping...");
                            continue;
                        }
                    }

                    return targetClassTypeFilterList.ToArray();
                }

                primaryClassTypeFilter = ParseTypeFilter(o.TypeFilter, "primary");
                secondaryClassTypeFilter = o.SecondaryTypeFilter.IsNullOrEmpty()
                    ? primaryClassTypeFilter
                    : ParseTypeFilter(o.SecondaryTypeFilter, "secondary");

                void EnsureParseDependency(ClassIDType type)
                {
                    var export = type.CanExport();
                    TypeFlags.SetType(type, true, export);
                    if (!classTypeFilterList.Contains(type))
                    {
                        classTypeFilterList.Add(type);
                    }
                }

                if (ClassIDType.GameObject.CanExport() || ClassIDType.Animator.CanExport())
                {
                    EnsureParseDependency(ClassIDType.Texture2D);
                    EnsureParseDependency(ClassIDType.Material);
                    EnsureParseDependency(ClassIDType.Transform);
                    EnsureParseDependency(ClassIDType.RectTransform);
                    EnsureParseDependency(ClassIDType.MeshFilter);
                    EnsureParseDependency(ClassIDType.MeshRenderer);
                    EnsureParseDependency(ClassIDType.SkinnedMeshRenderer);
                    EnsureParseDependency(ClassIDType.Mesh);
                    EnsureParseDependency(ClassIDType.Avatar);
                    EnsureParseDependency(ClassIDType.AnimatorController);
                    EnsureParseDependency(ClassIDType.AnimatorOverrideController);
                    EnsureParseDependency(ClassIDType.AnimationClip);
                    if (ClassIDType.GameObject.CanExport())
                    {
                        EnsureParseDependency(ClassIDType.Animator);
                    }
                    else if(ClassIDType.Animator.CanExport())
                    {
                        EnsureParseDependency(ClassIDType.GameObject);
                    }
                }

                if (o.ObjectIndexJsonl != null
                    && (ClassIDType.MonoBehaviour.CanExport() || ClassIDType.PlayableDirector.CanExport()))
                {
                    // Object-index scene ownership requires the component's
                    // GameObject and Transform hierarchy, but these are parse
                    // dependencies only and must not broaden JSON exports.
                    EnsureParseDependency(ClassIDType.GameObject);
                    EnsureParseDependency(ClassIDType.Transform);
                    EnsureParseDependency(ClassIDType.RectTransform);
                }

                classTypeFilter = classTypeFilterList.ToArray();
            }
            // Container paths come from AssetBundle (and ResourceManager)
            // objects. Use them only when the run asks for containers, and
            // then parse AssetBundle itself: otherwise an object's container
            // would depend on whether AssetBundle happened to share the call.
            Studio.SkipContainer = o.GroupAssetsType != AssetGroupOption.ByContainer && o.ContainerFilter.IsNullOrEmpty();
            if (!Studio.SkipContainer)
            {
                TypeFlags.SetType(ClassIDType.AssetBundle, true, ClassIDType.AssetBundle.CanExport());
            }

            if (o.DummyDllFolder != null
                || o.MonoBehaviourTypeTreePriority == MonoBehaviourTypeTreePriority.ScriptFirst
                || ClassIDType.MonoBehaviour.CanExport())
            {
                TypeFlags.SetType(ClassIDType.MonoScript, true, ClassIDType.MonoScript.CanExport());
            }

            return new TypeFilterPlan(primaryClassTypeFilter, secondaryClassTypeFilter, classTypeFilter);
        }

        private static List<ExportTarget> CreateExportTargets(Options o, TypeFilterPlan typeFilterPlan)
        {
            var hasSecondaryExportType = o.SecondaryAssetExportType.HasValue;
            var hasSecondaryOutput = o.SecondaryOutput != null;
            if (hasSecondaryExportType != hasSecondaryOutput)
            {
                Console.Error.WriteLine("--secondary_export_type and --secondary_export_path must be specified together.");
                Environment.ExitCode = 1;
                return null;
            }

            var exportTargets = new List<ExportTarget>
            {
                new ExportTarget(o.Output, o.AssetExportType, "primary", typeFilterPlan.PrimaryExportTypes)
            };

            if (o.DocumentStore == null || (o.AssetExportType != ExportType.JSON && o.AssetExportType != ExportType.Raw))
                o.Output.Create();
            if (hasSecondaryExportType)
            {
                if (o.DocumentStore == null || (o.SecondaryAssetExportType != ExportType.JSON && o.SecondaryAssetExportType != ExportType.Raw))
                    o.SecondaryOutput.Create();
                exportTargets.Add(new ExportTarget(o.SecondaryOutput, o.SecondaryAssetExportType.Value, "secondary", typeFilterPlan.SecondaryExportTypes));
                Logger.Info($"[SecondaryExport] Also exporting {o.SecondaryAssetExportType.Value} assets to {o.SecondaryOutput.FullName}");
            }

            return exportTargets;
        }

        private static void LoadFilterData(Options o)
        {
            if (o.FilterDataFile == null || !o.FilterDataFile.Exists)
            {
                return;
            }

            var filterJson = File.ReadAllText(o.FilterDataFile.FullName);
            var filterItems = JsonConvert.DeserializeObject<List<AssetsManager.AssetFilterDataItem>>(filterJson);
            if (filterItems != null && filterItems.Count > 0)
            {
                assetsManager.FilterData.Items.AddRange(filterItems);
                Logger.Info($"[FilterData] Loaded {filterItems.Count} items from {o.FilterDataFile.FullName}");
            }
        }

        private static void RunMapOperations(Options o, Game game, TypeFilterPlan typeFilterPlan, InputFileProvider inputFiles)
        {
            if (o.MapOp.HasFlag(MapOpType.CABMap))
            {
                if (o.MapOp.HasFlag(MapOpType.Load))
                {
                    if (!AssetsHelper.LoadCABMapInternal(o.MapName))
                        throw new InvalidDataException($"Primary CABMap {o.MapName} could not be loaded.");
                    if (o.FallbackCabMap != null && !AssetsHelper.LoadCABMapFallback(o.FallbackCabMap.FullName))
                        throw new InvalidDataException($"Fallback CABMap {o.FallbackCabMap.FullName} could not be loaded.");
                    assetsManager.ResolveDependencies = true;
                }
                else
                {
                    AssetsHelper.BuildCABMap(inputFiles.GetInputFiles(), o.MapName, o.Input.FullName, game,
                        assetsManager.FilterData.Items);
                }
            }
            if (o.MapOp.HasFlag(MapOpType.AssetMap))
            {
                if (o.MapOp.HasFlag(MapOpType.Load))
                {
                    var matchedEntries = AssetsHelper.ParseAssetMapEntries(o.MapName, o.MapType, typeFilterPlan.AssetSelectionTypes, o.NameFilter, o.ContainerFilter);
                    inputFiles.SetSelectedFiles(matchedEntries.Select(entry => entry.Source).Distinct(StringComparer.OrdinalIgnoreCase));
                    assetsManager.FilterData.Items.AddRange(matchedEntries.Select(entry => new AssetsManager.AssetFilterDataItem
                    {
                        Source = entry.Source,
                        Offset = entry.Offset,
                        Name = entry.Name,
                        PathID = entry.PathID,
                        Type = entry.Type,
                    }));
                    Logger.Info($"[AssetMap] Loaded {matchedEntries.Count} matching map entries across {inputFiles.SelectedFileCount} files");
                }
                else
                {
                    AssetsHelper.BuildAssetMap(inputFiles.GetInputFiles(), o.MapName, game, o.Output.FullName, o.MapType, typeFilterPlan.AssetSelectionTypes, o.NameFilter, o.ContainerFilter,
                        assetsManager.FilterData.Items).GetAwaiter().GetResult();
                }
            }
            if (o.MapOp.HasFlag(MapOpType.Both))
            {
                AssetsHelper.BuildBoth(inputFiles.GetInputFiles(), o.MapName, o.Input.FullName, game, o.Output.FullName, o.MapType, typeFilterPlan.AssetSelectionTypes, o.NameFilter, o.ContainerFilter,
                    assetsManager.FilterData.Items).GetAwaiter().GetResult();
            }
        }

        private static bool ShouldRunAssetExport(MapOpType mapOp) =>
            mapOp.Equals(MapOpType.None) || mapOp.HasFlag(MapOpType.Load);

        private static bool HasIndexableJsonTarget(Options options, TypeFilterPlan plan)
        {
            bool ContainsIndexableType(ClassIDType[] types)
            {
                if (types.IsNullOrEmpty())
                {
                    return ClassIDType.MonoBehaviour.CanExport() || ClassIDType.PlayableDirector.CanExport();
                }
                return types.Any(ObjectIndexJsonlWriter.IsIndexedClass);
            }

            return (options.AssetExportType == ExportType.JSON && ContainsIndexableType(plan.PrimaryExportTypes))
                || (options.SecondaryAssetExportType == ExportType.JSON
                    && ContainsIndexableType(plan.SecondaryExportTypes));
        }

        private static bool HasMonoBehaviourJsonTarget(Options options, TypeFilterPlan plan)
        {
            bool ContainsMonoBehaviour(ClassIDType[] types)
            {
                if (types.IsNullOrEmpty())
                {
                    return ClassIDType.MonoBehaviour.CanExport();
                }
                return types.Contains(ClassIDType.MonoBehaviour);
            }

            return (options.AssetExportType == ExportType.JSON && ContainsMonoBehaviour(plan.PrimaryExportTypes))
                || (options.SecondaryOutput != null
                    && options.SecondaryAssetExportType == ExportType.JSON
                    && ContainsMonoBehaviour(plan.SecondaryExportTypes));
        }

        private static List<SerializedFile> SelectPrimaryFiles(List<SerializedFile> loaded, string file)
        {
            var primary = Path.GetFullPath(file);
            return loaded
                .Where(x => string.Equals(Path.GetFullPath(string.IsNullOrEmpty(x.originalPath) ? x.fullName : x.originalPath), primary, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static bool RunExportPlan(
            Options o,
            TypeFilterPlan typeFilterPlan,
            List<ExportTarget> exportTargets,
            InputFileProvider inputFiles,
            out bool anyExportErrors
        )
        {
            var exportHadErrors = false;
            anyExportErrors = false;
            var isMultiOutputExport = exportTargets.Count > 1;
            var selectedFiles = inputFiles.GetSelectedFiles();
            if (selectedFiles.Length == 0)
            {
                // An empty input root is a failure. A map/filter that matches
                // nothing in a populated root is a valid empty export: a small
                // overlay layer can hold no asset of the requested type.
                if (!inputFiles.InputRootHasFiles())
                {
                    Logger.Warning("No input files found for export.");
                    ObjectIndexJsonlWriter.Current?.RecordError("no_input_files", "The input root contains no files.");
                    anyExportErrors = true;
                    return true;
                }
                Logger.Info("No files selected for export after map/filter matching; nothing to export.");
                return false;
            }

            var i = 0;
            var loadedBatchCount = 0;

            var path = Path.GetDirectoryName(Path.GetFullPath(selectedFiles[0]));
            ImportHelper.MergeSplitAssets(path);
            var toReadFile = ImportHelper.ProcessingSplitFiles(selectedFiles.ToList());

            foreach (var file in toReadFile)
            {
                assetsManager.LoadPreparedFiles(file);
                if (assetsManager.assetsFileList.Count > 0)
                {
                    loadedBatchCount++;
                    // With dependency resolution the batch also holds the
                    // bundles this file references; they are loaded only so
                    // cross-bundle PPtrs (e.g. a SkinnedMeshRenderer's Mesh)
                    // resolve, and are exported when selected themselves.
                    var sourceFiles = assetsManager.ResolveDependencies || assetsManager.DependencyFiles.Length > 0
                        ? SelectPrimaryFiles(assetsManager.assetsFileList, file)
                        : assetsManager.assetsFileList;
                    ObjectIndexJsonlWriter.Current?.WriteLoadedMonoScripts(sourceFiles);
                    RendererIndexJsonlWriter.Current?.WriteLoadedRenderers(sourceFiles);
                    using (LoadTiming.Measure(LoadTiming.Id.BuildAssetData))
                    {
                        BuildAssetData(sourceFiles, typeFilterPlan.AssetSelectionTypes, o.NameFilter, o.ContainerFilter, ref i);
                    }
                    foreach (var target in exportTargets)
                    {
                        if (isMultiOutputExport)
                        {
                            Logger.Info($"[{target.Label}] Exporting {target.ExportType} assets to {target.Output.FullName}");
                        }
                        var targetAssets = target.SelectAssets(exportableAssets);
                        var exportScope = LoadTiming.Measure(LoadTiming.Id.ExportAssets);
                        var result = ExportAssets(target.Output.FullName, targetAssets, o.GroupAssetsType, target.ExportType);
                        exportScope.Dispose();
                        // Exact-only exclusions are recorded in the export manifest and
                        // are not missing objects; anything else missing is.
                        var skippedCount = result.RequestedCount - result.ExportedCount - result.ExcludedCount;
                        var incompleteIndex = ObjectIndexJsonlWriter.Current != null && skippedCount > 0;
                        if (result.ErrorCount > 0 || incompleteIndex)
                        {
                            exportHadErrors = true;
                            if (result.ErrorCount > 0)
                            {
                                ObjectIndexJsonlWriter.Current?.RecordError(
                                    "asset_export_error",
                                    $"{target.Label} reported {result.ErrorCount} export error(s)."
                                );
                            }
                            if (incompleteIndex)
                            {
                                ObjectIndexJsonlWriter.Current?.RecordError(
                                    "asset_export_incomplete",
                                    $"{target.Label} exported {result.ExportedCount}/{result.RequestedCount} requested asset(s)."
                                );
                            }
                            if (isMultiOutputExport)
                            {
                                Logger.Error($"[{target.Label}] Export failed for {result.ErrorCount} assets.");
                            }
                        }
                    }
                }
                exportableAssets.Clear();
                using (LoadTiming.Measure(LoadTiming.Id.ManagerClear))
                {
                    assetsManager.Clear();
                }
            }
            LoadTiming.Report("whole export run");

            if (loadedBatchCount == 0 && ObjectIndexJsonlWriter.Current != null)
            {
                exportHadErrors = true;
                ObjectIndexJsonlWriter.Current.RecordError(
                    "no_loaded_asset_files",
                    "Selected inputs produced no loaded serialized asset files."
                );
            }

            anyExportErrors = exportHadErrors;
            return exportHadErrors;
        }

        private sealed class TypeFilterPlan
        {
            public TypeFilterPlan(ClassIDType[] primaryExportTypes, ClassIDType[] secondaryExportTypes, ClassIDType[] assetSelectionTypes)
            {
                PrimaryExportTypes = primaryExportTypes;
                SecondaryExportTypes = secondaryExportTypes;
                AssetSelectionTypes = assetSelectionTypes;
            }

            public ClassIDType[] PrimaryExportTypes { get; }
            public ClassIDType[] SecondaryExportTypes { get; }
            public ClassIDType[] AssetSelectionTypes { get; }
        }

        private sealed class ExportTarget
        {
            private readonly HashSet<ClassIDType> typeFilter;

            public ExportTarget(DirectoryInfo output, ExportType exportType, string label, ClassIDType[] typeFilter)
            {
                Output = output;
                ExportType = exportType;
                Label = label;
                this.typeFilter = typeFilter.IsNullOrEmpty()
                    ? new HashSet<ClassIDType>()
                    : new HashSet<ClassIDType>(typeFilter);
            }

            public DirectoryInfo Output { get; }
            public ExportType ExportType { get; }
            public string Label { get; }

            public List<AssetItem> SelectAssets(List<AssetItem> assets) =>
                typeFilter.Count == 0 ? assets : assets.Where(asset => typeFilter.Contains(asset.Type)).ToList();
        }

        private sealed class InputFileProvider
        {
            private readonly FileInfo input;
            private string[] files;

            public InputFileProvider(FileInfo input)
            {
                this.input = input;
            }

            public int SelectedFileCount => files?.Length ?? 0;

            public string[] GetInputFiles()
            {
                if (files != null)
                {
                    return files;
                }

                Logger.Info("Scanning for files...");
                files = input.Attributes.HasFlag(FileAttributes.Directory)
                    ? Directory.GetFiles(input.FullName, "*.*", SearchOption.AllDirectories).OrderBy(x => x.Length).ToArray()
                    : new string[] { input.FullName };
                Logger.Info($"Found {files.Length} files");
                return files;
            }

            public string[] GetSelectedFiles() => files ?? GetInputFiles();

            // Independent of any selection: true when the input root itself holds a file.
            public bool InputRootHasFiles() =>
                input.Attributes.HasFlag(FileAttributes.Directory)
                    ? Directory.EnumerateFiles(input.FullName, "*.*", SearchOption.AllDirectories).Any()
                    : input.Exists;

            public void SetSelectedFiles(IEnumerable<string> selectedFiles)
            {
                files = selectedFiles.ToArray();
            }
        }

    }
}
