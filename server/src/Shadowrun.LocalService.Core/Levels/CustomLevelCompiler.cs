using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Ionic.Zip;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization;
using SRO.Core.Compatibility.Gameplay.Trigger;
using SRO.Core.Compatibility.Math;
using SRO.Core.Compatibility.Serialization;
using SRO.Core.Compatibility.Utilities;

namespace Shadowrun.LocalService.Core.Levels
{
    public sealed class CustomLevelCompileResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string LevelId { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Difficulty { get; set; }
        public string LightingPreset { get; set; }
        public string BaseLevelPack { get; set; }
        public string OriginalLevel { get; set; }
        public string OriginalMission { get; set; }
        public string[] SupportedModes { get; set; }
        public string MapDataJson { get; set; }
        public string MissionJson { get; set; }
        public string SceneJson { get; set; }
        public byte[] BrPackBytes { get; set; }
        public string PackSha12 { get; set; }
        public string[] Warnings { get; set; }
    }

    public static class CustomLevelCompiler
    {
        public const int MinGridSize = 6;
        public const int MaxGridSize = 256;
        public const int MaxProps = 2048;
        public const int MaxEnemySpawns = 512;
        public const int MaxPlayerSpawns = 32;
        public const int MaxCampaignSpawns = 1024;
        public const int MaxWaves = 256;
        public const int MaxGroupsPerWave = 32;
        public const int MaxInteractions = 256;
        public const int MaxAreaCellsPerZone = MaxGridSize * MaxGridSize;
        public const int MaxTeams = 16;
        public const int MaxPois = 256;
        public const int MaxTicks = 128;
        public const int MaxObjectives = 512;
        public const int MaxVictoryConditions = 32;
        public const int MaxCatalogEntries = 2048;
        public const int MaxCompiledOutputBytes = 32 * 1024 * 1024;
        public const float DefaultCellLength = 1.0f;

        // Official clockwise 8-neighbor order starting from West: W, NW, N, NE, E, SE, S, SW
        private static readonly int[,] ClockwiseDirs = new[,]
        {
            { -1,  0 }, { -1, -1 }, {  0, -1 }, {  1, -1 },
            {  1,  0 }, {  1,  1 }, {  0,  1 }, { -1,  1 },
        };

        private static readonly JavaScriptSerializer Json = CreateSerializer();

        private static JavaScriptSerializer CreateSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = 32 * 1024 * 1024;
            return s;
        }

        public static CustomLevelCompileResult Compile(string sourceJson, string forcedLevelId)
        {
            return Compile(sourceJson, forcedLevelId, null);
        }

        public static CustomLevelCompileResult Compile(string sourceJson, string forcedLevelId, string streamingAssetsLevelsDir)
        {
            var result = new CustomLevelCompileResult
            {
                Warnings = new string[0],
                SupportedModes = new[] { "Coop", "Adversarial", "GM" },
                BaseLevelPack = string.Empty,
                OriginalLevel = string.Empty,
            };

            if (IsNullOrWhiteSpace(sourceJson))
            {
                result.Error = "Empty custom level payload.";
                return result;
            }

            Dictionary<string, object> root;
            try
            {
                root = Json.DeserializeObject(sourceJson) as Dictionary<string, object>;
            }
            catch (Exception ex)
            {
                result.Error = "Invalid JSON: " + ex.Message;
                return result;
            }

            if (root == null)
            {
                result.Error = "Custom level root must be a JSON object.";
                return result;
            }

            var hasCampaignSchema = GetBool(root, "hasCampaignSchema", false);
            if (hasCampaignSchema)
            {
                return CompileCampaignFidelity(root, forcedLevelId, streamingAssetsLevelsDir, result);
            }

            return CompileModularV2(root, forcedLevelId, result);
        }

        // =====================================================================
        // PATH A: FULL CAMPAIGN-FIDELITY v3 (.brlevel.json) COMPILER
        // Reproduces official SRO Level (mapdata.json) + client mission.json 1:1
        // =====================================================================

        private static CustomLevelCompileResult CompileCampaignFidelity(
            Dictionary<string, object> root,
            string forcedLevelId,
            string streamingAssetsLevelsDir,
            CustomLevelCompileResult result)
        {
            var warnings = new List<string>();
            var meta = GetDict(root, "metadata") ?? root;
            var rawId = !IsNullOrWhiteSpace(forcedLevelId) ? forcedLevelId : GetString(meta, "id");
            var levelId = SanitizeLevelId(rawId);
            if (IsNullOrWhiteSpace(levelId))
            {
                levelId = "lvl_" + Guid.NewGuid().ToString("N").Substring(0, 10);
            }

            var title = GetString(meta, "title");
            if (IsNullOrWhiteSpace(title)) title = levelId;
            if (title.Length > 80) title = title.Substring(0, 80);

            var description = GetString(meta, "description") ?? string.Empty;
            if (description.Length > 500) description = description.Substring(0, 500);

            var difficulty = ClampInt(GetInt(meta, "difficulty", 1), 1, 10);
            var lightingPreset = GetString(meta, "lightingPreset");
            if (IsNullOrWhiteSpace(lightingPreset)) lightingPreset = "NeonNight";

            var baseLevelPack = GetString(meta, "baseLevelPack") ?? string.Empty;
            var originalLevel = GetString(meta, "originalLevel") ?? baseLevelPack;
            var originalMission = GetString(meta, "originalMission") ?? string.Empty;

            var supportedModes = GetStringArray(meta, "supportedModes");
            if (supportedModes.Length == 0) supportedModes = new[] { "Coop", "Adversarial", "GM" };

            var gridDict = GetDict(root, "grid");
            if (gridDict == null)
            {
                result.Error = "Missing 'grid' definition.";
                return result;
            }

            var width = GetInt(gridDict, "width", 0);
            var height = GetInt(gridDict, "height", 0);
            var cellLength = GetFloat(gridDict, "cellLength", DefaultCellLength);
            if (cellLength <= 0.25f || cellLength > 10.0f) cellLength = DefaultCellLength;

            if (width < MinGridSize || width > MaxGridSize || height < MinGridSize || height > MaxGridSize)
            {
                result.Error = string.Format("Grid dimensions must be between {0}x{0} and {1}x{1}.", MinGridSize, MaxGridSize);
                return result;
            }

            var cellCount = width * height;
            var walkable = new bool[cellCount];
            var cover = new int[cellCount];
            var blocksLos = new bool[cellCount];
            var isVoid = new bool[cellCount];
            var floorTile = new string[cellCount];
            for (var i = 0; i < cellCount; i++)
            {
                walkable[i] = false;
                cover[i] = 0;
                blocksLos[i] = false;
                isVoid[i] = false;
                floorTile[i] = "floor_asphalt";
            }

            var rawCells = GetList(gridDict, "cells");
            if (rawCells != null)
            {
                if (rawCells.Count > cellCount)
                {
                    result.Error = string.Format("Too many grid cells ({0} > {1}).", rawCells.Count, cellCount);
                    return result;
                }
                for (var i = 0; i < rawCells.Count; i++)
                {
                    var cellObj = rawCells[i] as Dictionary<string, object>;
                    if (cellObj == null) continue;
                    var cx = cellObj.ContainsKey("x") ? GetInt(cellObj, "x", i % width) : (i % width);
                    var cy = cellObj.ContainsKey("y") ? GetInt(cellObj, "y", i / width) : (i / width);
                    if (cx < 0 || cx >= width || cy < 0 || cy >= height) continue;
                    var idx = cy * width + cx;
                    var ft = GetString(cellObj, "floorTileId");
                    if (!IsNullOrWhiteSpace(ft)) floorTile[idx] = ft.Trim();
                    var v = GetBool(cellObj, "void", false) || string.Equals(floorTile[idx], "void", StringComparison.OrdinalIgnoreCase);
                    isVoid[idx] = v;
                    walkable[idx] = v ? false : GetBool(cellObj, "walkable", false);
                    cover[idx] = v ? 0 : ParseCoverValue(cellObj.ContainsKey("cover") ? cellObj["cover"] : null);
                    blocksLos[idx] = v ? false : GetBool(cellObj, "blocksLos", false);
                }
            }

            var propsList = GetList(root, "props") ?? new ArrayList();
            if (propsList.Count > MaxProps)
            {
                result.Error = string.Format("Too many props ({0} > {1}).", propsList.Count, MaxProps);
                return result;
            }

            // Apply auto-cover/auto-blocking ONLY for props that explicitly enable it (imported interactive props have autoCover=0, autoBlockWalk=false)
            var sceneProps = new List<Dictionary<string, object>>();
            var mergedSpawns = new List<OrderedEntry>();
            var mergedDoors = new List<OrderedEntry>();
            var nextAutoSpawnOrder = 1000000;
            var nextAutoDoorOrder = 1000000;

            for (var i = 0; i < propsList.Count; i++)
            {
                var p = propsList[i] as Dictionary<string, object>;
                if (p == null) continue;
                var px = GetInt(p, "x", 0);
                var py = GetInt(p, "y", 0);
                var pKind = GetString(p, "kind") ?? "static_prop";
                var isInterProp = string.Equals(pKind, "interactive_prop", StringComparison.OrdinalIgnoreCase);

                if (!isInterProp && (px < 0 || px >= width || py < 0 || py >= height))
                {
                    continue;
                }

                var ac = isInterProp ? 0 : ParseCoverValue(p.ContainsKey("autoCover") ? p["autoCover"] : null);
                var abw = isInterProp ? false : GetBool(p, "autoBlockWalk", ac > 0);
                var abl = isInterProp ? false : GetBool(p, "autoBlockLos", ac >= 2);
                if (px >= 0 && px < width && py >= 0 && py < height)
                {
                    var idx = py * width + px;
                    if (!isVoid[idx])
                    {
                        if (ac > cover[idx]) cover[idx] = ac;
                        if (abw) walkable[idx] = false;
                        if (abl) blocksLos[idx] = true;
                    }
                }

                var scaleVal = GetFloat(p, "scale", 1.0f);
                if (scaleVal < 0.25f || scaleVal > 4.0f) scaleVal = 1.0f;
                sceneProps.Add(new Dictionary<string, object>
                {
                    { "assetId", (GetString(p, "assetId") ?? "ammo_crate").Trim() },
                    { "x", px },
                    { "y", py },
                    { "rotation", GetFloat(p, "rotation", 0.0f) },
                    { "scale", scaleVal },
                    { "yOffset", GetFloat(p, "yOffset", 0.0f) },
                    { "cover", ac },
                    { "blocksLos", abl },
                    { "isDoor", GetBool(p, "isDoor", false) },
                });

                if (isInterProp)
                {
                    var order = p.ContainsKey("spawnOrder") ? GetInt(p, "spawnOrder", nextAutoSpawnOrder) : nextAutoSpawnOrder++;
                    var fid = "Spawnpoint:CustomProp_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    var fguid = string.Format(CultureInfo.InvariantCulture, "custom-prop-{0}-{1}-{2}", i + 1, px, py);
                    mergedSpawns.Add(new OrderedEntry { Order = order, Data = SerializeCampaignSpawnDict(p, fid, fguid), Source = p });

                    var inDoors = GetBool(p, "inDoorsList", GetBool(p, "isDoor", false));
                    if (inDoors)
                    {
                        var dorder = p.ContainsKey("doorOrder") ? GetInt(p, "doorOrder", nextAutoDoorOrder) : nextAutoDoorOrder++;
                        mergedDoors.Add(new OrderedEntry { Order = dorder, Data = SerializeCampaignDoorDict(p, fid, fguid), Source = p });
                    }
                }
            }

            var spawnsList = GetList(root, "spawns") ?? new ArrayList();
            if (spawnsList.Count + mergedSpawns.Count > MaxCampaignSpawns)
            {
                result.Error = string.Format("Too many spawns ({0} > {1}).", spawnsList.Count + mergedSpawns.Count, MaxCampaignSpawns);
                return result;
            }
            for (var i = 0; i < spawnsList.Count; i++)
            {
                var sp = spawnsList[i] as Dictionary<string, object>;
                if (sp == null) continue;
                var px = GetInt(sp, "x", 0);
                var py = GetInt(sp, "y", 0);
                if (!sp.ContainsKey("spawnOrder") && (px < 0 || px >= width || py < 0 || py >= height))
                {
                    continue;
                }
                var order = sp.ContainsKey("spawnOrder") ? GetInt(sp, "spawnOrder", nextAutoSpawnOrder) : nextAutoSpawnOrder++;
                var fid = "Spawnpoint:Custom_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                var fguid = string.Format(CultureInfo.InvariantCulture, "custom-spawn-{0}-{1}-{2}", i + 1, px, py);
                mergedSpawns.Add(new OrderedEntry { Order = order, Data = SerializeCampaignSpawnDict(sp, fid, fguid), Source = sp });
            }

            mergedSpawns.Sort(CompareOrderedEntries);
            mergedDoors.Sort(CompareOrderedEntries);

            var hasAnyPlayerSpawn = false;
            for (var i = 0; i < mergedSpawns.Count; i++)
            {
                if (GetBool(mergedSpawns[i].Data, "player_spawn", false))
                {
                    hasAnyPlayerSpawn = true;
                    break;
                }
            }
            if (!hasAnyPlayerSpawn)
            {
                result.Error = "Custom level must have at least 1 player spawn point.";
                return result;
            }

            var wavesMap = GetDict(root, "waves") ?? new Dictionary<string, object>();
            var interactionsList = GetList(root, "interactions") ?? new ArrayList();
            var objCfg = GetDict(root, "objectives") ?? new Dictionary<string, object>();
            var teamsList = GetList(root, "teams") ?? new ArrayList();
            var catData = GetDict(root, "catalogData") ?? new Dictionary<string, object>();
            var formatFlags = GetDict(root, "campaignFormatFlags") ?? new Dictionary<string, object>();

            // Explicit collection bounds to prevent memory/CPU DoS amplification
            string boundsErr = ValidateCampaignCollectionCaps(gridDict, wavesMap, interactionsList, objCfg, teamsList, catData);
            if (!IsNullOrWhiteSpace(boundsErr))
            {
                result.Error = boundsErr;
                return result;
            }

            // 1. Build Official SRO Level object (mapdata.json)
            var baseLevel = TryLoadBaselineLevel(streamingAssetsLevelsDir, baseLevelPack, originalLevel);
            var officialLevel = BuildOfficialCampaignLevel(
                width,
                height,
                cellLength,
                walkable,
                cover,
                blocksLos,
                rawCells,
                teamsList,
                wavesMap,
                mergedSpawns,
                interactionsList,
                objCfg,
                baseLevel);

            string mapDataJson;
            try
            {
                mapDataJson = JsonFxSerializerProvider.Current.Serialize(officialLevel);
            }
            catch (Exception ex)
            {
                result.Error = "Failed to serialize server mapdata.json: " + ex.Message;
                return result;
            }

            // 2. Build 100% Identical Client mission.json
            var missionDict = BuildCampaignClientMissionJson(
                width,
                height,
                cellLength,
                walkable,
                cover,
                blocksLos,
                meta,
                gridDict,
                teamsList,
                wavesMap,
                mergedSpawns,
                mergedDoors,
                interactionsList,
                objCfg,
                catData,
                formatFlags);

            // 3. Build Client v2 scene.json
            var sceneDict = BuildClientSceneJsonV2(
                levelId,
                baseLevelPack,
                width,
                height,
                cellLength,
                walkable,
                cover,
                blocksLos,
                isVoid,
                floorTile,
                sceneProps,
                lightingPreset,
                objCfg);

            var missionJson = Json.Serialize(missionDict);
            var sceneJson = Json.Serialize(sceneDict);
            long combinedBytes = (long)Encoding.UTF8.GetByteCount(mapDataJson)
                + Encoding.UTF8.GetByteCount(missionJson)
                + Encoding.UTF8.GetByteCount(sceneJson);
            if (combinedBytes > MaxCompiledOutputBytes)
            {
                result.Error = string.Format("Compiled level output exceeds limit ({0} > {1} bytes).", combinedBytes, MaxCompiledOutputBytes);
                return result;
            }

            var brPackBytes = BuildBrPackZip(missionJson, sceneJson);
            var sha12 = ComputeSha12(brPackBytes);

            result.Ok = true;
            result.LevelId = levelId;
            result.Title = title;
            result.Description = description;
            result.Width = width;
            result.Height = height;
            result.Difficulty = difficulty;
            result.LightingPreset = lightingPreset;
            result.BaseLevelPack = baseLevelPack;
            result.OriginalLevel = originalLevel;
            result.OriginalMission = originalMission;
            result.SupportedModes = supportedModes;
            result.MapDataJson = mapDataJson;
            result.MissionJson = missionJson;
            result.SceneJson = sceneJson;
            result.BrPackBytes = brPackBytes;
            result.PackSha12 = sha12;
            result.Warnings = warnings.ToArray();
            return result;
        }

