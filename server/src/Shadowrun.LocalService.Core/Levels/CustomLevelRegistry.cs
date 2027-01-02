using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Cliffhanger.SRO.ServerClientCommons.Gameworld;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.StaticGameData;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization;
using SRO.Core.Compatibility.Utilities;

namespace Shadowrun.LocalService.Core.Levels
{
    public sealed class CustomLevelMetadata
    {
        public string LevelId { get; set; }
        public string MapName { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string AuthorAccountId { get; set; }
        public string AuthorDisplayName { get; set; }
        public string Status { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Difficulty { get; set; }
        public string LightingPreset { get; set; }
        public string BaseLevelPack { get; set; }
        public string OriginalLevel { get; set; }
        public string[] SupportedModes { get; set; }
        public string PackSha12 { get; set; }
        public int PackSizeBytes { get; set; }
        public string CreatedUtc { get; set; }
        public string UpdatedUtc { get; set; }
    }

    public sealed class CustomLevelRegistry
    {
        public const string CustomMapPrefix = "custom:";
        public const int MaxLevelsPerAuthor = 50;
        public const int MaxLevelsPerAdmin = 500;

        public static CustomLevelRegistry Shared { get; private set; }

        private static readonly JavaScriptSerializer Json = CreateSerializer();
        private readonly object _lock = new object();
        private readonly string _rootDir;
        private readonly string _streamingAssetsLevelsDir;
        private readonly RequestLogger _logger;

        private static JavaScriptSerializer CreateSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            return s;
        }

        public CustomLevelRegistry(LocalServiceOptions options, RequestLogger logger)
        {
            _logger = logger;
            _rootDir = options != null && !IsNullOrWhiteSpace(options.CustomLevelsDir)
                ? options.CustomLevelsDir
                : Path.Combine(Path.Combine(Directory.GetCurrentDirectory(), "data"), "custom-levels");
            _streamingAssetsLevelsDir = options != null && !IsNullOrWhiteSpace(options.StreamingAssetsDir)
                ? Path.Combine(options.StreamingAssetsDir, "levels")
                : null;

            try
            {
                if (!Directory.Exists(_rootDir))
                {
                    Directory.CreateDirectory(_rootDir);
                }
            }
            catch
            {
            }

            Shared = this;
        }

        public static bool IsCustomMapName(string mapName)
        {
            return !IsNullOrWhiteSpace(mapName)
                && mapName.Trim().StartsWith(CustomMapPrefix, StringComparison.OrdinalIgnoreCase);
        }

        public static string ExtractLevelId(string mapNameOrId)
        {
            if (IsNullOrWhiteSpace(mapNameOrId))
            {
                return string.Empty;
            }
            return CustomLevelCompiler.SanitizeLevelId(mapNameOrId);
        }

        public List<CustomLevelMetadata> ListLevels(Guid callerAccountId, bool includeAllForAdmin)
        {
            var results = new List<CustomLevelMetadata>();
            var callerIdStr = callerAccountId != Guid.Empty ? callerAccountId.ToString("D") : string.Empty;

            lock (_lock)
            {
                if (!Directory.Exists(_rootDir))
                {
                    return results;
                }

                string[] dirs;
                try
                {
                    dirs = Directory.GetDirectories(_rootDir);
                }
                catch
                {
                    return results;
                }

                for (var i = 0; i < dirs.Length; i++)
                {
                    var metaPath = Path.Combine(dirs[i], "meta.json");
                    if (!File.Exists(metaPath))
                    {
                        continue;
                    }

                    try
                    {
                        var meta = Json.Deserialize<CustomLevelMetadata>(File.ReadAllText(metaPath, Encoding.UTF8));
                        if (meta == null || IsNullOrWhiteSpace(meta.LevelId))
                        {
                            continue;
                        }

                        var isPublished = string.Equals(meta.Status, "Published", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(meta.Status, "Featured", StringComparison.OrdinalIgnoreCase);
                        var isAuthor = !IsNullOrWhiteSpace(callerIdStr)
                            && string.Equals(meta.AuthorAccountId, callerIdStr, StringComparison.OrdinalIgnoreCase);

                        if (includeAllForAdmin || isPublished || isAuthor)
                        {
                            results.Add(meta);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            results.Sort(delegate(CustomLevelMetadata a, CustomLevelMetadata b)
            {
                return string.Compare(b.UpdatedUtc ?? string.Empty, a.UpdatedUtc ?? string.Empty, StringComparison.Ordinal);
            });
            return results;
        }

        public CustomLevelMetadata GetMetadata(string levelIdOrMapName)
        {
            var id = ExtractLevelId(levelIdOrMapName);
            if (IsNullOrWhiteSpace(id))
            {
                return null;
            }

            lock (_lock)
            {
                var metaPath = Path.Combine(GetLevelDir(id), "meta.json");
                if (!File.Exists(metaPath))
                {
                    return null;
                }

                try
                {
                    return Json.Deserialize<CustomLevelMetadata>(File.ReadAllText(metaPath, Encoding.UTF8));
                }
                catch
                {
                    return null;
                }
            }
        }

        public string GetSourceJson(string levelIdOrMapName)
        {
            var id = ExtractLevelId(levelIdOrMapName);
            if (IsNullOrWhiteSpace(id))
            {
                return null;
            }

            lock (_lock)
            {
                var srcPath = Path.Combine(GetLevelDir(id), "source.brlevel.json");
                if (!File.Exists(srcPath))
                {
                    return null;
                }

                try
                {
                    return File.ReadAllText(srcPath, Encoding.UTF8);
                }
                catch
                {
                    return null;
                }
            }
        }

        public bool TryGetPackBytes(string levelIdOrMapName, out byte[] packBytes, out string sha12)
        {
            packBytes = null;
            sha12 = null;
            var id = ExtractLevelId(levelIdOrMapName);
            if (IsNullOrWhiteSpace(id))
            {
                return false;
            }

            lock (_lock)
            {
                var dir = GetLevelDir(id);
                var packPath = Path.Combine(dir, "pack.brpack");
                if (!File.Exists(packPath))
                {
                    return false;
                }

                try
                {
                    packBytes = File.ReadAllBytes(packPath);
                    var meta = GetMetadata(id);
                    sha12 = meta != null ? meta.PackSha12 : string.Empty;
                    return packBytes != null && packBytes.Length > 0;
                }
                catch
                {
                    return false;
                }
            }
        }

        public static bool CanCallerRead(CustomLevelMetadata meta, Guid callerAccountId, bool isAdmin)
        {
            if (meta == null)
            {
                return false;
            }
            if (isAdmin)
            {
                return true;
            }
            if (string.Equals(meta.Status, "Published", StringComparison.OrdinalIgnoreCase)
                || string.Equals(meta.Status, "Featured", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var callerIdStr = callerAccountId != Guid.Empty ? callerAccountId.ToString("D") : string.Empty;
            return !IsNullOrWhiteSpace(callerIdStr)
                && string.Equals(meta.AuthorAccountId, callerIdStr, StringComparison.OrdinalIgnoreCase);
        }

        public static bool CanCallerModify(CustomLevelMetadata meta, Guid callerAccountId, bool isAdmin)
        {
            if (meta == null)
            {
                return false;
            }
            if (isAdmin)
            {
                return true;
            }
            var callerIdStr = callerAccountId != Guid.Empty ? callerAccountId.ToString("D") : string.Empty;
            return !IsNullOrWhiteSpace(callerIdStr)
                && string.Equals(meta.AuthorAccountId, callerIdStr, StringComparison.OrdinalIgnoreCase);
        }

        public Dictionary<string, object> UploadAndCompile(
            Guid authorAccountId,
            string authorDisplayName,
            string forcedLevelId,
            string sourceJson,
            bool isAdmin = false)
        {
            var compile = CustomLevelCompiler.Compile(sourceJson, forcedLevelId, _streamingAssetsLevelsDir);
            if (!compile.Ok)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "CompileFailed" },
                    { "message", compile.Error ?? "Custom level compilation failed." },
                };
            }

            var nowIso = RequestLogger.UtcNowIso();
            CustomLevelMetadata meta;

            lock (_lock)
            {
                var existing = GetMetadata(compile.LevelId);
                if (existing != null && !CanCallerModify(existing, authorAccountId, isAdmin))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "Forbidden" },
                        { "message", "You do not own this custom level." },
                    };
                }

                if (existing == null)
                {
                    var authorLevels = ListLevels(authorAccountId, false);
                    var ownedCount = 0;
                    var authorStr = authorAccountId.ToString("D");
                    for (var i = 0; i < authorLevels.Count; i++)
                    {
                        if (string.Equals(authorLevels[i].AuthorAccountId, authorStr, StringComparison.OrdinalIgnoreCase))
                        {
                            ownedCount++;
                        }
                    }
                    var cap = isAdmin ? MaxLevelsPerAdmin : MaxLevelsPerAuthor;
                    if (ownedCount >= cap)
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "QuotaExceeded" },
                            { "message", string.Format("Custom level limit ({0}) reached.", cap) },
                        };
                    }
                }

                try
                {
                    var dir = GetLevelDir(compile.LevelId);
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    meta = new CustomLevelMetadata
                    {
                        LevelId = compile.LevelId,
                        MapName = CustomMapPrefix + compile.LevelId,
                        Title = compile.Title,
                        Description = compile.Description,
                        AuthorAccountId = existing != null && !IsNullOrWhiteSpace(existing.AuthorAccountId)
                            ? existing.AuthorAccountId
                            : authorAccountId.ToString("D"),
                        AuthorDisplayName = existing != null && !IsNullOrWhiteSpace(existing.AuthorDisplayName)
                            ? existing.AuthorDisplayName
                            : (authorDisplayName ?? string.Empty),
                        Status = existing != null && !IsNullOrWhiteSpace(existing.Status) ? existing.Status : "Published",
                        Width = compile.Width,
                        Height = compile.Height,
                        Difficulty = compile.Difficulty,
                        LightingPreset = compile.LightingPreset,
                        BaseLevelPack = compile.BaseLevelPack ?? string.Empty,
                        OriginalLevel = compile.OriginalLevel ?? string.Empty,
                        SupportedModes = compile.SupportedModes,
                        PackSha12 = compile.PackSha12,
                        PackSizeBytes = compile.BrPackBytes != null ? compile.BrPackBytes.Length : 0,
                        CreatedUtc = existing != null && !IsNullOrWhiteSpace(existing.CreatedUtc) ? existing.CreatedUtc : nowIso,
                        UpdatedUtc = nowIso,
                    };

                    File.WriteAllText(Path.Combine(dir, "source.brlevel.json"), sourceJson, Encoding.UTF8);
                    File.WriteAllText(Path.Combine(dir, "mapdata.json"), compile.MapDataJson, Encoding.UTF8);
                    File.WriteAllText(Path.Combine(dir, "mission.json"), compile.MissionJson, Encoding.UTF8);
                    File.WriteAllText(Path.Combine(dir, "scene.json"), compile.SceneJson, Encoding.UTF8);
                    File.WriteAllBytes(Path.Combine(dir, "pack.brpack"), compile.BrPackBytes);
                    File.WriteAllText(Path.Combine(dir, "meta.json"), Json.Serialize(meta), Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "StorageFailed" },
                        { "message", "Failed to save compiled custom level: " + ex.Message },
                    };
                }
            }

