using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Globalization;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Text;
using MessagePack;
using System.Threading.Tasks;

namespace AnimeStudio
{
    public static class AssetsHelper
    {
        // Folder holding CABMap *.bin files. Relative to the working directory
        // unless a caller (the CLI --cab_map_dir option) sets an absolute path.
        public static string MapName { get; set; } = "Maps";

        public static bool Minimal = true;
        public static CancellationTokenSource tokenSource = new CancellationTokenSource();

        private static string BaseFolder = "";
        private static Dictionary<string, Entry> CABMap = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, HashSet<long>> Offsets = new Dictionary<string, HashSet<long>>();
        private static AssetsManager assetsManager = new AssetsManager() { Silent = true, SkipProcess = true, ResolveDependencies = false };

        public static Dictionary<ulong, string> Paths { get; set; } = new Dictionary<ulong, string>();

        public record Entry
        {
            public string Path { get; set; }
            public long Offset { get; set; }
            public List<string> Dependencies { get; set; }
        }

        public static void SetUnityVersion(string version)
        {
            assetsManager.SpecifyUnityVersion = version;
        }

        public static string[] GetMaps()
        {
            Directory.CreateDirectory(MapName);
            var files = Directory.GetFiles(MapName, "*.bin", SearchOption.TopDirectoryOnly);
            var mapNames = files.Select(Path.GetFileNameWithoutExtension).ToArray();
            Logger.Verbose($"Found {mapNames.Length} CABMaps under Maps folder");
            return mapNames;
        }

        public static void Clear()
        {
            CABMap.Clear();
            CABsByPath = null;
            Offsets.Clear();
            BaseFolder = string.Empty;
            assetsManager.SpecifyUnityVersion = string.Empty;

            tokenSource.Dispose();
            tokenSource = new CancellationTokenSource();

            Logger.Verbose("Cleared AssetsHelper successfully !!");
        }

        public static void ClearOffsets()
        {
            Offsets.Clear();
            Logger.Verbose("Cleared cached offsets");
        }

        public static bool TryGet(string path, out long[] offsets)
        {
            if (Offsets.TryGetValue(path, out var list) && list.Count > 0)
            {
                Logger.Verbose($"Found {list.Count} offsets for path {path}");
                offsets = list.ToArray();
                return true;
            }
            offsets = Array.Empty<long>();
            return false;
        }

        public static void AddCABOffsetsFast(HashSet<string> paths, HashSet<string> cabs)
        {
            Queue<string> work = new Queue<string>(cabs);
            while (work.Count > 0)
            {
                var cab = work.Dequeue();
                if (CABMap.TryGetValue(cab, out var entry))
                {
                    var fullPath = Path.GetFullPath(Path.Combine(BaseFolder, entry.Path));
                    Logger.Verbose($"Found {cab} in {fullPath}");
                    // A filtered input still needs dependency bundles in the
                    // same chunk. Keep their offsets alongside the input slot.
                    Offsets.TryAdd(fullPath, new HashSet<long>());
                    Offsets[fullPath].Add(entry.Offset);
                    Logger.Verbose($"Added {fullPath} to Offsets, at offset {entry.Offset}");
                    foreach (var dep in entry.Dependencies)
                    {
                        if (!cabs.Contains(dep))
                        {
                            cabs.Add(dep);
                            work.Enqueue(dep);
                        }
                    }
                }
            }
        }

        // Path -> CAB names, built lazily so resolving one file per export
        // does not rescan the whole map. Rebuilt whenever the map instance or
        // its size changes (load, build, clear and dump all do one of both).
        private static Dictionary<string, HashSet<string>> CABsByPath;
        private static Dictionary<string, Entry> CABsByPathSource;
        private static int CABsByPathCount = -1;

        private static Dictionary<string, HashSet<string>> GetCABsByPath()
        {
            if (CABsByPath == null || !ReferenceEquals(CABsByPathSource, CABMap) || CABsByPathCount != CABMap.Count)
            {
                var index = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (cab, entry) in CABMap)
                {
                    if (!index.TryGetValue(entry.Path, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        index[entry.Path] = set;
                    }
                    set.Add(cab);
                }
                CABsByPath = index;
                CABsByPathSource = CABMap;
                CABsByPathCount = CABMap.Count;
            }
            return CABsByPath;
        }