        private static string ValidateCampaignCollectionCaps(
            Dictionary<string, object> gridDict,
            Dictionary<string, object> wavesMap,
            ArrayList interactionsList,
            Dictionary<string, object> objCfg,
            ArrayList teamsList,
            Dictionary<string, object> catData)
        {
            if (teamsList.Count > MaxTeams) return string.Format("Too many teams ({0} > {1}).", teamsList.Count, MaxTeams);
            if (wavesMap.Count > MaxWaves) return string.Format("Too many waves/managers ({0} > {1}).", wavesMap.Count, MaxWaves);
            foreach (var kv in wavesMap)
            {
                var wd = kv.Value as Dictionary<string, object>;
                var grps = wd != null ? GetList(wd, "groups") : null;
                if (grps != null && grps.Count > MaxGroupsPerWave)
                    return string.Format("Too many spawn groups in wave '{0}' ({1} > {2}).", kv.Key, grps.Count, MaxGroupsPerWave);
            }
            if (interactionsList.Count > MaxInteractions) return string.Format("Too many interaction zones ({0} > {1}).", interactionsList.Count, MaxInteractions);
            for (var i = 0; i < interactionsList.Count; i++)
            {
                var iv = interactionsList[i] as Dictionary<string, object>;
                var area = iv != null ? GetList(iv, "area") : null;
                if (area != null && area.Count > MaxAreaCellsPerZone)
                    return string.Format("Interaction zone area too large ({0} > {1}).", area.Count, MaxAreaCellsPerZone);
            }
            var pois = GetList(objCfg, "pointsOfInterest");
            if (pois != null && pois.Count > MaxPois) return string.Format("Too many POIs ({0} > {1}).", pois.Count, MaxPois);
            var ticks = GetList(objCfg, "tickTriggers");
            if (ticks != null && ticks.Count > MaxTicks) return string.Format("Too many tick triggers ({0} > {1}).", ticks.Count, MaxTicks);
            var objTrigs = GetList(objCfg, "objectiveTriggers");
            if (objTrigs != null && objTrigs.Count > MaxObjectives) return string.Format("Too many objective triggers ({0} > {1}).", objTrigs.Count, MaxObjectives);
            var vcs = GetList(objCfg, "victoryConditions");
            if (vcs != null && vcs.Count > MaxVictoryConditions) return string.Format("Too many victory conditions ({0} > {1}).", vcs.Count, MaxVictoryConditions);
            var lockedVis = GetList(gridDict, "lockedVisibleCells");
            if (lockedVis != null && lockedVis.Count > MaxGridSize * MaxGridSize) return "Too many lockedVisibleCells.";
            var actTpls = GetDict(catData, "actorTemplates");
            if (actTpls != null && actTpls.Count > MaxCatalogEntries) return string.Format("Too many actor templates ({0} > {1}).", actTpls.Count, MaxCatalogEntries);
            var weapons = GetList(catData, "weapons");
            if (weapons != null && weapons.Count > MaxCatalogEntries) return string.Format("Too many weapons ({0} > {1}).", weapons.Count, MaxCatalogEntries);
            return null;
        }