            if (_logger != null)
            {
                _logger.Log(new
                {
                    ts = nowIso,
                    type = "custom-level-uploaded",
                    levelId = meta.LevelId,
                    mapName = meta.MapName,
                    authorAccountId = authorAccountId.ToString("D"),
                    width = meta.Width,
                    height = meta.Height,
                    packSizeBytes = meta.PackSizeBytes,
                    packSha12 = meta.PackSha12,
                });
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "level", ToDto(meta) },
                { "warnings", compile.Warnings ?? new string[0] },
            };
        }

        public Dictionary<string, object> SetStatus(string levelIdOrMapName, string status, Guid callerAccountId, bool isAdmin)
        {
            var id = ExtractLevelId(levelIdOrMapName);
            if (IsNullOrWhiteSpace(id))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "InvalidLevelId" }, { "message", "Invalid level ID." } };
            }

            var normalized = (status ?? string.Empty).Trim();
            if (!string.Equals(normalized, "Draft", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalized, "Unlisted", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalized, "Published", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalized, "Featured", StringComparison.OrdinalIgnoreCase))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "InvalidStatus" }, { "message", "Status must be Draft, Unlisted, Published, or Featured." } };
            }

            if (string.Equals(normalized, "Featured", StringComparison.OrdinalIgnoreCase) && !isAdmin)
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "Forbidden" }, { "message", "Only administrators can feature custom levels." } };
            }

            lock (_lock)
            {
                var meta = GetMetadata(id);
                if (meta == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Custom level not found." } };
                }
                if (!CanCallerModify(meta, callerAccountId, isAdmin))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "Forbidden" }, { "message", "You do not own this custom level." } };
                }

                meta.Status = normalized;
                meta.UpdatedUtc = RequestLogger.UtcNowIso();
                File.WriteAllText(Path.Combine(GetLevelDir(id), "meta.json"), Json.Serialize(meta), Encoding.UTF8);

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "level", ToDto(meta) },
                };
            }
        }

        public Dictionary<string, object> DeleteLevel(string levelIdOrMapName, Guid callerAccountId, bool isAdmin)
        {
            var id = ExtractLevelId(levelIdOrMapName);
            if (IsNullOrWhiteSpace(id))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "InvalidLevelId" }, { "message", "Invalid level ID." } };
            }

            lock (_lock)
            {
                var meta = GetMetadata(id);
                var dir = GetLevelDir(id);
                if (meta == null || !Directory.Exists(dir))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Custom level not found." } };
                }
                if (!CanCallerModify(meta, callerAccountId, isAdmin))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "Forbidden" }, { "message", "You do not own this custom level." } };
                }

                Directory.Delete(dir, true);
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "levelId", id },
                };
            }
        }

        public bool TryLoadForSimulation(string mapName, IStaticData staticData, out MissionDefinition missionDefinition, out ILevelData levelData)
        {
            missionDefinition = null;
            levelData = null;

            if (!IsCustomMapName(mapName))
            {
                return false;
            }

            var id = ExtractLevelId(mapName);
            if (IsNullOrWhiteSpace(id))
            {
                return false;
            }

            lock (_lock)
            {
                var dir = GetLevelDir(id);
                var mapDataPath = Path.Combine(dir, "mapdata.json");
                if (!File.Exists(mapDataPath))
                {
                    return false;
                }

                var meta = GetMetadata(id);
                var serializer = new SceneObjectDataFileSerializer<Level>(JsonFxSerializerProvider.Current, new FileSystem());
                var serializableLevel = serializer.LoadFromFile(mapDataPath);
                if (serializableLevel == null)
                {
                    return false;
                }

                levelData = LevelData.CreateFromSerializableLevel(CustomMapPrefix + id, serializableLevel);

                // Prefer matching the original campaign MissionDefinition when BaseLevelPack/OriginalLevel is set
                MissionDefinition templateMission = null;
                if (staticData != null && staticData.Globals != null && staticData.Globals.MissionData != null && staticData.Globals.MissionData.MissionDefinitions != null)
                {
                    var matchKey = meta != null && !IsNullOrWhiteSpace(meta.BaseLevelPack)
                        ? meta.BaseLevelPack.Trim()
                        : (meta != null && !IsNullOrWhiteSpace(meta.OriginalLevel) ? meta.OriginalLevel.Trim() : string.Empty);
                    if (!IsNullOrWhiteSpace(matchKey))
                    {
                        templateMission = staticData.Globals.MissionData.MissionDefinitions.FirstOrDefault(m =>
                            m != null && (string.Equals(m.Level, matchKey, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(m.Name, matchKey, StringComparison.OrdinalIgnoreCase)));
                    }
                    if (templateMission == null)
                    {
                        templateMission = staticData.Globals.MissionData.MissionDefinitions.FirstOrDefault(m => m != null && m.Factions != null && m.Factions.Length > 0);
                    }
                }

                missionDefinition = new MissionDefinition
                {
                    Name = CustomMapPrefix + id,
                    Level = CustomMapPrefix + id,
                    DisplayName = meta != null && !IsNullOrWhiteSpace(meta.Title) ? meta.Title : id,
                    Description = meta != null ? (meta.Description ?? string.Empty) : string.Empty,
                    Difficulty = meta != null ? meta.Difficulty : (templateMission != null ? templateMission.Difficulty : 1),
                    Factions = templateMission != null && templateMission.Factions != null ? templateMission.Factions : new PlayingFactions[0],
                    SupportedPlaymodes = templateMission != null && templateMission.SupportedPlaymodes != null ? templateMission.SupportedPlaymodes : new MissionPlaymode[0],
                    DialogsFromTheOff = templateMission != null && templateMission.DialogsFromTheOff != null ? templateMission.DialogsFromTheOff : new DialogFromTheOff[0],
                    GoalTexts = templateMission != null && templateMission.GoalTexts != null ? templateMission.GoalTexts : new GoalText[0],
                };
                return true;
            }
        }

        public static Dictionary<string, object> ToDto(CustomLevelMetadata m)
        {
            if (m == null)
            {
                return new Dictionary<string, object>();
            }
            return new Dictionary<string, object>
            {
                { "levelId", m.LevelId ?? string.Empty },
                { "mapName", m.MapName ?? (CustomMapPrefix + (m.LevelId ?? string.Empty)) },
                { "title", m.Title ?? string.Empty },
                { "description", m.Description ?? string.Empty },
                { "authorAccountId", m.AuthorAccountId ?? string.Empty },
                { "authorDisplayName", m.AuthorDisplayName ?? string.Empty },
                { "status", m.Status ?? "Published" },
                { "width", m.Width },
                { "height", m.Height },
                { "difficulty", m.Difficulty },
                { "lightingPreset", m.LightingPreset ?? "NeonNight" },
                { "baseLevelPack", m.BaseLevelPack ?? string.Empty },
                { "originalLevel", m.OriginalLevel ?? string.Empty },
                { "supportedModes", m.SupportedModes ?? new[] { "Coop", "Adversarial", "GM" } },
                { "packSha12", m.PackSha12 ?? string.Empty },
                { "packSizeBytes", m.PackSizeBytes },
                { "createdUtc", m.CreatedUtc ?? string.Empty },
                { "updatedUtc", m.UpdatedUtc ?? string.Empty },
            };
        }

        private string GetLevelDir(string sanitizedId)
        {
            return Path.Combine(_rootDir, sanitizedId);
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