        public static bool FindCAB(string path, out HashSet<string> cabs)
        {
            var relativePath = Path.GetRelativePath(BaseFolder, path);
            cabs = GetCABsByPath().TryGetValue(relativePath, out var found)
                ? new HashSet<string>(found, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Logger.Verbose($"Found {cabs.Count} that belongs to {relativePath}");
            return cabs.Count != 0;
        }

        public static string[] ProcessFiles(string[] files_list, IReadOnlyDictionary<string, HashSet<long>> rootOffsets = null)
        {
            HashSet<string> files = new HashSet<string>(files_list, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                Offsets.TryAdd(file, new HashSet<long>());
                Logger.Verbose($"Added {file} to Offsets dictionary");
                if (FindCAB(file, out var cabs))
                {
                    // Only the initially selected bundles constrain roots.
                    // Their transitive dependencies remain complete, including
                    // dependencies elsewhere in this same physical chunk.
                    if (rootOffsets != null)
                    {
                        rootOffsets.TryGetValue(Path.GetFullPath(file), out var selectedOffsets);
                        cabs.RemoveWhere(cab => selectedOffsets == null || !CABMap.TryGetValue(cab, out var entry) || !selectedOffsets.Contains(entry.Offset));
                    }
                    AddCABOffsetsFast(files, cabs);
                }
            }
            Logger.Verbose($"Finished resolving dependncies, the original {files.Count} files will be loaded entirely, and the {Offsets.Count - files.Count} dependicnes will be loaded from cached offsets only");
            return Offsets.Keys.ToArray();
        }

        public static string[] ProcessDependencies(string[] files, IReadOnlyDictionary<string, HashSet<long>> rootOffsets = null)
        {
            if (CABMap.Count == 0)
            {
                Logger.Warning("CABMap is not build, skip resolving dependencies...");
            }
            else
            {
                Logger.Info("Resolving Dependencies...");
                files = ProcessFiles(files, rootOffsets);
            }
            return files;
        }

        public static void BuildCABMap(string[] files, string mapName, string baseFolder, Game game,
            IEnumerable<AssetsManager.AssetFilterDataItem> filterData = null)
        {
            Logger.Info("Building CABMap...");
            try
            {
                CABMap.Clear();
                CABsByPath = null;
                Progress.Reset();
                var collision = 0;
                BaseFolder = baseFolder;
                assetsManager.Game = game;
                assetsManager.SetFilterData(filterData);
                foreach (var file in LoadFiles(files))
                {
                    BuildCABMap(file, ref collision);
                }

                DumpCABMap(mapName);

                Logger.Info($"CABMap build successfully !! {collision} collisions found");
            }
            catch (Exception e)
            {
                Logger.Warning($"CABMap was not build, {e}");
            }
            finally
            {
                assetsManager.SetFilterData(null);
            }
        }

        private static IEnumerable<string> LoadFiles(string[] files)
        {
            string msg;
            
            var path = Path.GetDirectoryName(Path.GetFullPath(files[0]));
            ImportHelper.MergeSplitAssets(path);
            var toReadFile = ImportHelper.ProcessingSplitFiles(files.ToList());

            var filesList = new List<string>(toReadFile);
            for (int i = 0; i < filesList.Count; i++)
            {
                var file = filesList[i];
                assetsManager.LoadPreparedFiles(file);
                if (assetsManager.assetsFileList.Count > 0)
                {
                    yield return file;
                    msg = $"Processed {Path.GetFileName(file)}";
                }
                else
                {
                    msg = $"Removed {Path.GetFileName(file)}, no assets found";
                }
                Logger.Info($"[{i + 1}/{filesList.Count}] {msg}");
                Progress.Report(i + 1, filesList.Count);
                assetsManager.Clear();
            }
        }

        private static void BuildCABMap(string file, ref int collision)
        {
            var relativePath = Path.GetRelativePath(BaseFolder, file);
            foreach (var assetsFile in assetsManager.assetsFileList)
            {
                if (tokenSource.IsCancellationRequested)
                {
                    Logger.Info("Building CABMap has been cancelled !!");
                    return;
                }
                var entry = new Entry()
                {
                    Path = relativePath,
                    Offset = assetsFile.offset,
                    Dependencies = assetsFile.m_Externals.Select(x => x.fileName).ToList()
                };

                if (CABMap.ContainsKey(assetsFile.fileName))
                {
                    collision++;
                    continue;
                }
                CABMap.Add(assetsFile.fileName, entry);
            }
        }

        private static void DumpCABMap(string mapName)
        {
            CABMap = CABMap.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var outputFile = Path.Combine(MapName, $"{mapName}.bin");

            Directory.CreateDirectory(Path.GetDirectoryName(outputFile));

            using (var binaryFile = File.Create(outputFile))
            using (var writer = new BinaryWriter(binaryFile))
            {
                writer.Write(BaseFolder);
                writer.Write(CABMap.Count);
                foreach (var kv in CABMap)
                {
                    writer.Write(kv.Key);
                    writer.Write(kv.Value.Path);
                    writer.Write(kv.Value.Offset);
                    writer.Write(kv.Value.Dependencies.Count);
                    foreach (var cab in kv.Value.Dependencies)
                    {
                        writer.Write(cab);
                    }
                }
            }
        }

        public static bool LoadCABMapInternal(string mapName)
        {
            Logger.Info($"Loading {mapName}...");
            try
            {
                CABMap.Clear();
                CABsByPath = null;
                BaseFolder = string.Empty;
                using var fs = File.OpenRead(Path.Combine(MapName, $"{mapName}.bin"));
                using var reader = new BinaryReader(fs);
                ParseCABMap(reader);
                Logger.Verbose($"Initialized CABMap with {CABMap.Count} entries");
                Logger.Info($"Loaded {mapName} !!");
            }
            catch (Exception e)
            {
                Logger.Warning($"{mapName} was not loaded, {e}");
                return false;
            }

            return true;
        }

        public static bool LoadCABMap(string path)
        {
            var mapName = Path.GetFileNameWithoutExtension(path);
            Logger.Info($"Loading {mapName}...");
            try
            {
                CABMap.Clear();
                CABsByPath = null;
                BaseFolder = string.Empty;
                using var fs = File.OpenRead(path);
                using var reader = new BinaryReader(fs);
                ParseCABMap(reader);
                Logger.Verbose($"Initialized CABMap with {CABMap.Count} entries");
                Logger.Info($"Loaded {mapName} !!");
            }
            catch (Exception e)
            {
                Logger.Warning($"{mapName} was not loaded, {e}");
                return false;
            }

            return true;
        }

        public static bool LoadCABMapFallback(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(BaseFolder))
                    throw new InvalidOperationException("Load the primary CABMap before its fallback.");
                using var reader = new BinaryReader(File.OpenRead(path));
                ParseCABMap(reader, fallback: true);
                return true;
            }
            catch (Exception e)
            {
                Logger.Warning($"Fallback CABMap {path} was not loaded, {e}");
                return false;
            }
        }