        private static bool IsSafeSingleSegmentName(string candidate)
        {
            if (IsNullOrWhiteSpace(candidate) || candidate.Length > 64) return false;
            for (var i = 0; i < candidate.Length; i++)
            {
                var c = candidate[i];
                var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return !IsReservedWindowsDeviceName(candidate);
        }

        private static Level TryLoadBaselineLevel(string streamingAssetsLevelsDir, string baseLevelPack, string originalLevel)
        {
            if (IsNullOrWhiteSpace(streamingAssetsLevelsDir)) return null;
            var candidate = !IsNullOrWhiteSpace(baseLevelPack) ? baseLevelPack.Trim() : (originalLevel ?? string.Empty).Trim();
            if (!IsSafeSingleSegmentName(candidate)) return null;
            try
            {
                var rootFull = Path.GetFullPath(streamingAssetsLevelsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var mapPath = Path.GetFullPath(Path.Combine(Path.Combine(rootFull, candidate), "mapdata.json"));
                if (!mapPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                if (!File.Exists(mapPath)) return null;
                var serializer = new SceneObjectDataFileSerializer<Level>(JsonFxSerializerProvider.Current, new FileSystem());
                return serializer.LoadFromFile(mapPath);
            }
            catch
            {
                return null;
            }
        }

        private static Level BuildOfficialCampaignLevel(
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            ArrayList rawCells,
            ArrayList teamsList,
            Dictionary<string, object> wavesMap,
            List<OrderedEntry> mergedSpawns,
            ArrayList interactionsList,
            Dictionary<string, object> objCfg,
            Level baseLevel)
        {
            var cells = BuildOfficialCells(width, height, walkable, cover, blocksLos);
            // Apply explicit cell heights or inherit baseline heights when dimensions match
            if (baseLevel != null && baseLevel.Grid != null && baseLevel.Grid.Width == width && baseLevel.Grid.Height == height
                && baseLevel.Grid.Cells != null && baseLevel.Grid.Cells.Length == cells.Length)
            {
                for (var i = 0; i < cells.Length; i++)
                {
                    if (baseLevel.Grid.Cells[i] != null) cells[i].Height = baseLevel.Grid.Cells[i].Height;
                }
            }
            if (rawCells != null)
            {
                for (var i = 0; i < rawCells.Count; i++)
                {
                    var cellObj = rawCells[i] as Dictionary<string, object>;
                    if (cellObj == null || !cellObj.ContainsKey("height")) continue;
                    var cx = cellObj.ContainsKey("x") ? GetInt(cellObj, "x", i % width) : (i % width);
                    var cy = cellObj.ContainsKey("y") ? GetInt(cellObj, "y", i / width) : (i / width);
                    if (cx >= 0 && cx < width && cy >= 0 && cy < height)
                    {
                        cells[cy * width + cx].Height = GetFloat(cellObj, "height", 0.0f);
                    }
                }
            }

            // Index baseline entities (only used to fill server-only fields omitted by mission.json)
            var baseTeamsById = new Dictionary<int, TeamDefinition>();
            var baseMgrsByKey = new Dictionary<string, SpawnmanagerDefinition>(StringComparer.Ordinal);
            var baseSpawnsById = new Dictionary<int, SpawnpointDefinition>();
            var baseMvsByKey = new Dictionary<string, MovementTriggerDefinition>(StringComparer.Ordinal);
            var baseTicksById = new Dictionary<string, TickTriggerDefinition>(StringComparer.Ordinal);
            var baseScriptsById = new Dictionary<string, TriggerScriptItemDefinition>(StringComparer.Ordinal);
            if (baseLevel != null)
            {
                if (baseLevel.TeamDefinitions != null)
                {
                    for (var i = 0; i < baseLevel.TeamDefinitions.Length; i++)
                    {
                        if (baseLevel.TeamDefinitions[i] != null) baseTeamsById[baseLevel.TeamDefinitions[i].ID] = baseLevel.TeamDefinitions[i];
                    }
                }
                if (baseLevel.SpawnManagers != null)
                {
                    for (var i = 0; i < baseLevel.SpawnManagers.Length; i++)
                    {
                        var bm = baseLevel.SpawnManagers[i];
                        if (bm == null) continue;
                        var bkey = !IsNullOrWhiteSpace(bm.Id) ? bm.Id : ("SpawnManager:" + i.ToString(CultureInfo.InvariantCulture));
                        baseMgrsByKey[bkey] = bm;
                        if (bm.SpawngroupDefinitions != null)
                        {
                            for (var gi = 0; gi < bm.SpawngroupDefinitions.Length; gi++)
                            {
                                var bg = bm.SpawngroupDefinitions[gi];
                                if (bg == null || bg.SpawnpointDefinitions == null) continue;
                                for (var pi = 0; pi < bg.SpawnpointDefinitions.Length; pi++)
                                {
                                    var bp = bg.SpawnpointDefinitions[pi];
                                    if (bp != null) baseSpawnsById[bp.ID] = bp;
                                }
                            }
                        }
                    }
                }
                if (baseLevel.MovementTriggerDefinitions != null)
                {
                    for (var i = 0; i < baseLevel.MovementTriggerDefinitions.Length; i++)
                    {
                        var bmv = baseLevel.MovementTriggerDefinitions[i];
                        if (bmv != null)
                        {
                            var bmvKey = (bmv.Id ?? string.Empty) + "|" + bmv.Position.X.ToString(CultureInfo.InvariantCulture) + "," + bmv.Position.Y.ToString(CultureInfo.InvariantCulture);
                            baseMvsByKey[bmvKey] = bmv;
                        }
                    }
                }
                if (baseLevel.TickTriggerDefinitions != null)
                {
                    for (var i = 0; i < baseLevel.TickTriggerDefinitions.Length; i++)
                    {
                        var btk = baseLevel.TickTriggerDefinitions[i];
                        if (btk != null && !IsNullOrWhiteSpace(btk.Id)) baseTicksById[btk.Id] = btk;
                    }
                }
                if (baseLevel.TriggerScriptDefinitions != null)
                {
                    for (var i = 0; i < baseLevel.TriggerScriptDefinitions.Length; i++)
                    {
                        var bts = baseLevel.TriggerScriptDefinitions[i];
                        if (bts == null || bts.Items == null) continue;
                        for (var j = 0; j < bts.Items.Length; j++)
                        {
                            var bi = bts.Items[j];
                            if (bi != null && !IsNullOrWhiteSpace(bi.Id)) baseScriptsById[bi.Id] = bi;
                        }
                    }
                }
            }

            // Teams
            var teamDefs = new List<TeamDefinition>();
            for (var i = 0; i < teamsList.Count; i++)
            {
                var td = teamsList[i] as Dictionary<string, object>;
                if (td == null) continue;
                var tid = GetInt(td, "id", i);
                TeamDefinition baseTeam;
                baseTeamsById.TryGetValue(tid, out baseTeam);

                var aiCtrl = td.ContainsKey("ai_controlled")
                    ? GetBool(td, "ai_controlled", tid != 0)
                    : (baseTeam != null ? baseTeam.AIControlled : (tid != 0));
                var neutral = td.ContainsKey("neutral")
                    ? GetIntArray(td, "neutral")
                    : (baseTeam != null && baseTeam.NeutralTeams != null ? (int[])baseTeam.NeutralTeams.Clone() : new int[0]);
                var desc = td.ContainsKey("description")
                    ? (GetString(td, "description") ?? string.Empty)
                    : (baseTeam != null ? baseTeam.Description : null);

                teamDefs.Add(new TeamDefinition
                {
                    ID = tid,
                    Description = desc,
                    AIControlled = aiCtrl,
                    AlliedTeams = GetIntArray(td, "allies"),
                    HostileTeams = GetIntArray(td, "hostiles"),
                    NeutralTeams = neutral,
                    IgnoredTeams = GetIntArray(td, "ignored"),
                });
            }
            if (teamDefs.Count == 0)
            {
                teamDefs.Add(new TeamDefinition { ID = 0, AIControlled = false, AlliedTeams = new[] { 0 }, HostileTeams = new[] { 2 }, NeutralTeams = new int[0], IgnoredTeams = new int[0] });
                teamDefs.Add(new TeamDefinition { ID = 2, AIControlled = true, AlliedTeams = new[] { 2 }, HostileTeams = new[] { 0 }, NeutralTeams = new int[0], IgnoredTeams = new int[0] });
            }

            // SpawnManagers: preserve every manager from wavesMap + every implicit default manager referenced by spawns
            var spawnsByMgr = new Dictionary<string, List<OrderedEntry>>(StringComparer.Ordinal);
            var mgrOrder = new List<string>();
            for (var i = 0; i < mergedSpawns.Count; i++)
            {
                var mkey = GetString(mergedSpawns[i].Data, "manager") ?? string.Empty;
                if (IsNullOrWhiteSpace(mkey)) mkey = "SpawnManager:1";
                List<OrderedEntry> bucket;
                if (!spawnsByMgr.TryGetValue(mkey, out bucket))
                {
                    bucket = new List<OrderedEntry>();
                    spawnsByMgr[mkey] = bucket;
                    mgrOrder.Add(mkey);
                }
                bucket.Add(mergedSpawns[i]);
            }
            foreach (var wk in wavesMap.Keys)
            {
                if (!spawnsByMgr.ContainsKey(wk))
                {
                    spawnsByMgr[wk] = new List<OrderedEntry>();
                    mgrOrder.Add(wk);
                }
            }

            // Track used manager numeric IDs so synthetic "SpawnManager:<idx>" (0-based) maps back to exact 1-based ID = idx + 1
            var usedMgrIds = new HashSet<int>();
            var parsedMgrIds = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < mgrOrder.Count; i++)
            {
                var mk = mgrOrder[i];
                int explicitIdx;
                if (TryParsePrefixedInt(mk, "SpawnManager:", out explicitIdx))
                {
                    var oneBasedId = explicitIdx + 1;
                    parsedMgrIds[mk] = oneBasedId;
                    usedMgrIds.Add(oneBasedId);
                }
            }

            // Pre-scan all explicit Spawnpoint:<N> IDs so newly synthesized IDs never collide or bleed baseline data
            var usedSpIds = new HashSet<int>();
            var maxParsedSpId = 0;
            for (var i = 0; i < mergedSpawns.Count; i++)
            {
                int parsedSid;
                if (TryParsePrefixedInt(GetString(mergedSpawns[i].Data, "id") ?? string.Empty, "Spawnpoint:", out parsedSid))
                {
                    usedSpIds.Add(parsedSid);
                    if (parsedSid > maxParsedSpId) maxParsedSpId = parsedSid;
                }
            }

            var nextMgrId = 1;
            var nextSpId = maxParsedSpId + 1;
            var spawnManagers = new List<SpawnmanagerDefinition>();

            for (var mi = 0; mi < mgrOrder.Count; mi++)
            {
                var mkey = mgrOrder[mi];
                var mspawns = spawnsByMgr[mkey];
                var wdef = GetDict(wavesMap, mkey);
                SpawnmanagerDefinition baseMgr;
                baseMgrsByKey.TryGetValue(mkey, out baseMgr);

                int mgrNumericId;
                bool isSyntheticAnon = parsedMgrIds.TryGetValue(mkey, out mgrNumericId);
                if (!isSyntheticAnon)
                {
                    if (baseMgr != null && baseMgr.ID > 0 && !usedMgrIds.Contains(baseMgr.ID))
                    {
                        mgrNumericId = baseMgr.ID;
                        usedMgrIds.Add(mgrNumericId);
                    }
                    else
                    {
                        while (usedMgrIds.Contains(nextMgrId)) nextMgrId++;
                        mgrNumericId = nextMgrId++;
                        usedMgrIds.Add(mgrNumericId);
                    }
                }

                var mgrTeam = wdef != null
                    ? GetInt(wdef, "team", mspawns.Count > 0 ? GetInt(mspawns[0].Data, "team", 2) : 2)
                    : (baseMgr != null ? baseMgr.Team : (mspawns.Count > 0 ? GetInt(mspawns[0].Data, "team", 2) : 2));

                // Partition spawns into groups by group_idx
                var groupsByIdx = new SortedDictionary<int, List<SpawnpointDefinition>>();
                for (var si = 0; si < mspawns.Count; si++)
                {
                    var spData = mspawns[si].Data;
                    var spSrc = mspawns[si].Source;
                    var gidx = GetInt(spData, "group_idx", 0);
                    List<SpawnpointDefinition> glist;
                    if (!groupsByIdx.TryGetValue(gidx, out glist))
                    {
                        glist = new List<SpawnpointDefinition>();
                        groupsByIdx[gidx] = glist;
                    }
                    glist.Add(BuildOfficialSpawnpoint(spData, spSrc, baseSpawnsById, usedSpIds, ref nextSpId));
                }

                var rawGroups = wdef != null ? GetList(wdef, "groups") : null;
                var groupDefs = new List<SpawngroupDefinition>();

                if (rawGroups != null && rawGroups.Count > 0)
                {
                    for (var gi = 0; gi < rawGroups.Count; gi++)
                    {
                        var gd = rawGroups[gi] as Dictionary<string, object>;
                        var gidx = gd != null ? GetInt(gd, "index", gi) : gi;
                        var weight = gd != null ? Math.Max(1, (int)Math.Round(GetFloat(gd, "weight", 1.0f))) : 1;
                        var spawnActs = gd != null ? ParseActivityRefs(GetList(gd, "spawn_activities")) : new ActivityRef[0];
                        List<SpawnpointDefinition> pts;
                        groupsByIdx.TryGetValue(gidx, out pts);
                        groupDefs.Add(new SpawngroupDefinition
                        {
                            ID = mgrNumericId * 100 + gidx + 1,
                            Weight = weight,
                            SpawnActivities = spawnActs,
                            SpawnpointDefinitions = pts != null ? pts.ToArray() : new SpawnpointDefinition[0],
                        });
                    }
                    foreach (var gkv in groupsByIdx)
                    {
                        var found = false;
                        for (var gi = 0; gi < rawGroups.Count; gi++)
                        {
                            var gd = rawGroups[gi] as Dictionary<string, object>;
                            if (gd != null && GetInt(gd, "index", gi) == gkv.Key)
                            {
                                found = true;
                                break;
                            }
                        }
                        if (!found)
                        {
                            groupDefs.Add(new SpawngroupDefinition
                            {
                                ID = mgrNumericId * 100 + gkv.Key + 1,
                                Weight = 1,
                                SpawnActivities = new ActivityRef[0],
                                SpawnpointDefinitions = gkv.Value.ToArray(),
                            });
                        }
                    }
                }
                else if (groupsByIdx.Count > 0)
                {
                    foreach (var gkv in groupsByIdx)
                    {
                        groupDefs.Add(new SpawngroupDefinition
                        {
                            ID = mgrNumericId * 100 + gkv.Key + 1,
                            Weight = 1,
                            SpawnActivities = new ActivityRef[0],
                            SpawnpointDefinitions = gkv.Value.ToArray(),
                        });
                    }
                }
                else
                {
                    groupDefs.Add(new SpawngroupDefinition
                    {
                        ID = mgrNumericId * 100 + 1,
                        Weight = 1,
                        SpawnActivities = new ActivityRef[0],
                        SpawnpointDefinitions = new SpawnpointDefinition[0],
                    });
                }

                StatusValueThreshold threshold = null;
                if (wdef != null)
                {
                    var stDict = GetDict(wdef, "statusThreshold");
                    if (stDict != null)
                    {
                        threshold = new StatusValueThreshold
                        {
                            Id = GetULong(stDict, "id", 0UL),
                            Value = GetInt(stDict, "value", 0),
                            Comparison = ParseComparison(GetString(stDict, "comparison")),
                        };
                    }
                }
                else if (baseMgr != null)
                {
                    threshold = baseMgr.StatusValueThreshold;
                }

                spawnManagers.Add(new SpawnmanagerDefinition
                {
                    Id = isSyntheticAnon ? string.Empty : mkey,
                    ID = mgrNumericId,
                    Team = mgrTeam,
                    SuspendedOnStart = wdef != null ? GetBool(wdef, "suspended", false) : (baseMgr != null && baseMgr.SuspendedOnStart),
                    OneShotTrigger = wdef != null ? GetBool(wdef, "oneShot", true) : (baseMgr == null || baseMgr.OneShotTrigger),
                    SuspendOnReactivate = wdef != null ? GetBool(wdef, "suspendOnReactivate", false) : (baseMgr != null && baseMgr.SuspendOnReactivate),
                    Position = baseMgr != null ? baseMgr.Position : new SerializableIntVector2 { X = 0, Y = 0 },
                    TurnPhase = wdef != null ? ParseTurnPhase(GetString(wdef, "turnPhase")) : (baseMgr != null ? baseMgr.TurnPhase : TurnPhase.StartMission),
                    StatusValueThreshold = threshold,
                    Delay = wdef != null ? GetInt(wdef, "delay", 0) : (baseMgr != null ? baseMgr.Delay : 0),
                    InCombatAfterSpawn = wdef != null ? GetBool(wdef, "inCombat", false) : (baseMgr != null && baseMgr.InCombatAfterSpawn),
                    DeathActivities = wdef != null ? ParseActivityRefs(GetList(wdef, "deathActivities")) : (baseMgr != null && baseMgr.DeathActivities != null ? baseMgr.DeathActivities : new ActivityRef[0]),
                    SpawngroupDefinitions = groupDefs.ToArray(),
                });
            }

            // MovementTriggerDefinitions (interactions)
            var mvDefs = new List<MovementTriggerDefinition>();
            for (var i = 0; i < interactionsList.Count; i++)
            {
                var iv = interactionsList[i] as Dictionary<string, object>;
                if (iv == null) continue;
                var mvId = GetString(iv, "id") ?? string.Empty;
                var mvPos = ParseVec2(iv.ContainsKey("position") ? iv["position"] : null, 0, 0);
                MovementTriggerDefinition baseMv;
                baseMvsByKey.TryGetValue(mvId + "|" + mvPos.X.ToString(CultureInfo.InvariantCulture) + "," + mvPos.Y.ToString(CultureInfo.InvariantCulture), out baseMv);

                var includeSummons = iv.ContainsKey("allTeamMembersIncludeSummons")
                    ? GetBool(iv, "allTeamMembersIncludeSummons", false)
                    : (baseMv != null && baseMv.AllTeamMemberConstraintIncludeSummons);
                var mvSor = iv.ContainsKey("suspendOnReactivate")
                    ? GetBool(iv, "suspendOnReactivate", false)
                    : (baseMv != null && baseMv.SuspendOnReactivate);

                mvDefs.Add(new MovementTriggerDefinition
                {
                    Id = mvId,
                    MoodOMatDialog = baseMv != null ? (baseMv.MoodOMatDialog ?? string.Empty) : string.Empty,
                    GameObject = GetString(iv, "gameObject") ?? GetString(iv, "game_object") ?? string.Empty,
                    Position = mvPos,
                    TriggerArea = ParseVec2Array(GetList(iv, "area")),
                    Team = GetIntArray(iv, "team"),
                    TeamConstraint = GetBool(iv, "teamConstraint", GetBool(iv, "team_constraint", true)),
                    AllTeamMemberConstraint = GetBool(iv, "allTeamMembers", GetBool(iv, "all_team_members", false)),
                    AllTeamMemberConstraintIncludeSummons = includeSummons,
                    FireOnEachTile = GetBool(iv, "fireOnEachTile", GetBool(iv, "fire_on_each_tile", false)),
                    OneShotTrigger = GetBool(iv, "oneShot", GetBool(iv, "one_shot", true)),
                    SuspendedOnStart = GetBool(iv, "suspended", false),
                    SuspendOnReactivate = mvSor,
                    ActivationConditions = ParseStatusConditions(GetList(iv, "activationConditions") ?? GetList(iv, "activation_conditions")),
                    OnEnterActivities = ParseActivityRefs(GetList(iv, "onEnter") ?? GetList(iv, "on_enter")),
                    OnLeaveActivities = ParseActivityRefs(GetList(iv, "onLeave") ?? GetList(iv, "on_leave")),
                    OnStayActivities = ParseActivityRefs(GetList(iv, "onStay") ?? GetList(iv, "on_stay")),
                });
            }

            // PointOfInterestDefinitions
            var poiDefs = new List<PointOfInterestDefinition>();
            var rawPois = GetList(objCfg, "pointsOfInterest");
            if (rawPois != null)
            {
                for (var i = 0; i < rawPois.Count; i++)
                {
                    var p = rawPois[i] as Dictionary<string, object>;
                    if (p == null) continue;
                    poiDefs.Add(new PointOfInterestDefinition
                    {
                        Id = GetString(p, "Id") ?? string.Empty,
                        GameObject = GetString(p, "GameObject"),
                        Position = ParseVec2(p.ContainsKey("Position") ? p["Position"] : null, 0, 0),
                        TriggerArea = ParseVec2Array(GetList(p, "TriggerArea")),
                        Team = GetIntArray(p, "Team"),
                        Priority = ParsePoiPriority(GetString(p, "Priority")),
                        OneShotTrigger = GetBool(p, "OneShotTrigger", false),
                        SuspendedOnStart = GetBool(p, "SuspendedOnStart", false),
                        SuspendOnReactivate = GetBool(p, "SuspendOnReactivate", false),
                        ActivationConditions = ParseStatusConditions(GetList(p, "ActivationConditions")),
                    });
                }
            }

            // TickTriggerDefinitions
            var tickDefs = new List<TickTriggerDefinition>();
            var rawTicks = GetList(objCfg, "tickTriggers");
            if (rawTicks != null)
            {
                for (var i = 0; i < rawTicks.Count; i++)
                {
                    var tk = rawTicks[i] as Dictionary<string, object>;
                    if (tk == null) continue;
                    var tkId = GetString(tk, "id") ?? string.Empty;
                    TickTriggerDefinition baseTk;
                    baseTicksById.TryGetValue(tkId, out baseTk);
                    var susp = GetBool(tk, "suspended", false);
#pragma warning disable 612, 618
                    tickDefs.Add(new TickTriggerDefinition
                    {
                        Id = tkId,
                        SuspendedOnStart = susp,
                        OneShotTrigger = GetBool(tk, "one_shot", false),
                        SuspendOnReactivate = tk.ContainsKey("suspendOnReactivate")
                            ? GetBool(tk, "suspendOnReactivate", false)
                            : (baseTk != null && baseTk.SuspendOnReactivate),
                        Position = ParseVec2(tk.ContainsKey("position") ? tk["position"] : null, 0, 0),
                        ActivityId = GetInt(tk, "status_value_id", 0),
                        Delta = GetInt(tk, "delta", 0),
                        IsEnabled = baseTk != null ? baseTk.IsEnabled : !susp,
                    });
#pragma warning restore 612, 618
                }
            }

            // TriggerScriptDefinitions (objectives)
            var scriptDefs = new List<TriggerScriptDefinition>();
            var rawObjTrigs = GetList(objCfg, "objectiveTriggers");
            if (rawObjTrigs != null && rawObjTrigs.Count > 0)
            {
                var items = new List<TriggerScriptItemDefinition>();
                for (var i = 0; i < rawObjTrigs.Count; i++)
                {
                    var o = rawObjTrigs[i] as Dictionary<string, object>;
                    if (o == null) continue;
                    var oid = GetString(o, "id") ?? string.Empty;
                    TriggerScriptItemDefinition baseScript;
                    baseScriptsById.TryGetValue(oid, out baseScript);

                    var acts = ParseActivityRefs(GetList(o, "activities"));
                    TriggerActivityGroupDefinition[] groups;
                    if (baseScript != null && baseScript.Items != null && CountScriptActivities(baseScript.Items) == acts.Length)
                    {
                        // Preserve exact ParallelProcessing group boundaries when activity count matches baseline
                        var rebuilt = new TriggerActivityGroupDefinition[baseScript.Items.Length];
                        var offset = 0;
                        for (var gi = 0; gi < baseScript.Items.Length; gi++)
                        {
                            var cnt = baseScript.Items[gi] != null && baseScript.Items[gi].TriggerActivities != null
                                ? baseScript.Items[gi].TriggerActivities.Length
                                : 0;
                            var slice = new ActivityRef[cnt];
                            for (var k = 0; k < cnt; k++) slice[k] = acts[offset + k];
                            offset += cnt;
                            rebuilt[gi] = new TriggerActivityGroupDefinition
                            {
                                ParallelProcessing = baseScript.Items[gi] != null && baseScript.Items[gi].ParallelProcessing,
                                TriggerActivities = slice,
                            };
                        }
                        groups = rebuilt;
                    }
                    else
                    {
                        groups = acts.Length > 0
                            ? new[] { new TriggerActivityGroupDefinition { ParallelProcessing = false, TriggerActivities = acts } }
                            : new TriggerActivityGroupDefinition[0];
                    }

                    items.Add(new TriggerScriptItemDefinition
                    {
                        Id = oid,
                        SuspendedOnStart = GetBool(o, "suspended", false),
                        OneShotTrigger = GetBool(o, "one_shot", true),
                        SuspendOnReactivate = o.ContainsKey("suspendOnReactivate")
                            ? GetBool(o, "suspendOnReactivate", false)
                            : (baseScript != null && baseScript.SuspendOnReactivate),
                        Position = baseScript != null ? baseScript.Position : new SerializableIntVector2 { X = 0, Y = 0 },
                        TriggeredBy = ParseTriggerScriptConditionType(GetString(o, "triggered_by")),
                        Condition = new StatusValueCondition
                        {
                            StatusValue = GetInt(o, "status", 0),
                            Treshold = GetInt(o, "threshold", 0),
                            Comparison = ParseComparison(GetString(o, "comparison")),
                        },
                        Items = groups,
                    });
                }
                scriptDefs.Add(new TriggerScriptDefinition { Items = items.ToArray() });
            }

            // VictoryConditions
            var vcDefs = new List<TeamVictoryConditions>();
            var rawVcs = GetList(objCfg, "victoryConditions");
            if (rawVcs != null)
            {
                for (var i = 0; i < rawVcs.Count; i++)
                {
                    var vc = rawVcs[i] as Dictionary<string, object>;
                    if (vc == null) continue;
                    var rawSc = GetList(vc, "status_conditions");
                    var scList = new List<GameworldStatusValueVictoryCondition>();
                    if (rawSc != null)
                    {
                        for (var j = 0; j < rawSc.Count; j++)
                        {
                            var sc = rawSc[j] as Dictionary<string, object>;
                            if (sc == null) continue;
                            scList.Add(new GameworldStatusValueVictoryCondition
                            {
                                StatusValueId = GetULong(sc, "StatusValueId", 0UL),
                                Threshold = GetInt(sc, "Threshold", 0),
                                Comparer = ParseComparison(GetString(sc, "Comparer")),
                            });
                        }
                    }
                    vcDefs.Add(new TeamVictoryConditions
                    {
                        TeamId = GetInt(vc, "team_id", i),
                        WinsWhenAllOpponentsAreEliminated = GetBool(vc, "wins_when_all_opponents_eliminated", false),
                        GameworldStatusValueVictoryConditions = scList.ToArray(),
                    });
                }
            }

            return new Level
            {
                Grid = new Grid
                {
                    Width = width,
                    Height = height,
                    CellLength = cellLength,
                    Cells = cells,
                },
                TeamDefinitions = teamDefs.ToArray(),
                SpawnManagers = spawnManagers.ToArray(),
                VictoryConditions = vcDefs.ToArray(),
                MovementTriggerDefinitions = mvDefs.ToArray(),
                PointOfInterestDefinitions = poiDefs.ToArray(),
                TickTriggerDefinitions = tickDefs.ToArray(),
                TriggerScriptDefinitions = scriptDefs.ToArray(),
            };
        }

        private static int CountScriptActivities(TriggerActivityGroupDefinition[] groups)
        {
            if (groups == null) return 0;
            var total = 0;
            for (var i = 0; i < groups.Length; i++)
            {
                if (groups[i] != null && groups[i].TriggerActivities != null)
                {
                    total += groups[i].TriggerActivities.Length;
                }
            }
            return total;
        }

        private static SpawnpointDefinition BuildOfficialSpawnpoint(
            Dictionary<string, object> sp,
            Dictionary<string, object> spSrc,
            Dictionary<int, SpawnpointDefinition> baseSpawnsById,
            HashSet<int> usedSpIds,
            ref int nextSpId)
        {
            var rawId = GetString(sp, "id") ?? string.Empty;
            int parsedId;
            var hasExplicitId = TryParsePrefixedInt(rawId, "Spawnpoint:", out parsedId);
            if (!hasExplicitId)
            {
                while (usedSpIds != null && usedSpIds.Contains(nextSpId)) nextSpId++;
                parsedId = nextSpId++;
                if (usedSpIds != null) usedSpIds.Add(parsedId);
            }
            else if (parsedId >= nextSpId)
            {
                nextSpId = parsedId + 1;
            }

            // Only enrich from baseline when this spawnpoint carries an explicit original Spawnpoint:<N> ID
            SpawnpointDefinition baseSp = null;
            if (hasExplicitId && baseSpawnsById != null) baseSpawnsById.TryGetValue(parsedId, out baseSp);

            StatusValueCondition cond = null;
            var condDict = GetDict(sp, "condition");
            if (condDict != null)
            {
                cond = ParseStatusCondition(condDict);
            }

            var priority = (spSrc != null && spSrc.ContainsKey("priority"))
                ? GetInt(spSrc, "priority", 0)
                : (baseSp != null ? baseSp.Priority : 0);
            var ignoreOverride = (spSrc != null && spSrc.ContainsKey("ignoreOverrideSet"))
                ? GetBool(spSrc, "ignoreOverrideSet", false)
                : (baseSp != null && baseSp.IgnoreOverrideSet);
            var onSpawnActs = (spSrc != null && spSrc.ContainsKey("onSpawnActivities"))
                ? ParseActivityRefs(GetList(spSrc, "onSpawnActivities"))
                : (baseSp != null && baseSp.OnSpawnActivities != null ? baseSp.OnSpawnActivities : new ActivityRef[0]);

            return new SpawnpointDefinition
            {
                ID = parsedId,
                Priority = priority,
                Position = ParseVec2(sp.ContainsKey("position") ? sp["position"] : null, 0, 0),
                ViewDirection = ParseVec2(sp.ContainsKey("view") ? sp["view"] : null, 0, 1),
                Template = GetULong(sp, "template", 0UL),
                IsPlayerSpawn = GetBool(sp, "player_spawn", false),
                IsHenchmanSpawn = GetBool(sp, "henchman_spawn", false),
                IsRoleSpawn = GetBool(sp, "is_role_spawn", false),
                RoleName = GetString(sp, "role_name") ?? string.Empty,
                DifficultyOffset = GetInt(sp, "difficulty_offset", 0),
                UniqueGameObjectIdentifier = GetString(sp, "guid") ?? string.Empty,
                BlockedGridCells = ParseVec2Array(GetList(sp, "blocked_cells")),
                SpawnPointId = GetString(sp, "spawnpoint_id") ?? string.Empty,
                IsLieutenant = GetBool(sp, "is_lieutenant", false),
                InteractionObjectOverride = GetBool(sp, "interaction_object_override", false),
                InteractionSkillId = GetInt(sp, "interaction_skill", 90006),
                IgnoreOverrideSet = ignoreOverride,
                Condition = cond,
                DeathActivities = ParseActivityRefs(GetList(sp, "death_activities")),
                OnActivatedActivities = ParseActivityRefs(GetList(sp, "on_activate")),
                OnDeactivatedActivities = ParseActivityRefs(GetList(sp, "on_deactivate")),
                OnSpawnActivities = onSpawnActs,
                StatusValueDependentActivities = ParseStatusValueDependentActivities(GetList(sp, "status_activities")),
            };
        }

        private static Dictionary<string, object> BuildCampaignClientMissionJson(
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            Dictionary<string, object> meta,
            Dictionary<string, object> gridDict,
            ArrayList teamsList,
            Dictionary<string, object> wavesMap,
            List<OrderedEntry> mergedSpawns,
            List<OrderedEntry> mergedDoors,
            ArrayList interactionsList,
            Dictionary<string, object> objCfg,
            Dictionary<string, object> catData,
            Dictionary<string, object> formatFlags)
        {
            var cellsOut = BuildCompactCellsList(width, height, walkable, cover, blocksLos);

            var spawnsOut = new List<object>(mergedSpawns.Count);
            for (var i = 0; i < mergedSpawns.Count; i++) spawnsOut.Add(mergedSpawns[i].Data);

            var doorsOut = new List<object>(mergedDoors.Count);
            for (var i = 0; i < mergedDoors.Count; i++) doorsOut.Add(mergedDoors[i].Data);

            var spawnManagersOut = new Dictionary<string, object>();
            foreach (var kvp in wavesMap)
            {
                var wd = kvp.Value as Dictionary<string, object>;
                if (wd == null) continue;
                var groupsList = GetList(wd, "groups");
                var groupsArr = groupsList != null
                    ? groupsList.ToArray()
                    : new object[] { new Dictionary<string, object> { { "index", 0 }, { "weight", 1.0 }, { "spawn_activities", new object[0] }, { "death_activities", new object[0] } } };
                spawnManagersOut[kvp.Key] = new Dictionary<string, object>
                {
                    { "death_activities", (GetList(wd, "deathActivities") ?? new ArrayList()).ToArray() },
                    { "delay", GetInt(wd, "delay", 0) },
                    { "groups", groupsArr },
                    { "in_combat_after_spawn", GetBool(wd, "inCombat", false) },
                    { "one_shot", GetBool(wd, "oneShot", true) },
                    { "spawn_activities", (GetList(wd, "spawnActivities") ?? new ArrayList()).ToArray() },
                    { "status_threshold", wd.ContainsKey("statusThreshold") ? wd["statusThreshold"] : null },
                    { "suspend_on_reactivate", GetBool(wd, "suspendOnReactivate", false) },
                    { "suspended", GetBool(wd, "suspended", false) },
                    { "team", GetInt(wd, "team", 2) },
                    { "turn_phase", GetString(wd, "turnPhase") ?? "StartMission" },
                };
            }

            var intsOut = new List<object>(interactionsList.Count);
            for (var i = 0; i < interactionsList.Count; i++)
            {
                var iv = interactionsList[i] as Dictionary<string, object>;
                if (iv == null) continue;
                var hasExt = GetBool(iv, "hasExtendedInteractionFields", true);
                var iOut = new Dictionary<string, object>
                {
                    { "area", (GetList(iv, "area") ?? new ArrayList()).ToArray() },
                    { "game_object", GetString(iv, "gameObject") ?? string.Empty },
                    { "id", GetString(iv, "id") ?? string.Empty },
                    { "on_enter", (GetList(iv, "onEnter") ?? new ArrayList()).ToArray() },
                    { "on_leave", (GetList(iv, "onLeave") ?? new ArrayList()).ToArray() },
                    { "one_shot", GetBool(iv, "oneShot", true) },
                    { "position", (GetList(iv, "position") ?? new ArrayList(new object[] { 0, 0 })).ToArray() },
                    { "suspended", GetBool(iv, "suspended", false) },
                    { "team", (GetList(iv, "team") ?? new ArrayList(new object[] { 0 })).ToArray() },
                };
                if (hasExt)
                {
                    iOut["activation_conditions"] = (GetList(iv, "activationConditions") ?? new ArrayList()).ToArray();
                    iOut["all_team_members"] = GetBool(iv, "allTeamMembers", false);
                    iOut["fire_on_each_tile"] = GetBool(iv, "fireOnEachTile", false);
                    iOut["on_stay"] = (GetList(iv, "onStay") ?? new ArrayList()).ToArray();
                    iOut["team_constraint"] = GetBool(iv, "teamConstraint", true);
                }
                intsOut.Add(iOut);
            }

            var objsOut = new List<object>();
            var rawObjTrigs = GetList(objCfg, "objectiveTriggers");
            if (rawObjTrigs != null)
            {
                for (var i = 0; i < rawObjTrigs.Count; i++)
                {
                    var od = rawObjTrigs[i] as Dictionary<string, object>;
                    if (od == null) continue;
                    var oOut = new Dictionary<string, object>
                    {
                        { "activities", (GetList(od, "activities") ?? new ArrayList()).ToArray() },
                        { "comparison", GetString(od, "comparison") ?? "GreaterOrEqual" },
                        { "id", GetString(od, "id") ?? string.Empty },
                        { "one_shot", GetBool(od, "one_shot", true) },
                        { "status", GetInt(od, "status", 0) },
                        { "suspended", GetBool(od, "suspended", false) },
                        { "threshold", GetInt(od, "threshold", 0) },
                    };
                    if (GetBool(od, "hasTriggeredBy", true))
                    {
                        oOut["triggered_by"] = GetString(od, "triggered_by") ?? "StatusValue";
                    }
                    objsOut.Add(oOut);
                }
            }

            var cellLenOut = Math.Abs(cellLength - Math.Round(cellLength)) < 0.0001
                ? (object)(int)Math.Round(cellLength)
                : (object)cellLength;

            var moveCosts = GetDict(gridDict, "movementCosts") ?? new Dictionary<string, object>
            {
                { "default_attack", 1 }, { "interaction", 1 }, { "sprint", 2 }, { "walk", 1 },
            };
            var turnSkills = GetDict(gridDict, "turnSkills") ?? new Dictionary<string, object>
            {
                { "end_actor", 99996 }, { "end_team", 99997 },
            };

            var missionOut = new Dictionary<string, object>
            {
                { "actor_templates", GetDict(catData, "actorTemplates") ?? new Dictionary<string, object>() },
                { "cell_length", cellLenOut },
                { "cells", cellsOut.ToArray() },
                { "height", height },
                { "interactions", intsOut.ToArray() },
                { "locked_visible_cells", (GetList(gridDict, "lockedVisibleCells") ?? new ArrayList()).ToArray() },
                { "movement_costs", moveCosts },
                { "objectives", objsOut.ToArray() },
                { "schema_version", GetInt(meta, "missionSchemaVersion", 1) },
                { "source", meta.ContainsKey("source") ? meta["source"] : string.Empty },
                { "spawn_managers", spawnManagersOut },
                { "spawns", spawnsOut.ToArray() },
                { "teams", teamsList.ToArray() },
                { "turn_skills", turnSkills },
                { "victory_conditions", (GetList(objCfg, "victoryConditions") ?? new ArrayList()).ToArray() },
                { "weapons", (GetList(catData, "weapons") ?? new ArrayList()).ToArray() },
                { "width", width },
            };

            if (GetBool(formatFlags, "hasDoorsField", true))
            {
                missionOut["doors"] = doorsOut.ToArray();
            }
            if (GetBool(formatFlags, "hasLevelField", true))
            {
                missionOut["level"] = GetString(meta, "originalLevel") ?? GetString(meta, "baseLevelPack") ?? "custom";
            }
            if (GetBool(formatFlags, "hasPoisField", true))
            {
                missionOut["points_of_interest"] = (GetList(objCfg, "pointsOfInterest") ?? new ArrayList()).ToArray();
            }
            if (GetBool(formatFlags, "hasTicksField", true))
            {
                missionOut["tick_triggers"] = (GetList(objCfg, "tickTriggers") ?? new ArrayList()).ToArray();
            }

            return missionOut;
        }

        private static Dictionary<string, object> SerializeCampaignSpawnDict(Dictionary<string, object> item, string fallbackId, string fallbackGuid)
        {
            var hasExt = GetBool(item, "hasExtendedSpawnFields", true);
            var px = GetInt(item, "x", 0);
            var py = GetInt(item, "y", 0);
            var viewList = GetList(item, "view");
            object[] viewArr;
            if (viewList != null && viewList.Count >= 2)
            {
                viewArr = new object[] { ConvertToInt(viewList[0], 0), ConvertToInt(viewList[1], 1) };
            }
            else
            {
                viewArr = new object[] { GetInt(item, "facingX", 0), GetInt(item, "facingY", 1) };
            }

            var kindStr = GetString(item, "kind") ?? string.Empty;
            var isP = GetBool(item, "playerSpawn", string.Equals(kindStr, "player", StringComparison.OrdinalIgnoreCase) || string.Equals(kindStr, "henchman", StringComparison.OrdinalIgnoreCase));
            var isH = GetBool(item, "henchmanSpawn", string.Equals(kindStr, "henchman", StringComparison.OrdinalIgnoreCase));
            var teamId = item.ContainsKey("team") ? GetInt(item, "team", isP ? 0 : 2) : GetInt(item, "teamId", isP ? 0 : 2);
            var mgr = GetString(item, "manager") ?? GetString(item, "encounterGroup") ?? (isP ? "CustomPlayerSpawnManager" : "Wave1");

            var spOut = new Dictionary<string, object>
            {
                { "blocked_cells", (GetList(item, "blockedCells") ?? new ArrayList()).ToArray() },
                { "guid", GetString(item, "guid") ?? fallbackGuid },
                { "id", GetString(item, "spawnId") ?? fallbackId },
                { "interaction_object_override", GetBool(item, "interactionObjectOverride", false) },
                { "interaction_skill", GetInt(item, "interactionSkill", 90006) },
                { "manager", mgr },
                { "on_activate", (GetList(item, "onActivate") ?? new ArrayList()).ToArray() },
                { "on_deactivate", (GetList(item, "onDeactivate") ?? new ArrayList()).ToArray() },
                { "player_spawn", isP },
                { "position", new object[] { px, py } },
                { "spawnpoint_id", GetString(item, "spawnpointId") ?? string.Empty },
                { "status_activities", (GetList(item, "statusActivities") ?? new ArrayList()).ToArray() },
                { "suspended", GetBool(item, "suspended", false) },
                { "team", teamId },
                { "template", (long)GetULong(item, "templateId", 0UL) },
                { "view", viewArr },
            };

            if (hasExt)
            {
                var tmplVal = GetULong(item, "templateId", 0UL);
                var roleStr = GetString(item, "roleName") ?? string.Empty;
                var inferRole = !isP && !isH && !string.Equals(kindStr, "interactive_prop", StringComparison.OrdinalIgnoreCase)
                    && tmplVal == 0UL && !IsNullOrWhiteSpace(roleStr);
                spOut["condition"] = item.ContainsKey("condition") ? item["condition"] : null;
                spOut["death_activities"] = (GetList(item, "deathActivities") ?? new ArrayList()).ToArray();
                spOut["difficulty_offset"] = GetInt(item, "difficultyOffset", 0);
                spOut["group_idx"] = GetInt(item, "groupIdx", 0);
                spOut["henchman_spawn"] = isH;
                spOut["is_lieutenant"] = GetBool(item, "isLieutenant", false);
                spOut["is_role_spawn"] = item.ContainsKey("isRoleSpawn") ? GetBool(item, "isRoleSpawn", inferRole) : inferRole;
                spOut["role_name"] = roleStr;
            }
            return spOut;
        }

        private static Dictionary<string, object> SerializeCampaignDoorDict(Dictionary<string, object> item, string fallbackId, string fallbackGuid)
        {
            var px = GetInt(item, "x", 0);
            var py = GetInt(item, "y", 0);
            var blocked = GetList(item, "blockedCells");
            return new Dictionary<string, object>
            {
                { "blocked_cells", blocked != null ? blocked.ToArray() : new object[] { new object[] { px, py } } },
                { "guid", GetString(item, "guid") ?? fallbackGuid },
                { "id", GetString(item, "spawnId") ?? fallbackId },
                { "interaction_object_override", GetBool(item, "interactionObjectOverride", false) },
                { "interaction_skill", GetInt(item, "interactionSkill", 90006) },
                { "is_door", GetBool(item, "isDoor", true) },
                { "manager", GetString(item, "manager") ?? "SPAWN:Doors" },
                { "position", new object[] { px, py } },
                { "spawnpoint_id", GetString(item, "spawnpointId") ?? string.Empty },
                { "team", GetInt(item, "team", 2) },
                { "template", (long)GetULong(item, "templateId", 721602UL) },
            };
        }

        // =====================================================================
        // PATH B: MODULAR v1/v2 CUSTOM LEVEL COMPILER (Scratch-Built Levels)
        // Supports all 5 editor layers including waves, triggers, & objectives!
        // =====================================================================

        private static CustomLevelCompileResult CompileModularV2(
            Dictionary<string, object> root,
            string forcedLevelId,
            CustomLevelCompileResult result)
        {
            var warnings = new List<string>();
            var meta = GetDict(root, "metadata") ?? root;
            var rawId = !IsNullOrWhiteSpace(forcedLevelId) ? forcedLevelId : GetString(meta, "id");
            var levelId = SanitizeLevelId(rawId);
            if (IsNullOrWhiteSpace(levelId))
            {
                levelId = "lvl_" + Guid.NewGuid().ToString("N").Substring(0, 10);
            }

            var title = GetString(meta, "title");
            if (IsNullOrWhiteSpace(title)) title = levelId;
            if (title.Length > 80) title = title.Substring(0, 80);

            var description = GetString(meta, "description") ?? string.Empty;
            if (description.Length > 500) description = description.Substring(0, 500);

            var difficulty = ClampInt(GetInt(meta, "difficulty", 1), 1, 10);
            var lightingPreset = GetString(meta, "lightingPreset");
            if (IsNullOrWhiteSpace(lightingPreset)) lightingPreset = "NeonNight";

            var supportedModes = GetStringArray(meta, "supportedModes");
            if (supportedModes.Length == 0) supportedModes = new[] { "Coop", "Adversarial", "GM" };

            var gridDict = GetDict(root, "grid");
            if (gridDict == null)
            {
                result.Error = "Missing 'grid' definition.";
                return result;
            }

            var width = GetInt(gridDict, "width", 0);
            var height = GetInt(gridDict, "height", 0);
            var cellLength = GetFloat(gridDict, "cellLength", DefaultCellLength);
            if (cellLength <= 0.25f || cellLength > 10.0f) cellLength = DefaultCellLength;

            if (width < MinGridSize || width > MaxGridSize || height < MinGridSize || height > MaxGridSize)
            {
                result.Error = string.Format("Grid dimensions must be between {0}x{0} and {1}x{1}.", MinGridSize, MaxGridSize);
                return result;
            }

            var cellCount = width * height;
            var walkable = new bool[cellCount];
            var cover = new int[cellCount];
            var blocksLos = new bool[cellCount];
            var isVoid = new bool[cellCount];
            var floorTile = new string[cellCount];
            for (var i = 0; i < cellCount; i++)
            {
                walkable[i] = true;
                cover[i] = 0;
                blocksLos[i] = false;
                isVoid[i] = false;
                floorTile[i] = "floor_asphalt";
            }

            var rawCells = GetList(gridDict, "cells");
            if (rawCells != null)
            {
                if (rawCells.Count > cellCount)
                {
                    result.Error = string.Format("Too many grid cells ({0} > {1}).", rawCells.Count, cellCount);
                    return result;
                }
                for (var i = 0; i < rawCells.Count; i++)
                {
                    var cellObj = rawCells[i] as Dictionary<string, object>;
                    if (cellObj == null) continue;
                    var cx = cellObj.ContainsKey("x") ? GetInt(cellObj, "x", i % width) : (i % width);
                    var cy = cellObj.ContainsKey("y") ? GetInt(cellObj, "y", i / width) : (i / width);
                    if (cx < 0 || cx >= width || cy < 0 || cy >= height) continue;
                    var idx = cy * width + cx;
                    var ft = GetString(cellObj, "floorTileId");
                    if (!IsNullOrWhiteSpace(ft)) floorTile[idx] = ft.Trim();
                    var v = GetBool(cellObj, "void", false) || string.Equals(floorTile[idx], "void", StringComparison.OrdinalIgnoreCase);
                    isVoid[idx] = v;
                    if (v)
                    {
                        walkable[idx] = false;
                        cover[idx] = 0;
                        blocksLos[idx] = false;
                    }
                    else
                    {
                        if (cellObj.ContainsKey("walkable")) walkable[idx] = GetBool(cellObj, "walkable", true);
                        if (cellObj.ContainsKey("cover")) cover[idx] = ParseCoverValue(cellObj["cover"]);
                        if (cellObj.ContainsKey("blocksLos")) blocksLos[idx] = GetBool(cellObj, "blocksLos", false);
                    }
                }
            }

            var propsList = GetList(root, "props") ?? new ArrayList();
            if (propsList.Count > MaxProps)
            {
                result.Error = string.Format("Too many props ({0} > {1}).", propsList.Count, MaxProps);
                return result;
            }

            var sanitizedProps = new List<Dictionary<string, object>>();
            var interactiveProps = new List<Dictionary<string, object>>();
            for (var i = 0; i < propsList.Count; i++)
            {
                var p = propsList[i] as Dictionary<string, object>;
                if (p == null) continue;
                var assetId = GetString(p, "assetId");
                if (IsNullOrWhiteSpace(assetId)) continue;
                var px = GetInt(p, "x", 0);
                var py = GetInt(p, "y", 0);
                if (px < 0 || px >= width || py < 0 || py >= height) continue;

                var rot = GetFloat(p, "rotation", 0.0f);
                var scale = GetFloat(p, "scale", 1.0f);
                if (scale < 0.25f || scale > 4.0f) scale = 1.0f;

                var isInterProp = string.Equals(GetString(p, "kind"), "interactive_prop", StringComparison.OrdinalIgnoreCase);
                var autoCover = isInterProp ? 0 : ParseCoverValue(p.ContainsKey("autoCover") ? p["autoCover"] : null);
                var autoBlockWalk = isInterProp ? false : GetBool(p, "autoBlockWalk", autoCover > 0);
                var autoBlockLos = isInterProp ? false : GetBool(p, "autoBlockLos", autoCover >= 2);
                var idx = py * width + px;
                if (!isVoid[idx])
                {
                    if (autoCover > cover[idx]) cover[idx] = autoCover;
                    if (autoBlockWalk) walkable[idx] = false;
                    if (autoBlockLos) blocksLos[idx] = true;
                }

                sanitizedProps.Add(new Dictionary<string, object>
                {
                    { "assetId", assetId.Trim() },
                    { "x", px },
                    { "y", py },
                    { "rotation", rot },
                    { "scale", scale },
                    { "yOffset", GetFloat(p, "yOffset", 0.0f) },
                    { "cover", autoCover },
                    { "blocksLos", autoBlockLos },
                    { "isDoor", GetBool(p, "isDoor", false) },
                });

                if (isInterProp)
                {
                    var ipCopy = CloneDict(p);
                    ipCopy["assetId"] = assetId.Trim();
                    ipCopy["x"] = px;
                    ipCopy["y"] = py;
                    interactiveProps.Add(ipCopy);
                }
            }

            var rawSpawns = GetList(root, "spawns") ?? new ArrayList();
            var playerSpawns = new List<Dictionary<string, object>>();
            var enemySpawns = new List<Dictionary<string, object>>();

            for (var i = 0; i < rawSpawns.Count; i++)
            {
                var sp = rawSpawns[i] as Dictionary<string, object>;
                if (sp == null) continue;
                var sx = GetInt(sp, "x", -1);
                var sy = GetInt(sp, "y", -1);
                if (sx < 0 || sx >= width || sy < 0 || sy >= height) continue;

                if (!walkable[sy * width + sx])
                {
                    warnings.Add(string.Format("Spawn at ({0},{1}) is on a blocked tile; forcing walkable.", sx, sy));
                    walkable[sy * width + sx] = true;
                    isVoid[sy * width + sx] = false;
                }

                var kind = (GetString(sp, "kind") ?? "enemy").Trim().ToLowerInvariant();
                var fx = GetInt(sp, "facingX", 0);
                var fy = GetInt(sp, "facingY", 1);
                if (fx == 0 && fy == 0) fy = 1;

                if (kind == "player" || kind == "henchman")
                {
                    if (playerSpawns.Count >= MaxPlayerSpawns)
                    {
                        warnings.Add(string.Format("Player spawn cap ({0}) reached; extra spawns ignored.", MaxPlayerSpawns));
                        continue;
                    }
                    playerSpawns.Add(new Dictionary<string, object>
                    {
                        { "x", sx },
                        { "y", sy },
                        { "facingX", fx },
                        { "facingY", fy },
                        { "isPlayer", kind == "player" },
                        { "isHenchman", kind == "henchman" },
                    });
                }
                else
                {
                    if (enemySpawns.Count >= MaxEnemySpawns)
                    {
                        warnings.Add(string.Format("Enemy spawn cap ({0}) reached; extra spawns ignored.", MaxEnemySpawns));
                        continue;
                    }

                    var teamId = GetInt(sp, "teamId", 2);
                    if (teamId <= 0) teamId = 2;
                    var templateId = GetULong(sp, "templateId", 0UL);
                    var roleName = GetString(sp, "roleName") ?? "Grunt";
                    var encounterGroup = GetString(sp, "encounterGroup") ?? "Wave1";

                    enemySpawns.Add(new Dictionary<string, object>
                    {
                        { "x", sx },
                        { "y", sy },
                        { "facingX", fx },
                        { "facingY", fy },
                        { "teamId", teamId },
                        { "templateId", templateId },
                        { "roleName", roleName },
                        { "encounterGroup", encounterGroup },
                        { "isLieutenant", GetBool(sp, "isLieutenant", string.Equals(roleName, "Boss", StringComparison.OrdinalIgnoreCase)) },
                        { "inCombat", GetBool(sp, "inCombat", false) },
                    });
                }
            }

            if (playerSpawns.Count == 0)
            {
                result.Error = "Custom level must have at least 1 player spawn point.";
                return result;
            }

            var occupiedSpawnCells = new HashSet<int>();
            for (var i = 0; i < playerSpawns.Count; i++)
            {
                occupiedSpawnCells.Add(GetInt(playerSpawns[i], "y", 0) * width + GetInt(playerSpawns[i], "x", 0));
            }
            if (playerSpawns.Count < 4)
            {
                var anchorX = GetInt(playerSpawns[0], "x", 1);
                var anchorY = GetInt(playerSpawns[0], "y", 1);
                for (var radius = 1; radius <= 4 && playerSpawns.Count < 4; radius++)
                {
                    for (var dy = -radius; dy <= radius && playerSpawns.Count < 4; dy++)
                    {
                        for (var dx = -radius; dx <= radius && playerSpawns.Count < 4; dx++)
                        {
                            var nx = anchorX + dx;
                            var ny = anchorY + dy;
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                            var nidx = ny * width + nx;
                            if (!walkable[nidx] || occupiedSpawnCells.Contains(nidx)) continue;
                            occupiedSpawnCells.Add(nidx);
                            playerSpawns.Add(new Dictionary<string, object>
                            {
                                { "x", nx },
                                { "y", ny },
                                { "facingX", 0 },
                                { "facingY", 1 },
                                { "isPlayer", true },
                                { "isHenchman", true },
                            });
                        }
                    }
                }
            }

            var reachabilityVisited = ComputeReachableFrom(
                GetInt(playerSpawns[0], "x", 0),
                GetInt(playerSpawns[0], "y", 0),
                width,
                height,
                walkable);

            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var ex = GetInt(enemySpawns[i], "x", 0);
                var ey = GetInt(enemySpawns[i], "y", 0);
                if (!reachabilityVisited[ey * width + ex])
                {
                    warnings.Add(string.Format("Enemy spawn #{0} at ({1},{2}) is not reachable from player spawn.", i + 1, ex, ey));
                }
            }

            var wavesMap = GetDict(root, "waves") ?? new Dictionary<string, object>();
            var objCfg = GetDict(root, "objectives") ?? new Dictionary<string, object>();

            var level = BuildOfficialModularLevel(width, height, cellLength, walkable, cover, blocksLos, playerSpawns, enemySpawns, interactiveProps, wavesMap, objCfg);
            string mapDataJson;
            try
            {
                mapDataJson = JsonFxSerializerProvider.Current.Serialize(level);
            }
            catch (Exception ex)
            {
                result.Error = "Failed to serialize server mapdata.json: " + ex.Message;
                return result;
            }

            var missionDict = BuildModularClientMissionJson(levelId, title, width, height, cellLength, walkable, cover, blocksLos, playerSpawns, enemySpawns, interactiveProps, wavesMap, objCfg);
            var sceneDict = BuildClientSceneJsonV2(levelId, string.Empty, width, height, cellLength, walkable, cover, blocksLos, isVoid, floorTile, sanitizedProps, lightingPreset, objCfg);

            var missionJson = Json.Serialize(missionDict);
            var sceneJson = Json.Serialize(sceneDict);
            long combinedBytes = (long)Encoding.UTF8.GetByteCount(mapDataJson)
                + Encoding.UTF8.GetByteCount(missionJson)
                + Encoding.UTF8.GetByteCount(sceneJson);
            if (combinedBytes > MaxCompiledOutputBytes)
            {
                result.Error = string.Format("Compiled level output exceeds limit ({0} > {1} bytes).", combinedBytes, MaxCompiledOutputBytes);
                return result;
            }
            var brPackBytes = BuildBrPackZip(missionJson, sceneJson);
            var sha12 = ComputeSha12(brPackBytes);

            result.Ok = true;
            result.LevelId = levelId;
            result.Title = title;
            result.Description = description;
            result.Width = width;
            result.Height = height;
            result.Difficulty = difficulty;
            result.LightingPreset = lightingPreset;
            result.BaseLevelPack = string.Empty;
            result.OriginalLevel = string.Empty;
            result.OriginalMission = string.Empty;
            result.SupportedModes = supportedModes;
            result.MapDataJson = mapDataJson;
            result.MissionJson = missionJson;
            result.SceneJson = sceneJson;
            result.BrPackBytes = brPackBytes;
            result.PackSha12 = sha12;
            result.Warnings = warnings.ToArray();
            return result;
        }

        private static Level BuildOfficialModularLevel(
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            List<Dictionary<string, object>> playerSpawns,
            List<Dictionary<string, object>> enemySpawns,
            List<Dictionary<string, object>> interactiveProps,
            Dictionary<string, object> wavesMap,
            Dictionary<string, object> objCfg)
        {
            var cells = BuildOfficialCells(width, height, walkable, cover, blocksLos);
            var victoryMode = GetString(objCfg, "victoryMode") ?? "eliminate_all";
            var requireAllExtract = GetBool(objCfg, "requireAllRunners", true);
            var surviveRounds = ClampInt(GetInt(objCfg, "surviveRounds", 5), 2, 20);
            var extractionCells = GetList(objCfg, "extractionCells") ?? new ArrayList();
            var objNodes = GetList(objCfg, "objectiveNodes") ?? new ArrayList();

            var hostileTeamIds = new List<int> { 2 };
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var tid = GetInt(enemySpawns[i], "teamId", 2);
                if (tid > 0 && !hostileTeamIds.Contains(tid)) hostileTeamIds.Add(tid);
            }

            var teamDefs = new List<TeamDefinition>();
            teamDefs.Add(new TeamDefinition
            {
                ID = 0,
                Description = "Runners",
                AIControlled = false,
                AlliedTeams = new[] { 0, 1 },
                HostileTeams = hostileTeamIds.ToArray(),
                NeutralTeams = new int[0],
                IgnoredTeams = new int[0],
            });
            for (var i = 0; i < hostileTeamIds.Count; i++)
            {
                var tid = hostileTeamIds[i];
                var allies = new List<int> { tid };
                for (var j = 0; j < hostileTeamIds.Count; j++)
                {
                    if (hostileTeamIds[j] != tid) allies.Add(hostileTeamIds[j]);
                }
                teamDefs.Add(new TeamDefinition
                {
                    ID = tid,
                    Description = tid == 2 ? "Hostiles" : ("Hostiles_" + tid.ToString(CultureInfo.InvariantCulture)),
                    AIControlled = true,
                    AlliedTeams = allies.ToArray(),
                    HostileTeams = new[] { 0 },
                    NeutralTeams = new int[0],
                    IgnoredTeams = new int[0],
                });
            }

            var spawnManagers = new List<SpawnmanagerDefinition>();
            var movementTriggers = new List<MovementTriggerDefinition>();
            var tickTriggers = new List<TickTriggerDefinition>();
            var scriptItems = new List<TriggerScriptItemDefinition>();
            var nextSpawnPointId = 1;

            var playerPoints = new List<SpawnpointDefinition>();
            for (var i = 0; i < playerSpawns.Count; i++)
            {
                var ps = playerSpawns[i];
                playerPoints.Add(new SpawnpointDefinition
                {
                    ID = nextSpawnPointId++,
                    Priority = i,
                    Position = new SerializableIntVector2 { X = GetInt(ps, "x", 0), Y = GetInt(ps, "y", 0) },
                    ViewDirection = new SerializableIntVector2 { X = GetInt(ps, "facingX", 0), Y = GetInt(ps, "facingY", 1) },
                    Template = 0UL,
                    IsPlayerSpawn = true,
                    IsHenchmanSpawn = i > 0 || GetBool(ps, "isHenchman", false),
                    IsRoleSpawn = false,
                    RoleName = string.Empty,
                    SpawnPointId = "custom_player_" + i.ToString(CultureInfo.InvariantCulture),
                    DeathActivities = new ActivityRef[0],
                    OnActivatedActivities = new ActivityRef[0],
                    OnDeactivatedActivities = new ActivityRef[0],
                    OnSpawnActivities = new ActivityRef[0],
                    StatusValueDependentActivities = new StatusValueDependentActivity[0],
                    BlockedGridCells = new SerializableIntVector2[0],
                });
            }

            spawnManagers.Add(new SpawnmanagerDefinition
            {
                Id = "CustomPlayerSpawnManager",
                ID = 1,
                Team = 0,
                SuspendedOnStart = false,
                OneShotTrigger = true,
                TurnPhase = TurnPhase.StartMission,
                Position = new SerializableIntVector2 { X = GetInt(playerSpawns[0], "x", 0), Y = GetInt(playerSpawns[0], "y", 0) },
                InCombatAfterSpawn = false,
                Delay = 0,
                DeathActivities = new ActivityRef[0],
                SpawngroupDefinitions = new[]
                {
                    new SpawngroupDefinition
                    {
                        ID = 1,
                        Weight = 100,
                        SpawnActivities = new ActivityRef[0],
                        SpawnpointDefinitions = playerPoints.ToArray(),
                    },
                },
            });

            var nextManagerId = 2;

            // Dedicated non-player SpawnManager for Layer 3 interactive props & doors (Team 1)
            if (interactiveProps.Count > 0)
            {
                var interPoints = new List<SpawnpointDefinition>();
                for (var i = 0; i < interactiveProps.Count; i++)
                {
                    var ip = interactiveProps[i];
                    var px = GetInt(ip, "x", 0);
                    var py = GetInt(ip, "y", 0);
                    var curId = nextSpawnPointId++;
                    interPoints.Add(new SpawnpointDefinition
                    {
                        ID = curId,
                        Priority = 0,
                        Position = new SerializableIntVector2 { X = px, Y = py },
                        ViewDirection = new SerializableIntVector2 { X = 0, Y = 1 },
                        Template = GetULong(ip, "templateId", 721597UL),
                        IsPlayerSpawn = false,
                        IsHenchmanSpawn = false,
                        IsRoleSpawn = false,
                        RoleName = string.Empty,
                        UniqueGameObjectIdentifier = GetString(ip, "guid") ?? ("custom_int_" + curId.ToString(CultureInfo.InvariantCulture)),
                        SpawnPointId = GetString(ip, "spawnpointId") ?? ("custom_int_" + curId.ToString(CultureInfo.InvariantCulture)),
                        InteractionObjectOverride = GetBool(ip, "interactionObjectOverride", true),
                        InteractionSkillId = GetInt(ip, "interactionSkill", 90006),
                        BlockedGridCells = ParseVec2Array(GetList(ip, "blockedCells")),
                        DeathActivities = ParseActivityRefs(GetList(ip, "deathActivities")),
                        OnActivatedActivities = ParseActivityRefs(GetList(ip, "onActivate")),
                        OnDeactivatedActivities = ParseActivityRefs(GetList(ip, "onDeactivate")),
                        OnSpawnActivities = new ActivityRef[0],
                        StatusValueDependentActivities = ParseStatusValueDependentActivities(GetList(ip, "statusActivities")),
                    });
                }
                var interMgrId = nextManagerId++;
                spawnManagers.Add(new SpawnmanagerDefinition
                {
                    Id = "CustomInteractivePropsManager",
                    ID = interMgrId,
                    Team = 1,
                    SuspendedOnStart = false,
                    OneShotTrigger = true,
                    TurnPhase = TurnPhase.StartMission,
                    Position = interPoints[0].Position,
                    InCombatAfterSpawn = false,
                    Delay = 0,
                    DeathActivities = new ActivityRef[0],
                    SpawngroupDefinitions = new[]
                    {
                        new SpawngroupDefinition { ID = interMgrId * 100 + 1, Weight = 100, SpawnActivities = new ActivityRef[0], SpawnpointDefinitions = interPoints.ToArray() },
                    },
                });
            }

            // Group enemies by wave name
            var enemyGroups = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var es = enemySpawns[i];
                var wn = GetString(es, "encounterGroup") ?? "Wave1";
                List<Dictionary<string, object>> list;
                if (!enemyGroups.TryGetValue(wn, out list))
                {
                    list = new List<Dictionary<string, object>>();
                    enemyGroups[wn] = list;
                }
                list.Add(es);
            }

