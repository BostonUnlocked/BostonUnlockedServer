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
        public const int MaxGridSize = 64;
        public const int MaxProps = 512;
        public const int MaxEnemySpawns = 48;
        public const int MaxPlayerSpawns = 16;
        public const float DefaultCellLength = 2.0f;

        private static readonly JavaScriptSerializer Json = CreateSerializer();

        private static JavaScriptSerializer CreateSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = 16 * 1024 * 1024;
            return s;
        }

        public static CustomLevelCompileResult Compile(string sourceJson, string forcedLevelId)
        {
            var result = new CustomLevelCompileResult
            {
                Warnings = new string[0],
                SupportedModes = new[] { "Coop", "Adversarial", "GM" },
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

            var warnings = new List<string>();
            var meta = GetDict(root, "metadata") ?? root;
            var rawId = !IsNullOrWhiteSpace(forcedLevelId) ? forcedLevelId : GetString(meta, "id");
            var levelId = SanitizeLevelId(rawId);
            if (IsNullOrWhiteSpace(levelId))
            {
                levelId = "lvl_" + Guid.NewGuid().ToString("N").Substring(0, 10);
            }

            var title = GetString(meta, "title");
            if (IsNullOrWhiteSpace(title))
            {
                title = levelId;
            }
            if (title.Length > 80)
            {
                title = title.Substring(0, 80);
            }

            var description = GetString(meta, "description") ?? string.Empty;
            if (description.Length > 500)
            {
                description = description.Substring(0, 500);
            }

            var difficulty = ClampInt(GetInt(meta, "difficulty", 1), 1, 10);
            var lightingPreset = GetString(meta, "lightingPreset");
            if (IsNullOrWhiteSpace(lightingPreset))
            {
                lightingPreset = "NeonNight";
            }

            var supportedModes = GetStringArray(meta, "supportedModes");
            if (supportedModes.Length == 0)
            {
                supportedModes = new[] { "Coop", "Adversarial", "GM" };
            }

            var gridDict = GetDict(root, "grid");
            if (gridDict == null)
            {
                result.Error = "Missing 'grid' definition.";
                return result;
            }

            var width = GetInt(gridDict, "width", 0);
            var height = GetInt(gridDict, "height", 0);
            var cellLength = GetFloat(gridDict, "cellLength", DefaultCellLength);
            if (cellLength <= 0.25f || cellLength > 10.0f)
            {
                cellLength = DefaultCellLength;
            }

            if (width < MinGridSize || width > MaxGridSize || height < MinGridSize || height > MaxGridSize)
            {
                result.Error = string.Format("Grid dimensions must be between {0}x{0} and {1}x{1}.", MinGridSize, MaxGridSize);
                return result;
            }

            var cellCount = width * height;
            var walkable = new bool[cellCount];
            var cover = new int[cellCount]; // 0 none, 1 half, 2 full
            var blocksLos = new bool[cellCount];
            var floorTile = new string[cellCount];
            for (var i = 0; i < cellCount; i++)
            {
                walkable[i] = true;
                cover[i] = 0;
                blocksLos[i] = false;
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
                    if (cellObj == null)
                    {
                        continue;
                    }

                    int cx;
                    int cy;
                    if (cellObj.ContainsKey("x") && cellObj.ContainsKey("y"))
                    {
                        cx = GetInt(cellObj, "x", -1);
                        cy = GetInt(cellObj, "y", -1);
                    }
                    else
                    {
                        cx = i % width;
                        cy = i / width;
                    }

                    if (cx < 0 || cx >= width || cy < 0 || cy >= height)
                    {
                        continue;
                    }

                    var idx = cy * width + cx;
                    if (cellObj.ContainsKey("walkable"))
                    {
                        walkable[idx] = GetBool(cellObj, "walkable", true);
                    }
                    if (cellObj.ContainsKey("cover"))
                    {
                        cover[idx] = ParseCoverValue(cellObj["cover"]);
                    }
                    if (cellObj.ContainsKey("blocksLos"))
                    {
                        blocksLos[idx] = GetBool(cellObj, "blocksLos", false);
                    }
                    var ft = GetString(cellObj, "floorTileId");
                    if (!IsNullOrWhiteSpace(ft))
                    {
                        floorTile[idx] = ft.Trim();
                    }
                }
            }

            var propsList = GetList(root, "props") ?? new ArrayList();
            if (propsList.Count > MaxProps)
            {
                result.Error = string.Format("Too many props ({0} > {1}).", propsList.Count, MaxProps);
                return result;
            }

            // Apply auto-cover/auto-blocking from props when requested
            var sanitizedProps = new List<Dictionary<string, object>>();
            for (var i = 0; i < propsList.Count; i++)
            {
                var p = propsList[i] as Dictionary<string, object>;
                if (p == null)
                {
                    continue;
                }

                var assetId = GetString(p, "assetId");
                if (IsNullOrWhiteSpace(assetId))
                {
                    continue;
                }

                var px = GetInt(p, "x", 0);
                var py = GetInt(p, "y", 0);
                if (px < 0 || px >= width || py < 0 || py >= height)
                {
                    continue;
                }

                var rot = GetFloat(p, "rotation", 0.0f);
                var scale = GetFloat(p, "scale", 1.0f);
                if (scale < 0.25f || scale > 4.0f)
                {
                    scale = 1.0f;
                }

                var autoCover = ParseCoverValue(p.ContainsKey("autoCover") ? p["autoCover"] : null);
                var autoBlockWalk = GetBool(p, "autoBlockWalk", autoCover > 0);
                var autoBlockLos = GetBool(p, "autoBlockLos", autoCover >= 2);
                var idx = py * width + px;
                if (autoCover > cover[idx])
                {
                    cover[idx] = autoCover;
                }
                if (autoBlockWalk)
                {
                    walkable[idx] = false;
                }
                if (autoBlockLos)
                {
                    blocksLos[idx] = true;
                }

                sanitizedProps.Add(new Dictionary<string, object>
                {
                    { "assetId", assetId.Trim() },
                    { "x", px },
                    { "y", py },
                    { "rotation", rot },
                    { "scale", scale },
                    { "cover", autoCover },
                    { "blocksLos", autoBlockLos },
                });
            }

            // Parse spawns (player, henchman, enemy)
            var rawSpawns = GetList(root, "spawns") ?? new ArrayList();
            var playerSpawns = new List<Dictionary<string, object>>();
            var enemySpawns = new List<Dictionary<string, object>>();

            for (var i = 0; i < rawSpawns.Count; i++)
            {
                var sp = rawSpawns[i] as Dictionary<string, object>;
                if (sp == null)
                {
                    continue;
                }

                var sx = GetInt(sp, "x", -1);
                var sy = GetInt(sp, "y", -1);
                if (sx < 0 || sx >= width || sy < 0 || sy >= height)
                {
                    continue;
                }

                if (!walkable[sy * width + sx])
                {
                    warnings.Add(string.Format("Spawn at ({0},{1}) is on a blocked tile; forcing walkable.", sx, sy));
                    walkable[sy * width + sx] = true;
                }

                var kind = (GetString(sp, "kind") ?? "enemy").Trim().ToLowerInvariant();
                var fx = GetInt(sp, "facingX", 0);
                var fy = GetInt(sp, "facingY", 1);
                if (fx == 0 && fy == 0)
                {
                    fy = 1;
                }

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
                    if (teamId <= 0)
                    {
                        teamId = 2;
                    }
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
                        { "inCombat", GetBool(sp, "inCombat", false) },
                    });
                }
            }

            if (playerSpawns.Count == 0)
            {
                result.Error = "Custom level must have at least 1 player spawn point.";
                return result;
            }

            // Ensure at least 4 Team-0 slots exist (player + henchman spawns) by auto-placing adjacent slots if creator placed fewer.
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
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                            {
                                continue;
                            }
                            var nidx = ny * width + nx;
                            if (!walkable[nidx] || occupiedSpawnCells.Contains(nidx))
                            {
                                continue;
                            }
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

            // Compute neighbor graph & BFS reachability from player spawn 0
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

            // Build official SRO Level object for server mapdata.json
            var level = BuildOfficialLevel(width, height, cellLength, walkable, cover, blocksLos, playerSpawns, enemySpawns);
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

            // Build client mission.json + scene.json + .brpack ZIP
            var missionDict = BuildClientMissionJson(levelId, title, width, height, cellLength, walkable, cover, blocksLos, playerSpawns, enemySpawns);
            var sceneDict = BuildClientSceneJson(levelId, width, height, cellLength, walkable, cover, blocksLos, floorTile, sanitizedProps, lightingPreset);

            var missionJson = Json.Serialize(missionDict);
            var sceneJson = Json.Serialize(sceneDict);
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
            result.SupportedModes = supportedModes;
            result.MapDataJson = mapDataJson;
            result.MissionJson = missionJson;
            result.SceneJson = sceneJson;
            result.BrPackBytes = brPackBytes;
            result.PackSha12 = sha12;
            result.Warnings = warnings.ToArray();
            return result;
        }

        private static Level BuildOfficialLevel(
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            List<Dictionary<string, object>> playerSpawns,
            List<Dictionary<string, object>> enemySpawns)
        {
            var cells = new Cell[width * height];
            var dirs = new[,]
            {
                { -1, -1 }, { 0, -1 }, { 1, -1 },
                { -1,  0 },            { 1,  0 },
                { -1,  1 }, { 0,  1 }, { 1,  1 },
            };

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var key = y * width + x;
                    var reachable = new List<int>();
                    var unreachable = new List<int>();

                    for (var d = 0; d < 8; d++)
                    {
                        var nx = x + dirs[d, 0];
                        var ny = y + dirs[d, 1];
                        if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                        {
                            continue;
                        }

                        var nkey = ny * width + nx;
                        var canReach = walkable[key] && walkable[nkey];
                        if (canReach && dirs[d, 0] != 0 && dirs[d, 1] != 0)
                        {
                            // Prevent cutting corners through solid cover
                            if (!walkable[y * width + nx] || !walkable[ny * width + x])
                            {
                                canReach = false;
                            }
                        }

                        if (canReach)
                        {
                            reachable.Add(nkey);
                        }
                        else
                        {
                            unreachable.Add(nkey);
                        }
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

            // Collect enemy team IDs (always include team 2 as primary hostile team)
            var hostileTeamIds = new List<int>();
            hostileTeamIds.Add(2);
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var tid = GetInt(enemySpawns[i], "teamId", 2);
                if (tid > 0 && !hostileTeamIds.Contains(tid))
                {
                    hostileTeamIds.Add(tid);
                }
            }

            var teamDefs = new List<TeamDefinition>();
            teamDefs.Add(new TeamDefinition
            {
                ID = 0,
                Description = "Runners",
                AIControlled = false,
                AlliedTeams = new int[0],
                HostileTeams = hostileTeamIds.ToArray(),
                NeutralTeams = new int[0],
                IgnoredTeams = new int[0],
            });
            for (var i = 0; i < hostileTeamIds.Count; i++)
            {
                var tid = hostileTeamIds[i];
                var allies = new List<int>();
                for (var j = 0; j < hostileTeamIds.Count; j++)
                {
                    if (hostileTeamIds[j] != tid)
                    {
                        allies.Add(hostileTeamIds[j]);
                    }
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

            // SpawnManagers: one StartMission manager for Team 0 players/henchmen, plus one per enemy encounter group
            var spawnManagers = new List<SpawnmanagerDefinition>();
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

            // Group enemies by (teamId + encounterGroup)
            var enemyGroups = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var es = enemySpawns[i];
                var gk = GetInt(es, "teamId", 2).ToString(CultureInfo.InvariantCulture) + ":" + (GetString(es, "encounterGroup") ?? "Wave1");
                List<Dictionary<string, object>> list;
                if (!enemyGroups.TryGetValue(gk, out list))
                {
                    list = new List<Dictionary<string, object>>();
                    enemyGroups[gk] = list;
                }
                list.Add(es);
            }

            var nextManagerId = 2;
            foreach (var kvp in enemyGroups)
            {
                var groupItems = kvp.Value;
                if (groupItems.Count == 0)
                {
                    continue;
                }
                var teamId = GetInt(groupItems[0], "teamId", 2);
                var encName = GetString(groupItems[0], "encounterGroup") ?? "Wave1";
                var inCombat = GetBool(groupItems[0], "inCombat", false);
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
                    Id = "CustomEnemy_" + encName,
                    ID = nextManagerId,
                    Team = teamId,
                    SuspendedOnStart = false,
                    OneShotTrigger = true,
                    TurnPhase = TurnPhase.StartMission,
                    Position = new SerializableIntVector2 { X = GetInt(groupItems[0], "x", 0), Y = GetInt(groupItems[0], "y", 0) },
                    InCombatAfterSpawn = inCombat,
                    Delay = 0,
                    DeathActivities = new ActivityRef[0],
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

            var victoryConditions = new List<TeamVictoryConditions>();
            victoryConditions.Add(new TeamVictoryConditions
            {
                TeamId = 0,
                WinsWhenAllOpponentsAreEliminated = enemySpawns.Count > 0,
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
                MovementTriggerDefinitions = new MovementTriggerDefinition[0],
                PointOfInterestDefinitions = new PointOfInterestDefinition[0],
                TickTriggerDefinitions = new TickTriggerDefinition[0],
                TriggerScriptDefinitions = new TriggerScriptDefinition[0],
            };
        }

        private static Dictionary<string, object> BuildClientMissionJson(
            string levelId,
            string title,
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            List<Dictionary<string, object>> playerSpawns,
            List<Dictionary<string, object>> enemySpawns)
        {
            var cellsOut = new List<object>(width * height);
            var dirs = new[,]
            {
                { -1, -1 }, { 0, -1 }, { 1, -1 },
                { -1,  0 },            { 1,  0 },
                { -1,  1 }, { 0,  1 }, { 1,  1 },
            };

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var key = y * width + x;
                    var neighbours = new List<int>();
                    for (var d = 0; d < 8; d++)
                    {
                        var nx = x + dirs[d, 0];
                        var ny = y + dirs[d, 1];
                        if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                        {
                            continue;
                        }
                        var nkey = ny * width + nx;
                        if (walkable[key] && walkable[nkey])
                        {
                            if (dirs[d, 0] == 0 || dirs[d, 1] == 0 || (walkable[y * width + nx] && walkable[ny * width + x]))
                            {
                                neighbours.Add(nkey);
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

            var hostileTeams = new List<int> { 2 };
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var tid = GetInt(enemySpawns[i], "teamId", 2);
                if (tid > 0 && !hostileTeams.Contains(tid))
                {
                    hostileTeams.Add(tid);
                }
            }

            var teamsOut = new List<object>();
            teamsOut.Add(new Dictionary<string, object>
            {
                { "id", 0 },
                { "allies", new int[0] },
                { "hostiles", hostileTeams.ToArray() },
                { "ignored", new int[0] },
            });
            for (var i = 0; i < hostileTeams.Count; i++)
            {
                var tid = hostileTeams[i];
                var allies = new List<int>();
                for (var j = 0; j < hostileTeams.Count; j++)
                {
                    if (hostileTeams[j] != tid)
                    {
                        allies.Add(hostileTeams[j]);
                    }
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
            var spawnManagersOut = new Dictionary<string, object>();
            var sid = 1;
            var playerSpawnIds = new List<int>();
            for (var i = 0; i < playerSpawns.Count; i++)
            {
                var ps = playerSpawns[i];
                var curSid = sid++;
                playerSpawnIds.Add(curSid);
                spawnsOut.Add(new Dictionary<string, object>
                {
                    { "id", curSid },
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
                { "id", "CustomPlayerSpawnManager" },
                { "team", 0 },
                { "turn_phase", "StartMission" },
                { "suspended", false },
                { "in_combat", false },
                { "groups", new object[] { new Dictionary<string, object> { { "weight", 100 }, { "spawns", playerSpawnIds.ToArray() } } } },
            };

            // Group enemy spawns in the EXACT same (teamId + ":" + encounterGroup) order as BuildOfficialLevel
            var groupedEnemies = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < enemySpawns.Count; i++)
            {
                var es = enemySpawns[i];
                var gk = GetInt(es, "teamId", 2).ToString(CultureInfo.InvariantCulture) + ":" + (GetString(es, "encounterGroup") ?? "Wave1");
                List<Dictionary<string, object>> gl;
                if (!groupedEnemies.TryGetValue(gk, out gl))
                {
                    gl = new List<Dictionary<string, object>>();
                    groupedEnemies[gk] = gl;
                }
                gl.Add(es);
            }

            var actorTemplatesOut = new Dictionary<string, object>();
            foreach (var kvp in groupedEnemies)
            {
                var groupItems = kvp.Value;
                if (groupItems.Count == 0) continue;
                var teamId = GetInt(groupItems[0], "teamId", 2);
                var encName = GetString(groupItems[0], "encounterGroup") ?? "Wave1";
                var inCombat = GetBool(groupItems[0], "inCombat", false);
                var mgrName = "CustomEnemy_" + encName;
                var mgrSpawnIds = new List<int>();

                for (var i = 0; i < groupItems.Count; i++)
                {
                    var es = groupItems[i];
                    var tmpl = GetULong(es, "templateId", 0UL);
                    var role = GetString(es, "roleName") ?? "Grunt";
                    var curSid = sid++;
                    mgrSpawnIds.Add(curSid);
                    spawnsOut.Add(new Dictionary<string, object>
                    {
                        { "id", curSid },
                        { "guid", "custom_enemy_" + curSid.ToString(CultureInfo.InvariantCulture) },
                        { "player_spawn", false },
                        { "henchman_spawn", false },
                        { "manager", mgrName },
                        { "team", teamId },
                        { "template", (long)tmpl },
                        { "is_role_spawn", tmpl == 0UL },
                        { "role_name", role },
                        { "is_lieutenant", false },
                        { "position", new[] { GetInt(es, "x", 0), GetInt(es, "y", 0) } },
                        { "view", new[] { GetInt(es, "facingX", 0), GetInt(es, "facingY", -1) } },
                    });

                    var tmplKey = tmpl.ToString(CultureInfo.InvariantCulture);
                    if (tmpl != 0UL && !actorTemplatesOut.ContainsKey(tmplKey))
                    {
                        actorTemplatesOut[tmplKey] = new Dictionary<string, object>
                        {
                            { "id", (long)tmpl },
                            { "name", role },
                            { "hp", 40 },
                            { "armor", 2 },
                            { "walk_range", 7 },
                            { "sprint_range", 14 },
                            { "weapon_ids", new[] { 1001 } },
                        };
                    }
                }

                spawnManagersOut[mgrName] = new Dictionary<string, object>
                {
                    { "id", mgrName },
                    { "team", teamId },
                    { "turn_phase", "StartMission" },
                    { "suspended", false },
                    { "in_combat", inCombat },
                    { "groups", new object[] { new Dictionary<string, object> { { "weight", 100 }, { "spawns", mgrSpawnIds.ToArray() } } } },
                };
            }

            var victoryOut = new List<object>();
            if (enemySpawns.Count > 0)
            {
                victoryOut.Add(new Dictionary<string, object>
                {
                    { "team_id", 0 },
                    { "wins_when_all_opponents_eliminated", true },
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
                { "doors", new object[0] },
                { "interactions", new object[0] },
                { "objectives", new object[0] },
                { "points_of_interest", new object[0] },
                { "tick_triggers", new object[0] },
                { "victory_conditions", victoryOut.ToArray() },
                { "actor_templates", actorTemplatesOut },
                { "weapons", new object[0] },
                { "is_custom_level", true },
            };
        }

        private static Dictionary<string, object> BuildClientSceneJson(
            string levelId,
            int width,
            int height,
            float cellLength,
            bool[] walkable,
            int[] cover,
            bool[] blocksLos,
            string[] floorTile,
            List<Dictionary<string, object>> props,
            string lightingPreset)
        {
            var tiles = new List<object>();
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
                        { "floorTileId", floorTile[idx] },
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "schemaVersion", 1 },
                { "isModularCustomScene", true },
                { "levelId", levelId },
                { "width", width },
                { "height", height },
                { "cellLength", cellLength },
                { "lightingPreset", lightingPreset },
                { "requiredPacks", new[] { "kits/custom_kit" } },
                { "objects", new object[0] },
                { "lightmaps", new object[0] },
                { "modularTiles", tiles.ToArray() },
                { "modularProps", props.ToArray() },
            };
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
            if (startIdx < 0 || startIdx >= visited.Length || !walkable[startIdx])
            {
                return visited;
            }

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
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                    {
                        continue;
                    }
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
            if (IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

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
            if (IsReservedWindowsDeviceName(sanitized))
            {
                return string.Empty;
            }
            return sanitized;
        }

        private static bool IsReservedWindowsDeviceName(string name)
        {
            if (IsNullOrWhiteSpace(name)) return false;
            var low = name.ToLowerInvariant();
            if (low == "con" || low == "prn" || low == "aux" || low == "nul")
            {
                return true;
            }
            if (low.Length == 4 && (low.StartsWith("com") || low.StartsWith("lpt")) && low[3] >= '1' && low[3] <= '9')
            {
                return true;
            }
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
            if (raw == null)
            {
                return 0;
            }
            var s = raw as string;
            if (s != null)
            {
                var low = s.Trim().ToLowerInvariant();
                if (low == "full" || low == "high" || low == "2")
                {
                    return 2;
                }
                if (low == "half" || low == "low" || low == "1")
                {
                    return 1;
                }
                return 0;
            }
            try
            {
                return ClampInt(Convert.ToInt32(raw, CultureInfo.InvariantCulture), 0, 2);
            }
            catch
            {
                return 0;
            }
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v))
            {
                return v as Dictionary<string, object>;
            }
            return null;
        }

        private static ArrayList GetList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null)
            {
                return null;
            }
            var al = v as ArrayList;
            if (al != null)
            {
                return al;
            }
            var arr = v as object[];
            if (arr != null)
            {
                return new ArrayList(arr);
            }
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
            if (list == null)
            {
                return new string[0];
            }
            var res = new List<string>();
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    var s = Convert.ToString(list[i], CultureInfo.InvariantCulture);
                    if (!IsNullOrWhiteSpace(s))
                    {
                        res.Add(s.Trim());
                    }
                }
            }
            return res.ToArray();
        }

        private static int GetInt(Dictionary<string, object> d, string key, int defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try
                {
                    return Convert.ToInt32(v, CultureInfo.InvariantCulture);
                }
                catch
                {
                }
            }
            return defaultValue;
        }

        private static ulong GetULong(Dictionary<string, object> d, string key, ulong defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try
                {
                    return Convert.ToUInt64(v, CultureInfo.InvariantCulture);
                }
                catch
                {
                }
            }
            return defaultValue;
        }

        private static float GetFloat(Dictionary<string, object> d, string key, float defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try
                {
                    return Convert.ToSingle(v, CultureInfo.InvariantCulture);
                }
                catch
                {
                }
            }
            return defaultValue;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool defaultValue)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try
                {
                    return Convert.ToBoolean(v, CultureInfo.InvariantCulture);
                }
                catch
                {
                }
            }
            return defaultValue;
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