        private static void ParseCABMap(BinaryReader reader, bool fallback = false)
        {
            var sourceRoot = reader.ReadString();
            var count = reader.ReadInt32();
            if (count < 0) throw new InvalidDataException("Negative CABMap entry count.");
            var parsed = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                var cab = reader.ReadString();
                var path = reader.ReadString();
                var offset = reader.ReadInt64();
                var depCount = reader.ReadInt32();
                if (offset < 0 || depCount < 0) throw new InvalidDataException("Invalid CABMap offset or dependency count.");
                var dependencies = new List<string>();
                for (int j = 0; j < depCount; j++)
                {
                    dependencies.Add(reader.ReadString());
                }
                var entry = new Entry()
                {
                    Path = fallback ? Path.GetRelativePath(BaseFolder, Path.Combine(sourceRoot, path)) : path,
                    Offset = offset,
                    Dependencies = dependencies
                };
                parsed.Add(cab, entry);
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Trailing CABMap bytes.");
            if (!fallback) BaseFolder = sourceRoot;
            foreach (var (cab, entry) in parsed)
                if (fallback) CABMap.TryAdd(cab, entry);
                else CABMap.Add(cab, entry);
            CABsByPath = null;
        } 

        public static async Task BuildAssetMap(string[] files, string mapName, Game game, string savePath, ExportListType exportListType, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null,
            IEnumerable<AssetsManager.AssetFilterDataItem> filterData = null)
        {
            Logger.Info("Building AssetMap...");
            try
            {
                Progress.Reset();
                assetsManager.Game = game;
                assetsManager.SetFilterData(filterData);
                var assets = new List<AssetEntry>();
                foreach (var file in LoadFiles(files))
                {
                    BuildAssetMap(file, assets, typeFilters, nameFilters, containerFilters);
                }

                UpdateContainers(assets, game);

                await ExportAssetsMap(assets, game, mapName, savePath, exportListType);
            }
            catch(Exception e)
            {
                Logger.Warning($"AssetMap was not build, {e}");
            }
            finally
            {
                assetsManager.SetFilterData(null);
            }
            
        }