            var deathUnlocksByWave = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var objectiveUnlockWaves = new List<string>();
            foreach (var wkv in enemyGroups)
            {
                var wcfg = GetDict(wavesMap, wkv.Key);
                var trigType = wcfg != null ? (GetString(wcfg, "triggerType") ?? "StartMission") : "StartMission";
                var mgrId = "CustomEnemy_" + wkv.Key;
                if (string.Equals(trigType, "OnWaveEliminated", StringComparison.OrdinalIgnoreCase))
                {
                    var srcWave = wcfg != null ? (GetString(wcfg, "sourceWave") ?? "Wave1") : "Wave1";
                    if (!IsNullOrWhiteSpace(srcWave) && !string.Equals(srcWave, wkv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        List<string> dl;
                        if (!deathUnlocksByWave.TryGetValue(srcWave, out dl))
                        {
                            dl = new List<string>();
                            deathUnlocksByWave[srcWave] = dl;
                        }
                        dl.Add(mgrId);
                    }
                }
                else if (string.Equals(trigType, "OnObjectiveComplete", StringComparison.OrdinalIgnoreCase))
                {
                    objectiveUnlockWaves.Add(mgrId);
                }
            }

            var needRoundTicker = string.Equals(victoryMode, "survive_only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase);
            var isClearThenExtract = string.Equals(victoryMode, "clear_then_extract", StringComparison.OrdinalIgnoreCase);
            var activeEnemyWaveCount = 0;

            foreach (var kvp in enemyGroups)
            {
                var groupItems = kvp.Value;
                if (groupItems.Count == 0) continue;
                activeEnemyWaveCount++;
                var wcfg = GetDict(wavesMap, kvp.Key);
                var trigType = wcfg != null ? (GetString(wcfg, "triggerType") ?? "StartMission") : "StartMission";
                var teamId = GetInt(groupItems[0], "teamId", 2);
                var mgrName = "CustomEnemy_" + kvp.Key;
                var inCombat = wcfg != null ? GetBool(wcfg, "inCombat", GetBool(groupItems[0], "inCombat", false)) : GetBool(groupItems[0], "inCombat", false);
                var turnPhase = TurnPhase.StartMission;
                var suspended = false;
                StatusValueThreshold threshold = null;

                if (string.Equals(trigType, "RoundDelay", StringComparison.OrdinalIgnoreCase))
                {
                    var targetRound = ClampInt(wcfg != null ? GetInt(wcfg, "triggerRound", 2) : 2, 2, 20);
                    turnPhase = TurnPhase.StartTurn;
                    needRoundTicker = true;
                    inCombat = true;
                    threshold = new StatusValueThreshold { Id = 524390UL, Value = targetRound - 1, Comparison = StatusValueThresholdComparison.GreaterOrEqual };
                }
                else if (string.Equals(trigType, "OnZoneEnter", StringComparison.OrdinalIgnoreCase))
                {
                    turnPhase = TurnPhase.ContinueTurn;
                    suspended = true;
                    inCombat = true;
                    var zcells = wcfg != null ? GetList(wcfg, "triggerZoneCells") : null;
                    var zvecs = ParseVec2Array(zcells);
                    if (zvecs.Length > 0)
                    {
                        movementTriggers.Add(new MovementTriggerDefinition
                        {
                            Id = "ZONE_" + kvp.Key,
                            MoodOMatDialog = string.Empty,
                            GameObject = string.Empty,
                            Position = zvecs[0],
                            TriggerArea = zvecs,
                            Team = new[] { 0 },
                            TeamConstraint = true,
                            AllTeamMemberConstraint = false,
                            OneShotTrigger = true,
                            SuspendedOnStart = false,
                            OnEnterActivities = new[] { MakeStringActivity(393246UL, "TriggerId", mgrName) },
                        });
                    }
                }
                else if (string.Equals(trigType, "OnWaveEliminated", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trigType, "OnObjectiveComplete", StringComparison.OrdinalIgnoreCase))
                {
                    turnPhase = TurnPhase.ContinueTurn;
                    suspended = true;
                    inCombat = true;
                }

                var deathActs = new List<ActivityRef>();
                if (isClearThenExtract)
                {
                    deathActs.Add(MakeNumericActivity(393243UL, new[] { new KeyValuePair<string, float>("StatusValueId", 524396f), new KeyValuePair<string, float>("Delta", 1f) }));
                }
                List<string> deps;
                if (deathUnlocksByWave.TryGetValue(kvp.Key, out deps))
                {
                    for (var d = 0; d < deps.Count; d++)
                    {
                        deathActs.Add(MakeStringActivity(393246UL, "TriggerId", deps[d]));
                    }
                }

                var pts = new List<SpawnpointDefinition>();
                for (var i = 0; i < groupItems.Count; i++)
                {
                    var es = groupItems[i];
                    var tmplId = GetULong(es, "templateId", 0UL);
                    var roleName = GetString(es, "roleName") ?? "Grunt";
                    var useRole = tmplId == 0UL;
                    pts.Add(new SpawnpointDefinition
                    {
                        ID = nextSpawnPointId++,
                        Priority = i,
                        Position = new SerializableIntVector2 { X = GetInt(es, "x", 0), Y = GetInt(es, "y", 0) },
                        ViewDirection = new SerializableIntVector2 { X = GetInt(es, "facingX", 0), Y = GetInt(es, "facingY", -1) },
                        Template = tmplId,
                        IsPlayerSpawn = false,
                        IsHenchmanSpawn = false,
                        IsRoleSpawn = useRole,
                        RoleName = useRole ? roleName : string.Empty,
                        IsLieutenant = GetBool(es, "isLieutenant", false),
                        SpawnPointId = "custom_enemy_" + nextSpawnPointId.ToString(CultureInfo.InvariantCulture),
                        DeathActivities = new ActivityRef[0],
                        OnActivatedActivities = new ActivityRef[0],
                        OnDeactivatedActivities = new ActivityRef[0],
                        OnSpawnActivities = new ActivityRef[0],
                        StatusValueDependentActivities = new StatusValueDependentActivity[0],
                        BlockedGridCells = new SerializableIntVector2[0],
                    });
                }

                spawnManagers.Add(new SpawnmanagerDefinition
                {
                    Id = mgrName,
                    ID = nextManagerId,
                    Team = teamId,
                    SuspendedOnStart = suspended,
                    OneShotTrigger = true,
                    TurnPhase = turnPhase,
                    StatusValueThreshold = threshold,
                    Position = new SerializableIntVector2 { X = GetInt(groupItems[0], "x", 0), Y = GetInt(groupItems[0], "y", 0) },
                    InCombatAfterSpawn = inCombat,
                    Delay = 0,
                    DeathActivities = deathActs.ToArray(),
                    SpawngroupDefinitions = new[]
                    {
                        new SpawngroupDefinition
                        {
                            ID = nextManagerId,
                            Weight = 100,
                            SpawnActivities = new ActivityRef[0],
                            SpawnpointDefinitions = pts.ToArray(),
                        },
                    },
                });
                nextManagerId++;
            }

            // Objective terminals
            if (objNodes.Count > 0)
            {
                var termPoints = new List<SpawnpointDefinition>();
                for (var i = 0; i < objNodes.Count; i++)
                {
                    var on = objNodes[i] as Dictionary<string, object>;
                    if (on == null) continue;
                    var onActs = new List<ActivityRef>
                    {
                        MakeNumericActivity(393243UL, new[] { new KeyValuePair<string, float>("StatusValueId", 524395f), new KeyValuePair<string, float>("Delta", 1f) }),
                    };
                    for (var w = 0; w < objectiveUnlockWaves.Count; w++)
                    {
                        onActs.Add(MakeStringActivity(393246UL, "TriggerId", objectiveUnlockWaves[w]));
                    }
                    var specWave = GetString(on, "triggersWave");
                    if (!IsNullOrWhiteSpace(specWave))
                    {
                        onActs.Add(MakeStringActivity(393246UL, "TriggerId", "CustomEnemy_" + specWave.Trim()));
                    }
                    termPoints.Add(new SpawnpointDefinition
                    {
                        ID = nextSpawnPointId++,
                        Priority = 0,
                        Position = new SerializableIntVector2 { X = GetInt(on, "x", 0), Y = GetInt(on, "y", 0) },
                        ViewDirection = new SerializableIntVector2 { X = 0, Y = 1 },
                        Template = 721597UL,
                        InteractionObjectOverride = true,
                        InteractionSkillId = 90006,
                        SpawnPointId = "custom_obj_" + (i + 1).ToString(CultureInfo.InvariantCulture),
                        OnActivatedActivities = onActs.ToArray(),
                        OnDeactivatedActivities = new ActivityRef[0],
                        DeathActivities = new ActivityRef[0],
                        OnSpawnActivities = new ActivityRef[0],
                        StatusValueDependentActivities = new StatusValueDependentActivity[0],
                        BlockedGridCells = new SerializableIntVector2[0],
                    });
                }
                if (termPoints.Count > 0)
                {
                    spawnManagers.Add(new SpawnmanagerDefinition
                    {
                        Id = "CustomObjectiveTerminals",
                        ID = nextManagerId++,
                        Team = 1,
                        SuspendedOnStart = false,
                        OneShotTrigger = true,
                        TurnPhase = TurnPhase.StartMission,
                        Position = termPoints[0].Position,
                        DeathActivities = new ActivityRef[0],
                        SpawngroupDefinitions = new[]
                        {
                            new SpawngroupDefinition { ID = nextManagerId, Weight = 100, SpawnActivities = new ActivityRef[0], SpawnpointDefinitions = termPoints.ToArray() },
                        },
                    });
                }
            }

            // Custom Trigger Rules (objectives.triggerRules)
            var customRules = GetList(objCfg, "triggerRules");
            if (customRules != null)
            {
                for (var ri = 0; ri < customRules.Count && ri < 32; ri++)
                {
                    var rd = customRules[ri] as Dictionary<string, object>;
                    if (rd == null) continue;
                    var cond = GetString(rd, "condition") ?? "round_reached";
                    var act = GetString(rd, "action") ?? "unlock_extraction";
                    ActivityRef ruleAct = null;
                    if (string.Equals(act, "unlock_extraction", StringComparison.OrdinalIgnoreCase))
                    {
                        ruleAct = MakeStringActivity(393246UL, "TriggerId", "GOTO:Final");
                    }
                    else if (string.Equals(act, "win_mission", StringComparison.OrdinalIgnoreCase))
                    {
                        ruleAct = MakeNumericActivity(393249UL, new[] { new KeyValuePair<string, float>("TeamA", 0f) });
                    }
                    else if (string.Equals(act, "spawn_wave", StringComparison.OrdinalIgnoreCase))
                    {
                        var tw = GetString(rd, "targetWave");
                        if (!IsNullOrWhiteSpace(tw)) ruleAct = MakeStringActivity(393246UL, "TriggerId", "CustomEnemy_" + tw.Trim());
                    }
                    if (ruleAct == null) continue;
                    if (string.Equals(cond, "round_reached", StringComparison.OrdinalIgnoreCase))
                    {
                        needRoundTicker = true;
                        scriptItems.Add(MakeScriptItem("RULE_" + ri.ToString(CultureInfo.InvariantCulture), 524390, ClampInt(GetInt(rd, "round", 3), 1, 30), ruleAct));
                    }
                }
            }

            if (needRoundTicker)
            {
#pragma warning disable 612, 618
                tickTriggers.Add(new TickTriggerDefinition
                {
                    Id = "TICK:CustomRoundCounter",
                    SuspendedOnStart = false,
                    OneShotTrigger = false,
                    Position = new SerializableIntVector2 { X = 0, Y = 0 },
                    ActivityId = 524390,
                    Delta = 1,
                    IsEnabled = true,
                });
#pragma warning restore 612, 618
            }

            // Extraction Zone
            var extVecs = ParseVec2Array(extractionCells);
            var extLocked = (isClearThenExtract && activeEnemyWaveCount > 0)
                || (string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase);

            if (extVecs.Length > 0 && (isClearThenExtract || string.Equals(victoryMode, "extract_only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase)))
            {
                movementTriggers.Add(new MovementTriggerDefinition
                {
                    Id = "GOTO:Final",
                    MoodOMatDialog = string.Empty,
                    GameObject = string.Empty,
                    Position = extVecs[0],
                    TriggerArea = extVecs,
                    Team = new[] { 0 },
                    TeamConstraint = true,
                    AllTeamMemberConstraint = requireAllExtract,
                    OneShotTrigger = true,
                    SuspendedOnStart = extLocked,
                    OnEnterActivities = new[]
                    {
                        MakeNumericActivity(393249UL, new[] { new KeyValuePair<string, float>("TeamA", 0f) }),
                    },
                });
            }

            if (isClearThenExtract && activeEnemyWaveCount > 0)
            {
                scriptItems.Add(MakeScriptItem("GOAL:ClearAll", 524396, activeEnemyWaveCount, MakeStringActivity(393246UL, "TriggerId", "GOTO:Final")));
            }
            else if (string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
            {
                scriptItems.Add(MakeScriptItem("GOAL:HackAll", 524395, objNodes.Count, MakeStringActivity(393246UL, "TriggerId", "GOTO:Final")));
            }
            else if (string.Equals(victoryMode, "hack_only", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
            {
                scriptItems.Add(MakeScriptItem("GOAL:HackAll", 524395, objNodes.Count, MakeNumericActivity(393249UL, new[] { new KeyValuePair<string, float>("TeamA", 0f) })));
            }
            else if (string.Equals(victoryMode, "survive_only", StringComparison.OrdinalIgnoreCase))
            {
                scriptItems.Add(MakeScriptItem("GOAL:Survive", 524390, surviveRounds, MakeNumericActivity(393249UL, new[] { new KeyValuePair<string, float>("TeamA", 0f) })));
            }
            else if (string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase))
            {
                scriptItems.Add(MakeScriptItem("GOAL:Survive", 524390, surviveRounds, MakeStringActivity(393246UL, "TriggerId", "GOTO:Final")));
            }

            var winsOnElim = string.Equals(victoryMode, "eliminate_all", StringComparison.OrdinalIgnoreCase) && enemySpawns.Count > 0;
            var victoryConditions = new List<TeamVictoryConditions>();
            victoryConditions.Add(new TeamVictoryConditions
            {
                TeamId = 0,
                WinsWhenAllOpponentsAreEliminated = winsOnElim,
                GameworldStatusValueVictoryConditions = new GameworldStatusValueVictoryCondition[0],
            });
            for (var i = 0; i < hostileTeamIds.Count; i++)
            {
                victoryConditions.Add(new TeamVictoryConditions
                {
                    TeamId = hostileTeamIds[i],
                    WinsWhenAllOpponentsAreEliminated = true,
                    GameworldStatusValueVictoryConditions = new GameworldStatusValueVictoryCondition[0],
                });
            }

            return new Level
            {
                Grid = new Grid
                {
                    Width = width,
                    Height = height,
                    CellLength = cellLength,
                    Cells = cells,
                },
                TeamDefinitions = teamDefs.ToArray(),
                SpawnManagers = spawnManagers.ToArray(),
                VictoryConditions = victoryConditions.ToArray(),
                MovementTriggerDefinitions = movementTriggers.ToArray(),
                PointOfInterestDefinitions = new PointOfInterestDefinition[0],
                TickTriggerDefinitions = tickTriggers.ToArray(),
                TriggerScriptDefinitions = scriptItems.Count > 0
                    ? new[] { new TriggerScriptDefinition { Items = scriptItems.ToArray() } }
                    : new TriggerScriptDefinition[0],
            };
        }

        private static Dictionary<string, object> BuildModularClientMissionJson(
            string levelId,
            string title,
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            List<Dictionary<string, object>> playerSpawns,
            List<Dictionary<string, object>> enemySpawns,
            List<Dictionary<string, object>> interactiveProps,
            Dictionary<string, object> wavesMap,
            Dictionary<string, object> objCfg)
        {
            var cellsOut = BuildCompactCellsList(width, height, walkable, cover, blocksLos);
            var victoryMode = GetString(objCfg, "victoryMode") ?? "eliminate_all";
            var requireAllExtract = GetBool(objCfg, "requireAllRunners", true);
            var surviveRounds = ClampInt(GetInt(objCfg, "surviveRounds", 5), 2, 20);
            var extractionCells = GetList(objCfg, "extractionCells") ?? new ArrayList();
            var objNodes = GetList(objCfg, "objectiveNodes") ?? new ArrayList();
            var customRules = GetList(objCfg, "triggerRules") ?? new ArrayList();

            var hostileTeams = new List<int> { 2 };
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var tid = GetInt(enemySpawns[i], "teamId", 2);
                if (tid > 0 && !hostileTeams.Contains(tid)) hostileTeams.Add(tid);
            }

            var teamsOut = new List<object>();
            teamsOut.Add(new Dictionary<string, object>
            {
                { "id", 0 },
                { "allies", new[] { 0, 1 } },
                { "hostiles", hostileTeams.ToArray() },
                { "ignored", new int[0] },
            });
            for (var i = 0; i < hostileTeams.Count; i++)
            {
                var tid = hostileTeams[i];
                var allies = new List<int> { tid };
                for (var j = 0; j < hostileTeams.Count; j++)
                {
                    if (hostileTeams[j] != tid) allies.Add(hostileTeams[j]);
                }
                teamsOut.Add(new Dictionary<string, object>
                {
                    { "id", tid },
                    { "allies", allies.ToArray() },
                    { "hostiles", new[] { 0 } },
                    { "ignored", new int[0] },
                });
            }

            var spawnsOut = new List<object>();
            var doorsOut = new List<object>();
            var spawnManagersOut = new Dictionary<string, object>();
            var interactionsOut = new List<object>();
            var objectivesOut = new List<object>();
            var tickTriggersOut = new List<object>();
            var sid = 1;

            for (var i = 0; i < playerSpawns.Count; i++)
            {
                var ps = playerSpawns[i];
                var curSid = sid++;
                spawnsOut.Add(new Dictionary<string, object>
                {
                    { "id", "Spawnpoint:" + curSid.ToString(CultureInfo.InvariantCulture) },
                    { "guid", "custom_player_" + i.ToString(CultureInfo.InvariantCulture) },
                    { "player_spawn", true },
                    { "henchman_spawn", i > 0 || GetBool(ps, "isHenchman", false) },
                    { "manager", "CustomPlayerSpawnManager" },
                    { "team", 0 },
                    { "template", 0 },
                    { "is_role_spawn", false },
                    { "role_name", string.Empty },
                    { "is_lieutenant", false },
                    { "position", new[] { GetInt(ps, "x", 0), GetInt(ps, "y", 0) } },
                    { "view", new[] { GetInt(ps, "facingX", 0), GetInt(ps, "facingY", 1) } },
                });
            }

            spawnManagersOut["CustomPlayerSpawnManager"] = new Dictionary<string, object>
            {
                { "team", 0 },
                { "suspended", false },
                { "one_shot", true },
                { "turn_phase", "StartMission" },
                { "in_combat_after_spawn", false },
                { "delay", 0 },
                { "groups", new object[] { new Dictionary<string, object> { { "index", 0 }, { "weight", 1.0 }, { "spawn_activities", new object[0] }, { "death_activities", new object[0] } } } },
                { "spawn_activities", new object[0] },
                { "death_activities", new object[0] },
            };

            if (interactiveProps.Count > 0)
            {
                spawnManagersOut["CustomInteractivePropsManager"] = new Dictionary<string, object>
                {
                    { "team", 1 },
                    { "suspended", false },
                    { "one_shot", true },
                    { "turn_phase", "StartMission" },
                    { "in_combat_after_spawn", false },
                    { "delay", 0 },
                    { "groups", new object[] { new Dictionary<string, object> { { "index", 0 }, { "weight", 1.0 }, { "spawn_activities", new object[0] }, { "death_activities", new object[0] } } } },
                    { "spawn_activities", new object[0] },
                    { "death_activities", new object[0] },
                };
                for (var i = 0; i < interactiveProps.Count; i++)
                {
                    var ip = interactiveProps[i];
                    var curSid = sid++;
                    var fid = "Spawnpoint:" + curSid.ToString(CultureInfo.InvariantCulture);
                    var fguid = "custom_int_" + curSid.ToString(CultureInfo.InvariantCulture);
                    var spE = SerializeCampaignSpawnDict(ip, fid, fguid);
                    spE["manager"] = "CustomInteractivePropsManager";
                    spE["team"] = 1;
                    spawnsOut.Add(spE);
                    if (GetBool(ip, "isDoor", false))
                    {
                        var dE = SerializeCampaignDoorDict(ip, fid, fguid);
                        dE["manager"] = "CustomInteractivePropsManager";
                        dE["team"] = 1;
                        doorsOut.Add(dE);
                    }
                }
            }

            var groupedEnemies = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var es = enemySpawns[i];
                var wn = GetString(es, "encounterGroup") ?? "Wave1";
                List<Dictionary<string, object>> gl;
                if (!groupedEnemies.TryGetValue(wn, out gl))
                {
                    gl = new List<Dictionary<string, object>>();
                    groupedEnemies[wn] = gl;
                }
                gl.Add(es);
            }

            var deathUnlocksByWave = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var objectiveUnlockWaves = new List<string>();
            foreach (var wkv in groupedEnemies)
            {
                var wcfg = GetDict(wavesMap, wkv.Key);
                var trigType = wcfg != null ? (GetString(wcfg, "triggerType") ?? "StartMission") : "StartMission";
                var mgrId = "CustomEnemy_" + wkv.Key;
                if (string.Equals(trigType, "OnWaveEliminated", StringComparison.OrdinalIgnoreCase))
                {
                    var srcWave = wcfg != null ? (GetString(wcfg, "sourceWave") ?? "Wave1") : "Wave1";
                    if (!IsNullOrWhiteSpace(srcWave) && !string.Equals(srcWave, wkv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        List<string> dl;
                        if (!deathUnlocksByWave.TryGetValue(srcWave, out dl))
                        {
                            dl = new List<string>();
                            deathUnlocksByWave[srcWave] = dl;
                        }
                        dl.Add(mgrId);
                    }
                }
                else if (string.Equals(trigType, "OnObjectiveComplete", StringComparison.OrdinalIgnoreCase))
                {
                    objectiveUnlockWaves.Add(mgrId);
                }
            }

            var needRoundTicker = string.Equals(victoryMode, "survive_only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase);
            var isClearThenExtract = string.Equals(victoryMode, "clear_then_extract", StringComparison.OrdinalIgnoreCase);
            var activeEnemyWaveCount = 0;

            var actorTemplatesOut = new Dictionary<string, object>();
            foreach (var kvp in groupedEnemies)
            {
                var groupItems = kvp.Value;
                if (groupItems.Count == 0) continue;
                activeEnemyWaveCount++;
                var wcfg = GetDict(wavesMap, kvp.Key);
                var teamId = GetInt(groupItems[0], "teamId", 2);
                var mgrName = "CustomEnemy_" + kvp.Key;
                var trigType = wcfg != null ? (GetString(wcfg, "triggerType") ?? "StartMission") : "StartMission";
                var inCombat = wcfg != null ? GetBool(wcfg, "inCombat", GetBool(groupItems[0], "inCombat", false)) : GetBool(groupItems[0], "inCombat", false);
                var turnPhase = "StartMission";
                var suspended = false;
                object statusThreshold = null;

                if (string.Equals(trigType, "RoundDelay", StringComparison.OrdinalIgnoreCase))
                {
                    var targetRound = ClampInt(wcfg != null ? GetInt(wcfg, "triggerRound", 2) : 2, 2, 20);
                    turnPhase = "StartTurn";
                    needRoundTicker = true;
                    inCombat = true;
                    statusThreshold = new Dictionary<string, object> { { "id", 524390 }, { "comparison", "GreaterOrEqual" }, { "value", targetRound - 1 } };
                }
                else if (string.Equals(trigType, "OnZoneEnter", StringComparison.OrdinalIgnoreCase))
                {
                    turnPhase = "ContinueTurn";
                    suspended = true;
                    inCombat = true;
                    var zc = wcfg != null ? GetList(wcfg, "triggerZoneCells") : null;
                    if (zc != null && zc.Count > 0)
                    {
                        interactionsOut.Add(new Dictionary<string, object>
                        {
                            { "id", "ZONE_" + kvp.Key },
                            { "area", zc.ToArray() },
                            { "team_constraint", true },
                            { "team", new[] { 0 } },
                            { "all_team_members", false },
                            { "one_shot", true },
                            { "suspended", false },
                            { "on_enter", new object[] { new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", mgrName } } }, { "numbers", new Dictionary<string, object>() } } } },
                        });
                    }
                }
                else if (string.Equals(trigType, "OnWaveEliminated", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trigType, "OnObjectiveComplete", StringComparison.OrdinalIgnoreCase))
                {
                    turnPhase = "ContinueTurn";
                    suspended = true;
                    inCombat = true;
                }

                var deathActsOut = new List<object>();
                if (isClearThenExtract)
                {
                    deathActsOut.Add(new Dictionary<string, object>
                    {
                        { "id", 393243 },
                        { "numbers", new Dictionary<string, object> { { "StatusValueId", 524396 }, { "Delta", 1 } } },
                        { "strings", new Dictionary<string, object>() },
                    });
                }
                List<string> deps;
                if (deathUnlocksByWave.TryGetValue(kvp.Key, out deps))
                {
                    for (var d = 0; d < deps.Count; d++)
                    {
                        deathActsOut.Add(new Dictionary<string, object>
                        {
                            { "id", 393246 },
                            { "strings", new Dictionary<string, object> { { "TriggerId", deps[d] } } },
                            { "numbers", new Dictionary<string, object>() },
                        });
                    }
                }

                for (var i = 0; i < groupItems.Count; i++)
                {
                    var es = groupItems[i];
                    var tmpl = GetULong(es, "templateId", 0UL);
                    var role = GetString(es, "roleName") ?? "Grunt";
                    var curSid = sid++;
                    spawnsOut.Add(new Dictionary<string, object>
                    {
                        { "id", "Spawnpoint:" + curSid.ToString(CultureInfo.InvariantCulture) },
                        { "guid", "custom_enemy_" + curSid.ToString(CultureInfo.InvariantCulture) },
                        { "player_spawn", false },
                        { "henchman_spawn", false },
                        { "manager", mgrName },
                        { "team", teamId },
                        { "template", (long)tmpl },
                        { "is_role_spawn", tmpl == 0UL },
                        { "role_name", role },
                        { "is_lieutenant", GetBool(es, "isLieutenant", false) },
                        { "position", new[] { GetInt(es, "x", 0), GetInt(es, "y", 0) } },
                        { "view", new[] { GetInt(es, "facingX", 0), GetInt(es, "facingY", -1) } },
                    });
                }

                spawnManagersOut[mgrName] = new Dictionary<string, object>
                {
                    { "team", teamId },
                    { "suspended", suspended },
                    { "one_shot", true },
                    { "turn_phase", turnPhase },
                    { "in_combat_after_spawn", inCombat },
                    { "delay", 0 },
                    { "status_threshold", statusThreshold },
                    { "groups", new object[] { new Dictionary<string, object> { { "index", 0 }, { "weight", 1.0 }, { "spawn_activities", new object[0] }, { "death_activities", new object[0] } } } },
                    { "spawn_activities", new object[0] },
                    { "death_activities", deathActsOut.ToArray() },
                };
            }

            // Objective terminals (matching BuildOfficialModularLevel 1:1)
            if (objNodes.Count > 0)
            {
                spawnManagersOut["CustomObjectiveTerminals"] = new Dictionary<string, object>
                {
                    { "team", 1 },
                    { "suspended", false },
                    { "one_shot", true },
                    { "turn_phase", "StartMission" },
                    { "in_combat_after_spawn", false },
                    { "delay", 0 },
                    { "groups", new object[] { new Dictionary<string, object> { { "index", 0 }, { "weight", 1.0 }, { "spawn_activities", new object[0] }, { "death_activities", new object[0] } } } },
                    { "spawn_activities", new object[0] },
                    { "death_activities", new object[0] },
                };
                for (var i = 0; i < objNodes.Count; i++)
                {
                    var on = objNodes[i] as Dictionary<string, object>;
                    if (on == null) continue;
                    var curSid = sid++;
                    var onActsOut = new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            { "id", 393243 },
                            { "numbers", new Dictionary<string, object> { { "StatusValueId", 524395 }, { "Delta", 1 } } },
                            { "strings", new Dictionary<string, object>() },
                        },
                    };
                    for (var w = 0; w < objectiveUnlockWaves.Count; w++)
                    {
                        onActsOut.Add(new Dictionary<string, object>
                        {
                            { "id", 393246 },
                            { "strings", new Dictionary<string, object> { { "TriggerId", objectiveUnlockWaves[w] } } },
                            { "numbers", new Dictionary<string, object>() },
                        });
                    }
                    var specWave = GetString(on, "triggersWave");
                    if (!IsNullOrWhiteSpace(specWave))
                    {
                        onActsOut.Add(new Dictionary<string, object>
                        {
                            { "id", 393246 },
                            { "strings", new Dictionary<string, object> { { "TriggerId", "CustomEnemy_" + specWave.Trim() } } },
                            { "numbers", new Dictionary<string, object>() },
                        });
                    }
                    spawnsOut.Add(new Dictionary<string, object>
                    {
                        { "id", "Spawnpoint:" + curSid.ToString(CultureInfo.InvariantCulture) },
                        { "guid", "custom_obj_" + curSid.ToString(CultureInfo.InvariantCulture) },
                        { "spawnpoint_id", "custom_obj_" + (i + 1).ToString(CultureInfo.InvariantCulture) },
                        { "player_spawn", false },
                        { "henchman_spawn", false },
                        { "manager", "CustomObjectiveTerminals" },
                        { "team", 1 },
                        { "template", 721597L },
                        { "display_name", GetString(on, "label") ?? ("Terminal " + (i + 1).ToString(CultureInfo.InvariantCulture)) },
                        { "is_role_spawn", false },
                        { "interaction_object_override", true },
                        { "interaction_skill", 90006 },
                        { "on_activate", onActsOut.ToArray() },
                        { "on_deactivate", new object[0] },
                        { "status_activities", new object[0] },
                        { "blocked_cells", new object[0] },
                        { "position", new[] { GetInt(on, "x", 0), GetInt(on, "y", 0) } },
                        { "view", new[] { 0, 1 } },
                    });
                }
            }

            for (var ri = 0; ri < customRules.Count && ri < 32; ri++)
            {
                var rd = customRules[ri] as Dictionary<string, object>;
                if (rd == null) continue;
                var cond = GetString(rd, "condition") ?? "round_reached";
                var act = GetString(rd, "action") ?? "unlock_extraction";
                Dictionary<string, object> actDict = null;
                if (string.Equals(act, "unlock_extraction", StringComparison.OrdinalIgnoreCase))
                {
                    actDict = new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", "GOTO:Final" } } }, { "numbers", new Dictionary<string, object>() } };
                }
                else if (string.Equals(act, "win_mission", StringComparison.OrdinalIgnoreCase))
                {
                    actDict = new Dictionary<string, object> { { "id", 393249 }, { "numbers", new Dictionary<string, object> { { "TeamA", 0 } } }, { "strings", new Dictionary<string, object>() } };
                }
                else if (string.Equals(act, "spawn_wave", StringComparison.OrdinalIgnoreCase))
                {
                    var tw = GetString(rd, "targetWave");
                    if (!IsNullOrWhiteSpace(tw))
                    {
                        actDict = new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", "CustomEnemy_" + tw.Trim() } } }, { "numbers", new Dictionary<string, object>() } };
                    }
                }
                if (actDict == null) continue;
                if (string.Equals(cond, "round_reached", StringComparison.OrdinalIgnoreCase))
                {
                    needRoundTicker = true;
                    objectivesOut.Add(new Dictionary<string, object>
                    {
                        { "id", "RULE_" + ri.ToString(CultureInfo.InvariantCulture) },
                        { "status", 524390 },
                        { "threshold", ClampInt(GetInt(rd, "round", 3), 1, 30) },
                        { "comparison", "GreaterOrEqual" },
                        { "one_shot", true },
                        { "suspended", false },
                        { "triggered_by", "StatusValue" },
                        { "activities", new object[] { actDict } },
                    });
                }
            }

            if (needRoundTicker)
            {
                tickTriggersOut.Add(new Dictionary<string, object>
                {
                    { "id", "TICK:CustomRoundCounter" },
                    { "status_value_id", 524390 },
                    { "delta", 1 },
                    { "one_shot", false },
                    { "suspended", false },
                    { "position", new[] { 0, 0 } },
                    { "on_tick", new object[0] },
                });
            }

            var extLocked = (isClearThenExtract && activeEnemyWaveCount > 0)
                || (string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase);

            if (extractionCells.Count > 0 && (isClearThenExtract || string.Equals(victoryMode, "extract_only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase)))
            {
                interactionsOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOTO:Final" },
                    { "area", extractionCells.ToArray() },
                    { "team_constraint", true },
                    { "team", new[] { 0 } },
                    { "all_team_members", requireAllExtract },
                    { "one_shot", true },
                    { "suspended", extLocked },
                    { "is_extraction", true },
                    { "victory", true },
                    { "on_enter", new object[] { new Dictionary<string, object> { { "id", 393249 }, { "numbers", new Dictionary<string, object> { { "TeamA", 0 } } }, { "strings", new Dictionary<string, object>() } } } },
                });
            }

            if (isClearThenExtract && activeEnemyWaveCount > 0)
            {
                objectivesOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOAL:ClearAll" },
                    { "status", 524396 },
                    { "threshold", activeEnemyWaveCount },
                    { "comparison", "GreaterOrEqual" },
                    { "one_shot", true },
                    { "suspended", false },
                    { "triggered_by", "StatusValue" },
                    { "activities", new object[] { new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", "GOTO:Final" } } }, { "numbers", new Dictionary<string, object>() } } } },
                });
            }
            else if (string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
            {
                objectivesOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOAL:HackAll" },
                    { "status", 524395 },
                    { "threshold", objNodes.Count },
                    { "comparison", "GreaterOrEqual" },
                    { "one_shot", true },
                    { "suspended", false },
                    { "triggered_by", "StatusValue" },
                    { "activities", new object[] { new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", "GOTO:Final" } } }, { "numbers", new Dictionary<string, object>() } } } },
                });
            }
            else if (string.Equals(victoryMode, "hack_only", StringComparison.OrdinalIgnoreCase) && objNodes.Count > 0)
            {
                objectivesOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOAL:HackAll" },
                    { "status", 524395 },
                    { "threshold", objNodes.Count },
                    { "comparison", "GreaterOrEqual" },
                    { "one_shot", true },
                    { "suspended", false },
                    { "triggered_by", "StatusValue" },
                    { "activities", new object[] { new Dictionary<string, object> { { "id", 393249 }, { "numbers", new Dictionary<string, object> { { "TeamA", 0 } } }, { "strings", new Dictionary<string, object>() } } } },
                });
            }
            else if (string.Equals(victoryMode, "survive_only", StringComparison.OrdinalIgnoreCase))
            {
                objectivesOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOAL:Survive" },
                    { "status", 524390 },
                    { "threshold", surviveRounds },
                    { "comparison", "GreaterOrEqual" },
                    { "one_shot", true },
                    { "suspended", false },
                    { "triggered_by", "StatusValue" },
                    { "activities", new object[] { new Dictionary<string, object> { { "id", 393249 }, { "numbers", new Dictionary<string, object> { { "TeamA", 0 } } }, { "strings", new Dictionary<string, object>() } } } },
                });
            }
            else if (string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase))
            {
                objectivesOut.Add(new Dictionary<string, object>
                {
                    { "id", "GOAL:Survive" },
                    { "status", 524390 },
                    { "threshold", surviveRounds },
                    { "comparison", "GreaterOrEqual" },
                    { "one_shot", true },
                    { "suspended", false },
                    { "triggered_by", "StatusValue" },
                    { "activities", new object[] { new Dictionary<string, object> { { "id", 393246 }, { "strings", new Dictionary<string, object> { { "TriggerId", "GOTO:Final" } } }, { "numbers", new Dictionary<string, object>() } } } },
                });
            }

            var victoryOut = new List<object>();
            victoryOut.Add(new Dictionary<string, object>
            {
                { "team_id", 0 },
                { "wins_when_all_opponents_eliminated", string.Equals(victoryMode, "eliminate_all", StringComparison.OrdinalIgnoreCase) && enemySpawns.Count > 0 },
                { "status_conditions", new object[0] },
            });
            for (var i = 0; i < hostileTeams.Count; i++)
            {
                victoryOut.Add(new Dictionary<string, object>
                {
                    { "team_id", hostileTeams[i] },
                    { "wins_when_all_opponents_eliminated", true },
                    { "status_conditions", new object[0] },
                });
            }

            return new Dictionary<string, object>
            {
                { "level", "custom:" + levelId },
                { "display_name", title },
                { "width", width },
                { "height", height },
                { "cell_length", cellLength },
                { "factions", new[] { "Ancients" } },
                { "cells", cellsOut.ToArray() },
                { "teams", teamsOut.ToArray() },
                { "spawns", spawnsOut.ToArray() },
                { "spawn_managers", spawnManagersOut },
                { "doors", doorsOut.ToArray() },
                { "interactions", interactionsOut.ToArray() },
                { "objectives", objectivesOut.ToArray() },
                { "points_of_interest", new object[0] },
                { "tick_triggers", tickTriggersOut.ToArray() },
                { "victory_conditions", victoryOut.ToArray() },
                { "actor_templates", actorTemplatesOut },
                { "weapons", new object[0] },
                { "is_custom_level", true },
            };
        }

        // =====================================================================
        // SHARED GRID, SCENE, & CONVERSION HELPERS
        // =====================================================================

        private static Cell[] BuildOfficialCells(int width, int height, bool[] walkable, int[] cover, bool[] blocksLos)
        {
            var cells = new Cell[width * height];
            for (var y = 0; y < height; y++)
            {
                var rowOff = y * width;
                for (var x = 0; x < width; x++)
                {
                    var key = rowOff + x;
                    var reachable = new List<int>(8);
                    var unreachable = new List<int>(8);

                    for (var d = 0; d < 8; d++)
                    {
                        var dx = ClockwiseDirs[d, 0];
                        var dy = ClockwiseDirs[d, 1];
                        var nx = x + dx;
                        var ny = y + dy;
                        if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;

                        var nkey = ny * width + nx;
                        var canReach = walkable[key] && walkable[nkey];
                        if (canReach && dx != 0 && dy != 0)
                        {
                            if (!walkable[rowOff + nx] || !walkable[ny * width + x])
                            {
                                canReach = false;
                            }
                        }

                        if (canReach) reachable.Add(nkey);
                        else unreachable.Add(nkey);
                    }

                    cells[key] = new Cell
                    {
                        Key = key,
                        CoverType = cover[key] >= 2
                            ? CellCoverType.FullCover
                            : (cover[key] == 1 ? CellCoverType.HalfCover : CellCoverType.NoCover),
                        WalkableType = walkable[key] ? CellWalkableType.Walkable : CellWalkableType.NotWalkable,
                        Height = 0.0f,
                        LoSBlockingType = blocksLos[key] ? CellLoSBlockingType.IsBlocking : CellLoSBlockingType.IsNotBlocking,
                        ReachableNeighbours = reachable.ToArray(),
                        UnreachableNeighbours = unreachable.ToArray(),
                    };
                }
            }
            return cells;
        }

        private static List<object> BuildCompactCellsList(int width, int height, bool[] walkable, int[] cover, bool[] blocksLos)
        {
            var cellsOut = new List<object>(width * height);
            for (var y = 0; y < height; y++)
            {
                var rowOff = y * width;
                for (var x = 0; x < width; x++)
                {
                    var key = rowOff + x;
                    var neighbours = new List<int>(8);
                    if (walkable[key])
                    {
                        for (var d = 0; d < 8; d++)
                        {
                            var dx = ClockwiseDirs[d, 0];
                            var dy = ClockwiseDirs[d, 1];
                            var nx = x + dx;
                            var ny = y + dy;
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                            var nkey = ny * width + nx;
                            if (walkable[nkey])
                            {
                                if (dx == 0 || dy == 0 || (walkable[rowOff + nx] && walkable[ny * width + x]))
                                {
                                    neighbours.Add(nkey);
                                }
                            }
                        }
                    }
                    cellsOut.Add(new object[]
                    {
                        walkable[key],
                        cover[key],
                        blocksLos[key],
                        neighbours.ToArray(),
                    });
                }
            }
            return cellsOut;
        }

        private static Dictionary<string, object> BuildClientSceneJsonV2(
            string levelId,
            string baseLevelPack,
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            bool[] isVoid,
            string[] floorTile,
            List<Dictionary<string, object>> props,
            string lightingPreset,
            Dictionary<string, object> objCfg)
        {
            var tiles = new List<object>(width * height);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var idx = y * width + x;
                    tiles.Add(new Dictionary<string, object>
                    {
                        { "x", x },
                        { "y", y },
                        { "walkable", walkable[idx] },
                        { "cover", cover[idx] },
                        { "blocksLos", blocksLos[idx] },
                        { "void", isVoid[idx] },
                        { "floorTileId", floorTile[idx] },
                    });
                }
            }

            var victoryMode = GetString(objCfg, "victoryMode") ?? "eliminate_all";
            var extLocked = string.Equals(victoryMode, "clear_then_extract", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "hack_and_extract", StringComparison.OrdinalIgnoreCase)
                || string.Equals(victoryMode, "survive_then_extract", StringComparison.OrdinalIgnoreCase);

            return new Dictionary<string, object>
            {
                { "schemaVersion", 2 },
                { "isModularCustomScene", true },
                { "levelId", levelId },
                { "baseLevelPack", baseLevelPack ?? string.Empty },
                { "width", width },
                { "height", height },
                { "cellLength", cellLength },
                { "lightingPreset", lightingPreset },
                { "requiredPacks", new[] { "shared/common" } },
                { "objects", new object[0] },
                { "lightmaps", new object[0] },
                { "modularTiles", tiles.ToArray() },
                { "modularProps", props.ToArray() },
                { "extractionCells", (GetList(objCfg, "extractionCells") ?? new ArrayList()).ToArray() },
                { "extractionStartsLocked", extLocked },
                { "objectiveNodes", (GetList(objCfg, "objectiveNodes") ?? new ArrayList()).ToArray() },
            };
        }

        private static ActivityRef MakeStringActivity(ulong actId, string key, string val)
        {
            return new ActivityRef
            {
                ActivityId = actId,
                Context = new TriggerActivityContextFloatEntry[0],
                StringContext = new[] { new TriggerActivityContextStringEntry { Id = key, Value = val ?? string.Empty } },
            };
        }

        private static ActivityRef MakeNumericActivity(ulong actId, KeyValuePair<string, float>[] entries)
        {
            var ctx = new TriggerActivityContextFloatEntry[entries != null ? entries.Length : 0];
            for (var i = 0; i < ctx.Length; i++)
            {
                ctx[i] = new TriggerActivityContextFloatEntry { Id = entries[i].Key, Value = entries[i].Value };
            }
            return new ActivityRef
            {
                ActivityId = actId,
                Context = ctx,
                StringContext = new TriggerActivityContextStringEntry[0],
            };
        }

        private static TriggerScriptItemDefinition MakeScriptItem(string id, int statusVal, int threshold, ActivityRef act)
        {
            return new TriggerScriptItemDefinition
            {
                Id = id,
                SuspendedOnStart = false,
                OneShotTrigger = true,
                Position = new SerializableIntVector2 { X = 0, Y = 0 },
                TriggeredBy = TriggerScriptItemTriggerCondition.StatusValue,
                Condition = new StatusValueCondition
                {
                    StatusValue = statusVal,
                    Treshold = threshold,
                    Comparison = StatusValueThresholdComparison.GreaterOrEqual,
                },
                Items = new[]
                {
                    new TriggerActivityGroupDefinition { ParallelProcessing = false, TriggerActivities = new[] { act } },
                },
            };
        }

        private static ActivityRef[] ParseActivityRefs(ArrayList list)
        {
            if (list == null || list.Count == 0) return new ActivityRef[0];
            var res = new List<ActivityRef>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var d = list[i] as Dictionary<string, object>;
                if (d == null) continue;
                var numDict = GetDict(d, "numbers");
                var strDict = GetDict(d, "strings");
                var numList = new List<TriggerActivityContextFloatEntry>();
                if (numDict != null)
                {
                    foreach (var kv in numDict)
                    {
                        numList.Add(new TriggerActivityContextFloatEntry { Id = kv.Key, Value = ConvertToFloat(kv.Value, 0f) });
                    }
                }
                var strList = new List<TriggerActivityContextStringEntry>();
                if (strDict != null)
                {
                    foreach (var kv in strDict)
                    {
                        strList.Add(new TriggerActivityContextStringEntry { Id = kv.Key, Value = kv.Value != null ? Convert.ToString(kv.Value, CultureInfo.InvariantCulture) : string.Empty });
                    }
                }
                res.Add(new ActivityRef
                {
                    ActivityId = GetULong(d, "id", GetULong(d, "ActivityId", 0UL)),
                    Context = numList.ToArray(),
                    StringContext = strList.ToArray(),
                });
            }
            return res.ToArray();
        }

        private static StatusValueDependentActivity[] ParseStatusValueDependentActivities(ArrayList list)
        {
            if (list == null || list.Count == 0) return new StatusValueDependentActivity[0];
            var res = new List<StatusValueDependentActivity>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var d = list[i] as Dictionary<string, object>;
                if (d == null) continue;
                var numDict = GetDict(d, "numbers");
                var strDict = GetDict(d, "strings");
                var numList = new List<TriggerActivityContextFloatEntry>();
                if (numDict != null)
                {
                    foreach (var kv in numDict)
                    {
                        numList.Add(new TriggerActivityContextFloatEntry { Id = kv.Key, Value = ConvertToFloat(kv.Value, 0f) });
                    }
                }
                var strList = new List<TriggerActivityContextStringEntry>();
                if (strDict != null)
                {
                    foreach (var kv in strDict)
                    {
                        strList.Add(new TriggerActivityContextStringEntry { Id = kv.Key, Value = kv.Value != null ? Convert.ToString(kv.Value, CultureInfo.InvariantCulture) : string.Empty });
                    }
                }
                res.Add(new StatusValueDependentActivity
                {
                    StatusValue = GetInt(d, "status", GetInt(d, "StatusValue", 0)),
                    Treshold = GetInt(d, "threshold", GetInt(d, "Treshold", 0)),
                    ActivityId = GetULong(d, "activity", GetULong(d, "ActivityId", 0UL)),
                    Comparison = ParseComparison(GetString(d, "comparison") ?? GetString(d, "Comparison")),
                    Context = numList.ToArray(),
                    StringContext = strList.ToArray(),
                });
            }
            return res.ToArray();
        }

        private static StatusValueCondition ParseStatusCondition(Dictionary<string, object> d)
        {
            return new StatusValueCondition
            {
                StatusValue = GetInt(d, "status", GetInt(d, "StatusValue", 0)),
                Treshold = GetInt(d, "threshold", GetInt(d, "Treshold", 0)),
                Comparison = ParseComparison(GetString(d, "comparison") ?? GetString(d, "Comparison")),
            };
        }

        private static StatusValueCondition[] ParseStatusConditions(ArrayList list)
        {
            if (list == null || list.Count == 0) return new StatusValueCondition[0];
            var res = new List<StatusValueCondition>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var d = list[i] as Dictionary<string, object>;
                if (d != null) res.Add(ParseStatusCondition(d));
            }
            return res.ToArray();
        }

        private static SerializableIntVector2 ParseVec2(object raw, int defX, int defY)
        {
            var d = raw as Dictionary<string, object>;
            if (d != null)
            {
                return new SerializableIntVector2
                {
                    X = GetInt(d, "X", GetInt(d, "x", defX)),
                    Y = GetInt(d, "Y", GetInt(d, "y", defY)),
                };
            }
            var al = raw as ArrayList;
            if (al != null && al.Count >= 2)
            {
                return new SerializableIntVector2 { X = ConvertToInt(al[0], defX), Y = ConvertToInt(al[1], defY) };
            }
            var arr = raw as object[];
            if (arr != null && arr.Length >= 2)
            {
                return new SerializableIntVector2 { X = ConvertToInt(arr[0], defX), Y = ConvertToInt(arr[1], defY) };
            }
            return new SerializableIntVector2 { X = defX, Y = defY };
        }

        private static SerializableIntVector2[] ParseVec2Array(ArrayList list)
        {
            if (list == null || list.Count == 0) return new SerializableIntVector2[0];
            var res = new List<SerializableIntVector2>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                res.Add(ParseVec2(list[i], 0, 0));
            }
            return res.ToArray();
        }

        private static TurnPhase ParseTurnPhase(string raw)
        {
            if (IsNullOrWhiteSpace(raw)) return TurnPhase.StartMission;
            try
            {
                return (TurnPhase)Enum.Parse(typeof(TurnPhase), raw.Trim(), true);
            }
            catch
            {
                return TurnPhase.StartMission;
            }
        }

        private static StatusValueThresholdComparison ParseComparison(string raw)
        {
            if (IsNullOrWhiteSpace(raw)) return StatusValueThresholdComparison.GreaterOrEqual;
            try
            {
                return (StatusValueThresholdComparison)Enum.Parse(typeof(StatusValueThresholdComparison), raw.Trim(), true);
            }
            catch
            {
                return StatusValueThresholdComparison.GreaterOrEqual;
            }
        }

        private static TriggerScriptItemTriggerCondition ParseTriggerScriptConditionType(string raw)
        {
            if (string.Equals(raw, "Activity", StringComparison.OrdinalIgnoreCase))
            {
                return TriggerScriptItemTriggerCondition.Activity;
            }
            return TriggerScriptItemTriggerCondition.StatusValue;
        }

        private static PointOfInterestPriority ParsePoiPriority(string raw)
        {
            if (string.Equals(raw, "High", StringComparison.OrdinalIgnoreCase)) return PointOfInterestPriority.High;
            if (string.Equals(raw, "Low", StringComparison.OrdinalIgnoreCase)) return PointOfInterestPriority.Low;
            return PointOfInterestPriority.Medium;
        }

        private static bool TryParsePrefixedInt(string raw, string prefix, out int value)
        {
            value = 0;
            if (IsNullOrWhiteSpace(raw) || !raw.StartsWith(prefix, StringComparison.Ordinal)) return false;
            return int.TryParse(raw.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private sealed class OrderedEntry
        {
            public int Order;
            public Dictionary<string, object> Data;
            public Dictionary<string, object> Source;
        }

        private static int CompareOrderedEntries(OrderedEntry a, OrderedEntry b)
        {
            return a.Order.CompareTo(b.Order);
        }

        private static Dictionary<string, object> CloneDict(Dictionary<string, object> src)
        {
            var copy = new Dictionary<string, object>(src.Count);
            foreach (var kv in src) copy[kv.Key] = kv.Value;
            return copy;
        }

        private static byte[] BuildBrPackZip(string missionJson, string sceneJson)
        {
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipFile())
                {
                    zip.AddEntry("mission.json", Encoding.UTF8.GetBytes(missionJson));
                    zip.AddEntry("scene.json", Encoding.UTF8.GetBytes(sceneJson));
                    zip.Save(ms);
                }
                return ms.ToArray();
            }
        }

        private static bool[] ComputeReachableFrom(int startX, int startY, int width, int height, bool[] walkable)
        {
            var visited = new bool[width * height];
            var startIdx = startY * width + startX;
            if (startIdx < 0 || startIdx >= visited.Length || !walkable[startIdx]) return visited;

            var q = new Queue<int>();
            visited[startIdx] = true;
            q.Enqueue(startIdx);
            var dx = new[] { -1, 1, 0, 0 };
            var dy = new[] { 0, 0, -1, 1 };

            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                var cx = cur % width;
                var cy = cur / width;
                for (var i = 0; i < 4; i++)
                {
                    var nx = cx + dx[i];
                    var ny = cy + dy[i];
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                    var nidx = ny * width + nx;
                    if (!visited[nidx] && walkable[nidx])
                    {
                        visited[nidx] = true;
                        q.Enqueue(nidx);
                    }
                }
            }
            return visited;
        }

        public static string SanitizeLevelId(string raw)
        {
            if (IsNullOrWhiteSpace(raw)) return string.Empty;
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring("custom:".Length);
            }

            var sb = new StringBuilder();
            for (var i = 0; i < trimmed.Length && sb.Length < 48; i++)
            {
                var c = trimmed[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (c == ' ')
                {
                    sb.Append('_');
                }
            }
            var sanitized = sb.ToString().Trim('_', '-');
            if (IsReservedWindowsDeviceName(sanitized)) return string.Empty;
            return sanitized;
        }

        private static bool IsReservedWindowsDeviceName(string name)
        {
            if (IsNullOrWhiteSpace(name)) return false;
            var low = name.ToLowerInvariant();
            if (low == "con" || low == "prn" || low == "aux" || low == "nul") return true;
            if (low.Length == 4 && (low.StartsWith("com") || low.StartsWith("lpt")) && low[3] >= '1' && low[3] <= '9') return true;
            return false;
        }

        private static string ComputeSha12(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data ?? new byte[0]);
                var sb = new StringBuilder(12);
                for (var i = 0; i < 6 && i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        private static int ParseCoverValue(object raw)
        {
            if (raw == null) return 0;
            var s = raw as string;
            if (s != null)
            {
                var low = s.Trim().ToLowerInvariant();
                if (low == "full" || low == "high" || low == "2") return 2;
                if (low == "half" || low == "low" || low == "1") return 1;
                return 0;
            }
            return ClampInt(ConvertToInt(raw, 0), 0, 2);
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
            return null;
        }

        private static ArrayList GetList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            var al = v as ArrayList;
            if (al != null) return al;
            var arr = v as object[];
            if (arr != null) return new ArrayList(arr);
            return null;
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            return null;
        }

        private static string[] GetStringArray(Dictionary<string, object> d, string key)
        {
            var list = GetList(d, key);
            if (list == null) return new string[0];
            var res = new List<string>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    var s = Convert.ToString(list[i], CultureInfo.InvariantCulture);
                    if (!IsNullOrWhiteSpace(s)) res.Add(s.Trim());
                }
            }
            return res.ToArray();
        }

        private static int[] GetIntArray(Dictionary<string, object> d, string key)
        {
            var list = GetList(d, key);
            if (list == null || list.Count == 0) return new int[0];
            var res = new int[list.Count];
            for (var i = 0; i < list.Count; i++) res[i] = ConvertToInt(list[i], 0);
            return res;
        }

        private static int GetInt(Dictionary<string, object> d, string key, int defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return ConvertToInt(v, defaultValue);
            return defaultValue;
        }

        private static ulong GetULong(Dictionary<string, object> d, string key, ulong defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToUInt64(v, CultureInfo.InvariantCulture); }
                catch { }
            }
            return defaultValue;
        }

        private static float GetFloat(Dictionary<string, object> d, string key, float defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return ConvertToFloat(v, defaultValue);
            return defaultValue;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToBoolean(v, CultureInfo.InvariantCulture); }
                catch { }
            }
            return defaultValue;
        }

        private static int ConvertToInt(object v, int defaultValue)
        {
            if (v == null) return defaultValue;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch { return defaultValue; }
        }

        private static float ConvertToFloat(object v, float defaultValue)
        {
            if (v == null) return defaultValue;
            try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); }
            catch { return defaultValue; }
        }

        private static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static bool IsNullOrWhiteSpace(string value)
        {
            if (value == null) return true;
            for (var i = 0; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i])) return false;
            }
            return true;
        }
    }
}