        private static void BuildAssetMap(string file, List<AssetEntry> assets, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null)
        {
            var matches = new List<AssetEntry>();
            var containers = new List<(PPtr<Object>, string)>();
            var mihoyoBinDataNames = new List<(PPtr<Object>, string)>();
            var objectAssetItemDic = new Dictionary<Object, AssetEntry>();
            var animators = new List<(PPtr<Object>, AssetEntry)>();
            foreach (var assetsFile in assetsManager.assetsFileList)
            {
                foreach (var objInfo in assetsFile.m_Objects)
                {
                    if (tokenSource.IsCancellationRequested)
                    {
                        Logger.Info("Building AssetMap has been cancelled !!");
                        return;
                    }
                    var objectReader = new ObjectReader(assetsFile.reader, assetsFile, objInfo, assetsManager.Game,
                        typeFilters == null || typeFilters.Length == 0 || typeFilters.Contains((ClassIDType)objInfo.classID));
                    var obj = new Object(objectReader);
                    var asset = new AssetEntry()
                    {
                        Source = file,
                        PathID = objectReader.m_PathID,
                        Type = objectReader.type,
                        Container = "",
                        Hash = obj.GetHash(),
                        StreamHash = obj.GetStreamHash(),
                        Offset = assetsFile.offset
                    };

                    var exportable = false;
                    try
                    {
                        switch (objectReader.type)
                        {
                            case ClassIDType.AssetBundle when ClassIDType.AssetBundle.CanParse():
                                var assetBundle = new AssetBundle(objectReader);
                                foreach (var m_Container in assetBundle.m_Container)
                                {
                                    var preloadIndex = m_Container.Value.preloadIndex;
                                    var preloadSize = m_Container.Value.preloadSize;
                                    var preloadEnd = preloadIndex + preloadSize;

                                    string container = m_Container.Key;
                                    var pathTest = Paths;
                                    if(ulong.TryParse(container, out var hash) && Paths.TryGetValue(hash, out var path))
                                    {
                                        container = path;
                                    }
                                    for (int k = preloadIndex; k < preloadEnd; k++)
                                    {
                                        containers.Add((assetBundle.m_PreloadTable[k], container));
                                    }
                                }

                                obj = null;
                                asset.Name = assetBundle.m_Name;
                                exportable = ClassIDType.AssetBundle.CanExport();
                                break;
                            case ClassIDType.GameObject when ClassIDType.GameObject.CanParse():
                                var gameObject = new GameObject(objectReader);
                                obj = gameObject;
                                asset.Name = gameObject.m_Name;
                                exportable = ClassIDType.GameObject.CanExport();
                                break;
                            case ClassIDType.Shader when ClassIDType.Shader.CanParse():
                                asset.Name = objectReader.ReadAlignedString();
                                if (string.IsNullOrEmpty(asset.Name))
                                {
                                    var m_parsedForm = new SerializedShader(objectReader);
                                    asset.Name = m_parsedForm.m_Name;
                                }

                                exportable = ClassIDType.Shader.CanExport();
                                break;
                            case ClassIDType.Animator when ClassIDType.Animator.CanParse():
                                var component = new PPtr<Object>(objectReader);
                                animators.Add((component, asset));
                                asset.Name = objectReader.type.ToString();
                                exportable = ClassIDType.Animator.CanExport();
                                break;
                            case ClassIDType.MiHoYoBinData when ClassIDType.MiHoYoBinData.CanParse():
                                var MiHoYoBinData = new MiHoYoBinData(objectReader);
                                obj = MiHoYoBinData;
                                asset.Name = objectReader.type.ToString();
                                exportable = ClassIDType.MiHoYoBinData.CanExport();
                                break;
                            case ClassIDType.NapAssetBundleIndexAsset when ClassIDType.NapAssetBundleIndexAsset.CanParse():
                                var NapAssetBundleIndexAsset = new NapAssetBundleIndexAsset(objectReader);
                                obj = NapAssetBundleIndexAsset;
                                asset.Name = obj.Name;
                                exportable = ClassIDType.NapAssetBundleIndexAsset.CanExport();
                                break;
                            case ClassIDType.IndexObject when ClassIDType.IndexObject.CanParse():
                                var indexObject = new IndexObject(objectReader);
                                obj = null;
                                foreach (var index in indexObject.AssetMap)
                                {
                                    mihoyoBinDataNames.Add((index.Value.Object, index.Key));
                                }
                                asset.Name = "IndexObject";
                                exportable = ClassIDType.IndexObject.CanExport();
                                break;
                            case ClassIDType.Font when ClassIDType.Font.CanExport():
                            case ClassIDType.Material when ClassIDType.Material.CanExport():
                            case ClassIDType.Texture when ClassIDType.Texture.CanExport():
                            case ClassIDType.Mesh when ClassIDType.Mesh.CanExport():
                            case ClassIDType.Sprite when ClassIDType.Sprite.CanExport():
                            case ClassIDType.TextAsset when ClassIDType.TextAsset.CanExport():
                            case ClassIDType.Texture2D when ClassIDType.Texture2D.CanExport():
                            case ClassIDType.VideoClip when ClassIDType.VideoClip.CanExport():
                            case ClassIDType.AudioClip when ClassIDType.AudioClip.CanExport():
                            case ClassIDType.AnimationClip when ClassIDType.AnimationClip.CanExport():
                                asset.Name = objectReader.ReadAlignedString();
                                exportable = true;
                                break;
                            case ClassIDType.MonoBehaviour when ClassIDType.MonoBehaviour.CanParse():
                                var monoBehaviour = new MonoBehaviour(objectReader);
                                asset.Name = String.IsNullOrWhiteSpace(monoBehaviour.Name) ? objectReader.type.ToString() : monoBehaviour.Name;
                                exportable = true;
                                break;
                            default:
                                asset.Name = objectReader.type.ToString();
                                // A minimal map normally omits generic Object payloads. Keep an
                                // explicitly requested, export-enabled native type so targeted
                                // TypeTree recovery can seed an AssetMap without widening the
                                // normal production map surface.
                                exportable = !Minimal
                                    || (!typeFilters.IsNullOrEmpty()
                                        && typeFilters.Contains(objectReader.type)
                                        && objectReader.type.CanExport());
                                break;
                        }
                    }
                    catch (Exception e)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("Unable to load object")
                            .AppendLine($"Assets {assetsFile.fileName}")
                            .AppendLine($"Path {assetsFile.originalPath}")
                            .AppendLine($"Type {objectReader.type}")
                            .AppendLine($"PathID {objectReader.m_PathID}")
                            .Append(e);
                        Logger.Error(sb.ToString());
                    }
                    if (obj != null)
                    {
                        objectAssetItemDic.Add(obj, asset);
                        assetsFile.AddObject(obj);
                    }
                    if (exportable)
                    {
                        matches.Add(asset);
                    }
                }
            }
            foreach ((var pptr, var asset) in animators)
            {
                if (pptr.TryGet<GameObject>(out var gameObject))
                {
                    asset.Name = gameObject.m_Name;
                }
            }
            foreach ((var pptr, var name) in mihoyoBinDataNames)
            {
                if (pptr.TryGet<MiHoYoBinData>(out var miHoYoBinData))
                {
                    var asset = objectAssetItemDic[miHoYoBinData];
                    if (int.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash))
                    {
                        asset.Name = name;
                        asset.Container = hash.ToString();
                    }
                    else asset.Name = $"BinFile #{asset.PathID}";
                }
            }
            foreach ((var pptr, var container) in containers)
            {
                if (pptr.TryGet(out var obj))
                {
                    objectAssetItemDic[obj].Container = container;
                }
            }

            var matcher = new AssetEntryMatcher(typeFilters, nameFilters, containerFilters);
            assets.AddRange(matches.Where(matcher.Matches));
        }

        public static List<AssetEntry> ParseAssetMapEntries(string mapName, ExportListType mapType, ClassIDType[] typeFilter, Regex[] nameFilter, Regex[] containerFilter)
        {
            var matches = new List<AssetEntry>();
            var matcher = new AssetEntryMatcher(typeFilter, nameFilter, containerFilter);

            void AddIfMatch(AssetEntry entry)
            {
                if (matcher.Matches(entry))
                {
                    matches.Add(entry);
                }
            }

            switch (mapType)
            {
                case ExportListType.MessagePack:
                    {
                        using var stream = File.OpenRead(mapName);
                        var assetMap = MessagePackSerializer.Deserialize<AssetMap>(stream, MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray));
                        foreach(var entry in assetMap.AssetEntries)
                        {
                            AddIfMatch(entry);
                        }
                    }

                    break;
                case ExportListType.XML:
                    {
                        var document = XDocument.Load(mapName);
                        foreach (var assetElement in document.Root?.Elements("Asset") ?? Enumerable.Empty<XElement>())
                        {
                            var name = assetElement.Element("Name")?.Value ?? string.Empty;
                            var container = assetElement.Element("Container")?.Value ?? string.Empty;
                            var type = assetElement.Element("Type")?.Value ?? string.Empty;
                            var pathID = assetElement.Element("PathID")?.Value ?? string.Empty;
                            var source = assetElement.Element("Source")?.Value ?? string.Empty;
                            var offset = assetElement.Element("Offset")?.Value ?? string.Empty;

                            if (Enum.TryParse<ClassIDType>(type, true, out var parsedType) && matcher.Matches(name, container, parsedType))
                            {
                                long.TryParse(pathID, out var parsedPathID);
                                if (!long.TryParse(offset, out var parsedOffset))
                                {
                                    parsedOffset = -1L;
                                }
                                matches.Add(new AssetEntry
                                {
                                    Name = name,
                                    Container = container,
                                    Source = source,
                                    PathID = parsedPathID,
                                    Type = parsedType,
                                    Offset = parsedOffset,
                                });
                            }
                        }
                    }

                    break;
                case ExportListType.JSON:
                    {
                        using var stream = File.OpenRead(mapName);
                        using var file = new StreamReader(stream);
                        using var reader = new JsonTextReader(file);

                        var serializer = new JsonSerializer() { Formatting = Newtonsoft.Json.Formatting.Indented };
                        serializer.Converters.Add(new StringEnumConverter());

                        var token = JToken.ReadFrom(reader);
                        var entries = token.Type == JTokenType.Object && token["AssetEntries"] != null
                            ? token["AssetEntries"]!.ToObject<List<AssetEntry>>(serializer)
                            : token.ToObject<List<AssetEntry>>(serializer);
                        foreach (var entry in entries ?? new List<AssetEntry>())
                        {
                            AddIfMatch(entry);
                        }
                    }

                    break;
            }

            return matches;
        }

        private sealed class AssetEntryMatcher
        {
            private readonly HashSet<ClassIDType> typeFilter;
            private readonly Regex[] nameFilter;
            private readonly Regex[] containerFilter;

            public AssetEntryMatcher(ClassIDType[] typeFilter, Regex[] nameFilter, Regex[] containerFilter)
            {
                this.typeFilter = typeFilter.IsNullOrEmpty()
                    ? new HashSet<ClassIDType>()
                    : new HashSet<ClassIDType>(typeFilter);
                this.nameFilter = nameFilter ?? Array.Empty<Regex>();
                this.containerFilter = containerFilter ?? Array.Empty<Regex>();
            }

            public bool Matches(AssetEntry entry) =>
                entry != null && Matches(entry.Name, entry.Container, entry.Type);

            public bool Matches(string name, string container, ClassIDType type) =>
                MatchesRegex(nameFilter, name) &&
                MatchesRegex(containerFilter, container) &&
                (typeFilter.Count == 0 || typeFilter.Contains(type));

            private static bool MatchesRegex(Regex[] filters, string value) =>
                filters.Length == 0 || filters.Any(filter => filter.IsMatch(value ?? string.Empty));
        }

        public static string[] ParseAssetMap(string mapName, ExportListType mapType, ClassIDType[] typeFilter, Regex[] nameFilter, Regex[] containerFilter)
        {
            return ParseAssetMapEntries(mapName, mapType, typeFilter, nameFilter, containerFilter)
                .Select(entry => entry.Source)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static void UpdateContainers(List<AssetEntry> assets, Game game)
        {
            if (game.Type.IsGISubGroup() && assets.Count > 0)
            {
                Logger.Info("Updating Containers...");
                foreach (var asset in assets)
                {
                    if (int.TryParse(asset.Container, out var value))
                    {
                        var last = unchecked((uint)value);
                        var name = Path.GetFileNameWithoutExtension(asset.Source);
                        if (uint.TryParse(name, out var id))
                        {
                            var path = ResourceIndex.GetContainer(id, last);
                            if (!string.IsNullOrEmpty(path))
                            {
                                asset.Container = path;
                                if (asset.Type == ClassIDType.MiHoYoBinData)
                                {
                                    asset.Name = Path.GetFileNameWithoutExtension(path);
                                }
                            }
                        }
                    }
                }
                Logger.Info("Updated !!");
            }
        }

        private static Task ExportAssetsMap(List<AssetEntry> toExportAssets, Game game, string name, string savePath, ExportListType exportListType)
        {
            return Task.Run(() =>
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("en-US");

                Progress.Reset();

                string filename = string.Empty;
                if (exportListType.Equals(ExportListType.None))
                {
                    Logger.Info($"No export list type has been selected, skipping...");
                }
                else
                {
                    if (exportListType.HasFlag(ExportListType.XML))
                    {
                        filename = Path.Combine(savePath, $"{name}.xml");
                        var xmlSettings = new XmlWriterSettings() { Indent = true };
                        using XmlWriter writer = XmlWriter.Create(filename, xmlSettings);
                        writer.WriteStartDocument();
                        writer.WriteStartElement("Assets");
                        writer.WriteAttributeString("filename", filename);
                        writer.WriteAttributeString("createdAt", DateTime.UtcNow.ToString("s"));
                        foreach (var asset in toExportAssets)
                        {
                            writer.WriteStartElement("Asset");
                            writer.WriteElementString("Name", asset.Name);
                            writer.WriteElementString("Container", asset.Container);
                            writer.WriteStartElement("Type");
                            writer.WriteAttributeString("id", ((int)asset.Type).ToString());
                            writer.WriteValue(asset.Type.ToString());
                            writer.WriteEndElement();
                            writer.WriteElementString("PathID", asset.PathID.ToString());
                            writer.WriteElementString("Source", asset.Source);
                            writer.WriteElementString("Offset", asset.Offset.ToString());
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                        writer.WriteEndDocument();
                    }
                    if (exportListType.HasFlag(ExportListType.JSON))
                    {
                        filename = Path.Combine(savePath, $"{name}.json");
                        using StreamWriter file = File.CreateText(filename);
                        var serializer = new JsonSerializer() { Formatting = Newtonsoft.Json.Formatting.Indented };
                        serializer.Converters.Add(new StringEnumConverter());
                        serializer.Serialize(file, new
                        {
                            GameType = game.Type,
                            // Every entry's StreamHash was computed: a missing
                            // one means the object streams nothing.
                            StreamHashSchema = 1,
                            AssetEntries = toExportAssets
                        });
                    }
                    if (exportListType.HasFlag(ExportListType.MessagePack))
                    {
                        filename = Path.Combine(savePath, $"{name}.map");
                        using var file = File.Create(filename);
                        var assetMap = new AssetMap
                        {
                            GameType = game.Type,
                            AssetEntries = toExportAssets
                        };
                        MessagePackSerializer.Serialize(file, assetMap, MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray));
                    }

                    Logger.Info($"Finished buidling AssetMap with {toExportAssets.Count} assets.");
                }
            });
        }
        public static async Task BuildBoth(string[] files, string mapName, string baseFolder, Game game, string savePath, ExportListType exportListType, ClassIDType[] typeFilters = null, Regex[] nameFilters = null, Regex[] containerFilters = null,
            IEnumerable<AssetsManager.AssetFilterDataItem> filterData = null)
        {
            Logger.Info($"Building Both...");
            CABMap.Clear();
            CABsByPath = null;
            Progress.Reset();
            var collision = 0;
            BaseFolder = baseFolder;
            assetsManager.Game = game;
            assetsManager.SetFilterData(filterData);
            var assets = new List<AssetEntry>();
            try
            {
                foreach(var file in LoadFiles(files))
                {
                    BuildCABMap(file, ref collision);
                    BuildAssetMap(file, assets, typeFilters, nameFilters, containerFilters);
                }

                UpdateContainers(assets, game);
                DumpCABMap(mapName);

                Logger.Info($"Map build successfully !! {collision} collisions found");
                await ExportAssetsMap(assets, game, mapName, savePath, exportListType);
            }
            finally
            {
                assetsManager.SetFilterData(null);
            }
        }
    }
}
