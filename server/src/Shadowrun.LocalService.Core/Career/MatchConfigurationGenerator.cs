using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cliffhanger.Core.Compatibility.Loading;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.StaticGameData;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization;
using Cliffhanger.SRO.ServerClientCommons;
using Cliffhanger.SRO.ServerClientCommons.Definitions;
using Cliffhanger.SRO.ServerClientCommons.Matchmaking;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Levels;
using Shadowrun.LocalService.Core.Persistence;

namespace Shadowrun.LocalService.Core.Career
{
    public sealed class MatchConfigurationGenerator
    {
        private const int DefaultTeamCount = 16;

        private readonly RequestLogger _logger;
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, string> _cache = new Dictionary<string, string>(StringComparer.Ordinal);

        public MatchConfigurationGenerator(RequestLogger logger)
        {
            _logger = logger;
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, string characterName)
        {
            if (IsNullOrWhiteSpace(mapName))
            {
                mapName = "1_010_Prologue";
            }

            if (identityGuid == Guid.Empty)
            {
                identityGuid = Guid.NewGuid();
            }
            if (careerIndex < 0)
            {
                careerIndex = 0;
            }
            if (IsNullOrWhiteSpace(characterName))
            {
                characterName = "OfflineRunner";
            }

            lock (_cacheLock)
            {
                var cacheKey = mapName + "|" + identityGuid.ToString() + "|" + careerIndex.ToString() + "|" + characterName;
                string cached;
                if (_cache.TryGetValue(cacheKey, out cached) && !IsNullOrWhiteSpace(cached))
                {
                    return cached;
                }

                var generated = Generate(mapName, identityGuid, careerIndex, characterName);
                if (!IsNullOrWhiteSpace(generated))
                {
                    _cache[cacheKey] = generated;
                    return generated;
                }

                _cache[cacheKey] = string.Empty;
                return string.Empty;
            }
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, string characterName, ulong playerId)
        {
            if (IsNullOrWhiteSpace(mapName))
            {
                mapName = "1_010_Prologue";
            }

            if (identityGuid == Guid.Empty)
            {
                identityGuid = Guid.NewGuid();
            }
            if (careerIndex < 0)
            {
                careerIndex = 0;
            }
            if (IsNullOrWhiteSpace(characterName))
            {
                characterName = "OfflineRunner";
            }
            if (playerId == 0UL)
            {
                playerId = 1UL;
            }

            lock (_cacheLock)
            {
                var cacheKey = mapName + "|" + identityGuid.ToString() + "|" + careerIndex.ToString() + "|" + characterName + "|" + playerId.ToString();
                string cached;
                if (_cache.TryGetValue(cacheKey, out cached) && !IsNullOrWhiteSpace(cached))
                {
                    return cached;
                }

                var generated = Generate(mapName, identityGuid, careerIndex, characterName, null, null, playerId);
                if (!IsNullOrWhiteSpace(generated))
                {
                    _cache[cacheKey] = generated;
                    return generated;
                }

                _cache[cacheKey] = string.Empty;
                return string.Empty;
            }
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, string characterName, PlayerCharacterSnapshot[] selectedHenchmen)
        {
            // Selections can change frequently (team selection UI); keep this uncached to avoid stale rosters.
            return Generate(mapName, identityGuid, careerIndex, characterName, null, selectedHenchmen);
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, string characterName, PlayerCharacterSnapshot[] selectedHenchmen, ulong playerId)
        {
            // Selections can change frequently (team selection UI); keep this uncached to avoid stale rosters.
            return Generate(mapName, identityGuid, careerIndex, characterName, null, selectedHenchmen, playerId);
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, CareerSlot slot)
        {
            var name = slot != null ? slot.CharacterName : null;
            if (IsNullOrWhiteSpace(name))
            {
                name = "OfflineRunner";
            }

            if (IsNullOrWhiteSpace(mapName))
            {
                mapName = "1_010_Prologue";
            }

            if (identityGuid == Guid.Empty)
            {
                identityGuid = Guid.NewGuid();
            }

            if (careerIndex < 0)
            {
                careerIndex = 0;
            }

            var bodytype = slot != null ? slot.Bodytype : 0UL;
            var skin = slot != null ? slot.SkinTextureIndex : 0;
            var story = slot != null ? slot.BackgroundStory : 0UL;
            var portraitPath = slot != null ? (slot.PortraitPath ?? string.Empty) : string.Empty;
            var voiceset = slot != null ? (slot.Voiceset ?? string.Empty) : string.Empty;
            var wants = slot != null && slot.WantsBackgroundChange;
            var equippedKey = BuildEquippedItemsKey(slot);
            var karma = slot != null ? slot.Karma : 0;
            var nuyen = slot != null ? slot.Nuyen : 0;

            lock (_cacheLock)
            {
                var cacheKey = mapName + "|" + identityGuid.ToString() + "|" + careerIndex.ToString() + "|" + name + "|" + bodytype.ToString() + "|" + skin.ToString() + "|" + story.ToString() + "|" + portraitPath + "|" + voiceset + "|" + (wants ? "1" : "0") + "|" + karma.ToString() + "|" + nuyen.ToString() + "|" + equippedKey;
                string cached;
                if (_cache.TryGetValue(cacheKey, out cached) && !IsNullOrWhiteSpace(cached))
                {
                    return cached;
                }

                var generated = Generate(mapName, identityGuid, careerIndex, name, slot);
                if (!IsNullOrWhiteSpace(generated))
                {
                    _cache[cacheKey] = generated;
                    return generated;
                }

                _cache[cacheKey] = string.Empty;
                return string.Empty;
            }
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, CareerSlot slot, PlayerCharacterSnapshot[] selectedHenchmen)
        {
            // Selections can change frequently (team selection UI); keep this uncached to avoid stale rosters.
            return Generate(mapName, identityGuid, careerIndex, slot != null ? slot.CharacterName : null, slot, selectedHenchmen);
        }

        public string GetCompressedMatchConfiguration(string mapName, Guid identityGuid, int careerIndex, CareerSlot slot, PlayerCharacterSnapshot[] selectedHenchmen, ulong playerId)
        {
            // Selections can change frequently (team selection UI); keep this uncached to avoid stale rosters.
            return Generate(mapName, identityGuid, careerIndex, slot != null ? slot.CharacterName : null, slot, selectedHenchmen, playerId);
        }

        public string GetCompressedCoopMatchConfiguration(string mapName,
            Guid identityGuidA, int careerIndexA, CareerSlot slotA,
            Guid identityGuidB, int careerIndexB, CareerSlot slotB)
        {
            // Coop rosters are dynamic and depend on multiple careers; keep uncached.
            return GenerateCoop(mapName,
                new Guid[] { identityGuidA, identityGuidB },
                new int[] { careerIndexA, careerIndexB },
                new CareerSlot[] { slotA, slotB });
        }

        public string GetCompressedCoopMatchConfiguration(string mapName,
            Guid identityGuidA, int careerIndexA, CareerSlot slotA, ulong playerIdA,
            Guid identityGuidB, int careerIndexB, CareerSlot slotB, ulong playerIdB)
        {
            return GenerateCoop(mapName,
                new Guid[] { identityGuidA, identityGuidB },
                new int[] { careerIndexA, careerIndexB },
                new CareerSlot[] { slotA, slotB },
                new ulong[] { playerIdA, playerIdB });
        }

        public string GetCompressedCoopMatchConfiguration(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots)
        {
            // Coop rosters are dynamic and depend on multiple careers; keep uncached.
            return GenerateCoop(mapName, identityGuids, careerIndices, slots);
        }

        public string GetCompressedCoopMatchConfiguration(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots, ulong[] playerIds)
        {
            // Coop rosters are dynamic and depend on multiple careers; keep uncached.
            return GenerateCoop(mapName, identityGuids, careerIndices, slots, playerIds);
        }

        public string GetCompressedCoopMatchConfiguration(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots, ulong[] playerIds, PlayerCharacterSnapshot[][] selectedHenchmenPerPlayer)
        {
            // Coop rosters are dynamic and depend on multiple careers; keep uncached.
            return GenerateCoop(mapName, identityGuids, careerIndices, slots, playerIds, selectedHenchmenPerPlayer);
        }

        private string Generate(string mapName, Guid identityGuid, int careerIndex, string characterName)
        {
            return Generate(mapName, identityGuid, careerIndex, characterName, null, null, 1UL);
        }

        private string Generate(string mapName, Guid identityGuid, int careerIndex, string characterName, CareerSlot slot)
        {
            return Generate(mapName, identityGuid, careerIndex, characterName, slot, null, 1UL);
        }

        private string Generate(string mapName, Guid identityGuid, int careerIndex, string characterName, CareerSlot slot, PlayerCharacterSnapshot[] selectedHenchmen)
        {
            return Generate(mapName, identityGuid, careerIndex, characterName, slot, selectedHenchmen, 1UL);
        }

        private string Generate(string mapName, Guid identityGuid, int careerIndex, string characterName, CareerSlot slot, PlayerCharacterSnapshot[] selectedHenchmen, ulong playerId)
        {
            try
            {
                if (playerId == 0UL)
                {
                    playerId = 1UL;
                }

                var matchConfig = new MatchConfiguration();

                var pcInv = new PlayerCharacterInventory();
                var primaryItemId = (slot != null && !IsNullOrWhiteSpace(slot.PrimaryWeaponItemId)) ? slot.PrimaryWeaponItemId : PlayerCharacterDefaultValues.PrimaryWeapon;
                var primaryKey = slot != null ? slot.PrimaryWeaponInventoryKey : 0;
                var primaryQuality = slot != null ? slot.PrimaryWeaponQuality : 0;
                var primaryFlavour = slot != null ? slot.PrimaryWeaponFlavour : -1;
                pcInv.PrimaryWeapon = CreateItemWithId(primaryItemId, primaryKey, primaryQuality, primaryFlavour);

                var secondaryItemId = (slot != null && !IsNullOrWhiteSpace(slot.SecondaryWeaponItemId)) ? slot.SecondaryWeaponItemId : PlayerCharacterDefaultValues.SecondaryWeapon;
                var secondaryKey = slot != null ? slot.SecondaryWeaponInventoryKey : 1;
                var secondaryQuality = slot != null ? slot.SecondaryWeaponQuality : 0;
                var secondaryFlavour = slot != null ? slot.SecondaryWeaponFlavour : -1;
                pcInv.SecondaryWeapon = CreateItemWithId(secondaryItemId, secondaryKey, secondaryQuality, secondaryFlavour);

                var armorItemId = (slot != null && !IsNullOrWhiteSpace(slot.ArmorItemId)) ? slot.ArmorItemId : PlayerCharacterDefaultValues.Armor;
                var armorKey = slot != null ? slot.ArmorInventoryKey : 2;
                var armorQuality = slot != null ? slot.ArmorQuality : 0;
                var armorFlavour = slot != null ? slot.ArmorFlavour : -1;
                pcInv.Armor = CreateItemWithId(armorItemId, armorKey, armorQuality, armorFlavour);

#pragma warning disable 618 // PlayerCharacterSnapshot() is obsolete; recommended factory is in unavailable server-side DLLs.
                var pcs = new PlayerCharacterSnapshot();
#pragma warning restore 618
                pcs.CharacterName = characterName;
                pcs.CharacterIdentifier = identityGuid.ToString() + ":" + careerIndex.ToString();
                // Keep consistent with static-data/globals.json Version=48.
                pcs.DataVersion = 48;
                pcs.PlayerCharacterInventory = pcInv;
                pcs.SkillTreeDefinitions = new Dictionary<string, string[]>(StringComparer.Ordinal);
                if (slot != null && slot.SkillTreeDefinitions != null && slot.SkillTreeDefinitions.Count > 0)
                {
                    foreach (var kvp in slot.SkillTreeDefinitions)
                    {
                        if (string.IsNullOrEmpty(kvp.Key) || kvp.Value == null)
                        {
                            continue;
                        }
                        pcs.SkillTreeDefinitions[kvp.Key] = kvp.Value;
                    }
                }
                pcs.Wallet = new Wallet();
                pcs.Wallet.Reset(CurrencyId.Karma, slot != null ? slot.Karma : 0, slot != null ? slot.SpentKarma : 0);
                pcs.Wallet.Reset(CurrencyId.Nuyen, slot != null ? slot.Nuyen : 0, 0);
                pcs.PortraitPath = (slot != null && !IsNullOrWhiteSpace(slot.PortraitPath)) ? slot.PortraitPath : PlayerCharacterDefaultValues.PortraitPath;
                pcs.Voiceset = (slot != null && !IsNullOrWhiteSpace(slot.Voiceset)) ? slot.Voiceset : PlayerCharacterDefaultValues.Voiceset;
                pcs.Bodytype = (slot != null && slot.Bodytype != 0UL) ? slot.Bodytype : PlayerCharacterDefaultValues.Bodytype;
                pcs.SkinTextureIndex = (slot != null) ? slot.SkinTextureIndex : PlayerCharacterDefaultValues.SkinTextureIndex;
                pcs.BackgroundStory = (slot != null && slot.BackgroundStory != 0UL) ? slot.BackgroundStory : PlayerCharacterDefaultValues.BackgroundStory;
                pcs.WantsBackgroundChange = slot != null && slot.WantsBackgroundChange;

                if (slot != null && slot.EquippedItems != null && slot.EquippedItems.Count > 0)
                {
                    ApplyEquippedItems(pcInv, slot.EquippedItems, slot.ItemPossessions);
                }

                var humanPlayer = new HumanPlayer();
                humanPlayer.AccountHash = identityGuid.ToString();
                humanPlayer.ID = playerId;
                humanPlayer.PlayerCharacterSnapshot = pcs;
                humanPlayer.Henchmen = selectedHenchmen ?? new PlayerCharacterSnapshot[0];

                var teams = new List<Team>();
                for (var i = 0; i < DefaultTeamCount; i++)
                {
                    if (i == 0)
                    {
                        var team = new Team(humanPlayer);
                        team.ID = i;
                        teams.Add(team);
                    }
                    else
                    {
                        var ai = new AIControlledPlayer();
                        ai.ID = (ulong)(i + 1);
                        var team = new Team(ai);
                        team.ID = i;
                        teams.Add(team);
                    }
                }

                matchConfig.Mapname = mapName;
                matchConfig.Teams = teams;

                var blob = MissionSerializer.SerializeMatchConfiguration(matchConfig);

                if (IsNullOrWhiteSpace(blob))
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "match-config-generate",
                        status = "failed",
                        reason = "serializer-returned-empty",
                        mapName = mapName,
                    });
                    return null;
                }

                Convert.FromBase64String(blob);

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "ok",
                    blobLength = blob.Length,
                    teamsCount = DefaultTeamCount,
                    mapName = mapName,
                    skillTrees = pcs != null && pcs.SkillTreeDefinitions != null ? pcs.SkillTreeDefinitions.Count : 0,
                    managedDir = "Dependencies",
                });
                return blob;
            }
            catch (Exception ex)
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "failed",
                    reason = "reflection-exception",
                    mapName = mapName,
                    message = ex.Message,
                });
                return null;
            }
        }

        private string GenerateCoop(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots)
        {
            return GenerateCoop(mapName, identityGuids, careerIndices, slots, null, null);
        }

        private string GenerateCoop(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots, ulong[] playerIds)
        {
            return GenerateCoop(mapName, identityGuids, careerIndices, slots, playerIds, null);
        }

        private string GenerateCoop(string mapName, Guid[] identityGuids, int[] careerIndices, CareerSlot[] slots, ulong[] playerIds, PlayerCharacterSnapshot[][] selectedHenchmenPerPlayer)
        {
            try
            {
                if (IsNullOrWhiteSpace(mapName))
                {
                    mapName = "1_010_Prologue";
                }

                if (identityGuids == null || identityGuids.Length == 0)
                {
                    identityGuids = new Guid[] { Guid.NewGuid() };
                }
                if (careerIndices == null || careerIndices.Length != identityGuids.Length)
                {
                    careerIndices = new int[identityGuids.Length];
                }
                if (slots == null || slots.Length != identityGuids.Length)
                {
                    slots = new CareerSlot[identityGuids.Length];
                }

                for (var i = 0; i < identityGuids.Length; i++)
                {
                    if (identityGuids[i] == Guid.Empty)
                    {
                        identityGuids[i] = Guid.NewGuid();
                    }
                    if (careerIndices[i] < 0)
                    {
                        careerIndices[i] = 0;
                    }
                }

                var matchConfig = new MatchConfiguration();

                var coopPlayers = new List<IPlayer>();
                for (var i = 0; i < identityGuids.Length; i++)
                {
                    var pcs = BuildPlayerSnapshot(identityGuids[i], careerIndices[i], slots[i]);
                    var human = new HumanPlayer();
                    human.AccountHash = identityGuids[i].ToString();
                    var id = (ulong)(i + 1);
                    if (playerIds != null && i < playerIds.Length && playerIds[i] != 0UL)
                    {
                        id = playerIds[i];
                    }
                    human.ID = id;
                    human.PlayerCharacterSnapshot = pcs;
                    if (selectedHenchmenPerPlayer != null
                        && i < selectedHenchmenPerPlayer.Length
                        && selectedHenchmenPerPlayer[i] != null)
                    {
                        human.Henchmen = selectedHenchmenPerPlayer[i];
                    }
                    else
                    {
                        human.Henchmen = new PlayerCharacterSnapshot[0];
                    }
                    coopPlayers.Add(human);
                }

                var teams = new List<Team>();

                // Team 0 contains all human players.
                var coopTeam = new Team(coopPlayers);
                coopTeam.ID = 0;
                teams.Add(coopTeam);

                // Remaining teams are AI; ensure player IDs are unique and non-overlapping.
                var nextId = 1UL;
                for (var i = 0; i < coopPlayers.Count; i++)
                {
                    var p = coopPlayers[i] as IPlayer;
                    if (p != null && p.ID >= nextId)
                    {
                        nextId = p.ID + 1;
                    }
                }
                if (nextId < (ulong)(identityGuids.Length + 1))
                {
                    nextId = (ulong)(identityGuids.Length + 1);
                }
                for (var i = 1; i < DefaultTeamCount; i++)
                {
                    var ai = new AIControlledPlayer();
                    ai.ID = nextId++;
                    var team = new Team(ai);
                    team.ID = i;
                    teams.Add(team);
                }

                matchConfig.Mapname = mapName;
                matchConfig.Teams = teams;

                var blob = MissionSerializer.SerializeMatchConfiguration(matchConfig);
                if (IsNullOrWhiteSpace(blob))
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "match-config-generate",
                        status = "failed",
                        reason = "serializer-returned-empty",
                        mapName = mapName,
                        coop = true,
                    });
                    return null;
                }

                // Validate base64.
                Convert.FromBase64String(blob);

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "ok",
                    blobLength = blob.Length,
                    teamsCount = DefaultTeamCount,
                    mapName = mapName,
                    coop = true,
                    humans = identityGuids.Length,
                    managedDir = "Dependencies",
                });

                return blob;
            }
            catch (Exception ex)
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "failed",
                    reason = "reflection-exception",
                    mapName = mapName,
                    coop = true,
                    message = ex.Message,
                });
                return null;
            }
        }

        public string GetCompressedAdversarialMatchConfiguration(
            string mapName,
            string staticDataDir,
            string streamingAssetsDir,
            Guid[] runnerIdentityGuids,
            int[] runnerCareerIndices,
            CareerSlot[] runnerSlots,
            ulong[] runnerPlayerIds,
            PlayerCharacterSnapshot[][] runnerSelectedHenchmen,
            Guid adversaryIdentityGuid,
            ulong adversaryPlayerId)
        {
            if (runnerIdentityGuids == null || runnerIdentityGuids.Length == 0 || adversaryIdentityGuid == Guid.Empty)
            {
                return null;
            }

            try
            {
                if (adversaryPlayerId == 0UL)
                {
                    adversaryPlayerId = 9000UL;
                }

                // Resolve positional indices and Team IDs of hostile teams from level TeamDefinitions (cached)
                Dictionary<int, int> hostileTeamIdByPos;
                if (!TryResolveHostileTeamPositions(mapName, staticDataDir, streamingAssetsDir, out hostileTeamIdByPos) || hostileTeamIdByPos.Count == 0)
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "match-config-generate",
                        status = "failed",
                        mode = "adversarial",
                        mapName = mapName,
                        reason = "hostile-team-lookup-failed",
                    });
                    return null;
                }

                var matchConfig = new MatchConfiguration();
                var runnerPlayers = new List<IPlayer>();
                for (var i = 0; i < runnerIdentityGuids.Length; i++)
                {
                    var guid = runnerIdentityGuids[i];
                    var cidx = (runnerCareerIndices != null && i < runnerCareerIndices.Length) ? runnerCareerIndices[i] : 0;
                    var slot = (runnerSlots != null && i < runnerSlots.Length) ? runnerSlots[i] : null;
                    var pid = (runnerPlayerIds != null && i < runnerPlayerIds.Length && runnerPlayerIds[i] != 0UL)
                        ? runnerPlayerIds[i]
                        : (ulong)(i + 1);

                    var human = new HumanPlayer();
                    human.AccountHash = guid.ToString();
                    human.ID = pid;
                    human.PlayerCharacterSnapshot = BuildPlayerSnapshot(guid, cidx, slot);
                    if (runnerSelectedHenchmen != null && i < runnerSelectedHenchmen.Length && runnerSelectedHenchmen[i] != null)
                    {
                        human.Henchmen = runnerSelectedHenchmen[i];
                    }
                    else
                    {
                        human.Henchmen = new PlayerCharacterSnapshot[0];
                    }
                    runnerPlayers.Add(human);
                }

                // Adversary human player (no Team-0 runner spawn; owns all hostile enemy teams)
                var adversaryHuman = new HumanPlayer();
                adversaryHuman.AccountHash = adversaryIdentityGuid.ToString();
                adversaryHuman.ID = adversaryPlayerId;
                adversaryHuman.PlayerCharacterSnapshot = BuildPlayerSnapshot(adversaryIdentityGuid, 0, null);
                adversaryHuman.Henchmen = new PlayerCharacterSnapshot[0];

                var teams = new List<Team>();
                var nextAiId = adversaryPlayerId + 1UL;
                for (var i = 0; i < runnerPlayers.Count; i++)
                {
                    if (runnerPlayers[i].ID >= nextAiId)
                    {
                        nextAiId = runnerPlayers[i].ID + 1UL;
                    }
                }

                for (var pos = 0; pos < DefaultTeamCount; pos++)
                {
                    if (pos == 0)
                    {
                        var team0 = new Team(runnerPlayers);
                        team0.ID = 0;
                        teams.Add(team0);
                    }
                    else if (hostileTeamIdByPos.ContainsKey(pos))
                    {
                        var advTeam = new Team(adversaryHuman);
                        advTeam.ID = hostileTeamIdByPos[pos];
                        teams.Add(advTeam);
                    }
                    else
                    {
                        var ai = new AIControlledPlayer();
                        ai.ID = nextAiId++;
                        var aiTeam = new Team(ai);
                        aiTeam.ID = pos;
                        teams.Add(aiTeam);
                    }
                }

                matchConfig.Mapname = mapName;
                matchConfig.Teams = teams;

                var blob = MissionSerializer.SerializeMatchConfiguration(matchConfig);
                if (IsNullOrWhiteSpace(blob))
                {
                    return null;
                }

                Convert.FromBase64String(blob);
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "ok",
                    mode = "adversarial",
                    mapName = mapName,
                    runners = runnerIdentityGuids.Length,
                    adversaryAccountId = adversaryIdentityGuid.ToString("D"),
                    adversaryPlayerId = adversaryPlayerId,
                    hostileTeamSlots = hostileTeamIdByPos.Count,
                });
                return blob;
            }
            catch (Exception ex)
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "match-config-generate",
                    status = "failed",
                    mode = "adversarial",
                    mapName = mapName,
                    message = ex.Message,
                });
                return null;
            }
        }

        private static readonly object HostileTeamCacheLock = new object();
        private static readonly Dictionary<string, Dictionary<int, int>> HostileTeamPosCache = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);

        private static bool TryResolveHostileTeamPositions(string mapName, string staticDataDir, string streamingAssetsDir, out Dictionary<int, int> hostileTeamIdByPos)
        {
            hostileTeamIdByPos = new Dictionary<int, int>();
            if (IsNullOrWhiteSpace(mapName))
            {
                return false;
            }

            var isCustom = CustomLevelRegistry.IsCustomMapName(mapName);
            if (!isCustom)
            {
                lock (HostileTeamCacheLock)
                {
                    Dictionary<int, int> cached;
                    if (HostileTeamPosCache.TryGetValue(mapName, out cached) && cached != null)
                    {
                        hostileTeamIdByPos = new Dictionary<int, int>(cached);
                        return hostileTeamIdByPos.Count > 0;
                    }
                }
            }

            try
            {
                Cliffhanger.SRO.ServerClientCommons.Gameworld.ILevelData levelData = null;
                if (isCustom && CustomLevelRegistry.Shared != null)
                {
                    Cliffhanger.SRO.ServerClientCommons.Metagameplay.MissionDefinition customMission;
                    CustomLevelRegistry.Shared.TryLoadForSimulation(mapName, null, out customMission, out levelData);
                }
                else if (!IsNullOrWhiteSpace(staticDataDir) && !IsNullOrWhiteSpace(streamingAssetsDir))
                {
                    var jsonAdapter = new JsonCompositeFileAdapter(staticDataDir, "json");
                    var staticData = StaticDataInstance.Load(StaticDataLoader.CreateForClient(jsonAdapter)).StaticData;
                    var mission = staticData.Globals.MissionData.MissionDefinitions.FirstOrDefault(m =>
                        m != null && (string.Equals(m.Name, mapName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(m.Level, mapName, StringComparison.OrdinalIgnoreCase)));
                    if (mission != null && !IsNullOrWhiteSpace(mission.Level))
                    {
                        var mapDataPath = Path.Combine(Path.Combine(Path.Combine(streamingAssetsDir, "levels"), mission.Level), "mapdata.json");
                        if (File.Exists(mapDataPath))
                        {
                            var serializer = new SceneObjectDataFileSerializer<SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization.Level>(
                                SRO.Core.Compatibility.Utilities.JsonFxSerializerProvider.Current,
                                new SRO.Core.Compatibility.Utilities.FileSystem());
                            var serLevel = serializer.LoadFromFile(mapDataPath);
                            if (serLevel != null)
                            {
                                levelData = Cliffhanger.SRO.ServerClientCommons.Gameworld.LevelData.CreateFromSerializableLevel(mission.Level, serLevel);
                            }
                        }
                    }
                }

                if (levelData != null && levelData.TeamDefinitions != null)
                {
                    var defs = levelData.TeamDefinitions.ToList();
                    var team0Hostiles = new HashSet<int>();
                    for (var i = 0; i < defs.Count; i++)
                    {
                        if (defs[i] != null && defs[i].ID == 0 && defs[i].Enemies != null)
                        {
                            foreach (var eid in defs[i].Enemies)
                            {
                                team0Hostiles.Add(eid);
                            }
                        }
                    }

                    for (var pos = 0; pos < defs.Count; pos++)
                    {
                        var def = defs[pos];
                        if (def == null || def.ID == 0)
                        {
                            continue;
                        }
                        var hostileToZero = team0Hostiles.Contains(def.ID)
                            || (def.Enemies != null && def.Enemies.Contains(0));
                        if (hostileToZero)
                        {
                            hostileTeamIdByPos[pos] = def.ID;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            if (!isCustom && hostileTeamIdByPos.Count > 0)
            {
                lock (HostileTeamCacheLock)
                {
                    HostileTeamPosCache[mapName] = new Dictionary<int, int>(hostileTeamIdByPos);
                }
            }

            return hostileTeamIdByPos.Count > 0;
        }

        private static PlayerCharacterSnapshot BuildPlayerSnapshot(Guid identityGuid, int careerIndex, CareerSlot slot)
        {
            var characterName = slot != null ? slot.CharacterName : null;
            if (IsNullOrWhiteSpace(characterName))
            {
                characterName = "OfflineRunner";
            }

            var pcInv = new PlayerCharacterInventory();
            var primaryItemId = (slot != null && !IsNullOrWhiteSpace(slot.PrimaryWeaponItemId)) ? slot.PrimaryWeaponItemId : PlayerCharacterDefaultValues.PrimaryWeapon;
            var primaryKey = slot != null ? slot.PrimaryWeaponInventoryKey : 0;
            var primaryQuality = slot != null ? slot.PrimaryWeaponQuality : 0;
            var primaryFlavour = slot != null ? slot.PrimaryWeaponFlavour : -1;
            pcInv.PrimaryWeapon = CreateItemWithId(primaryItemId, primaryKey, primaryQuality, primaryFlavour);

            var secondaryItemId = (slot != null && !IsNullOrWhiteSpace(slot.SecondaryWeaponItemId)) ? slot.SecondaryWeaponItemId : PlayerCharacterDefaultValues.SecondaryWeapon;
            var secondaryKey = slot != null ? slot.SecondaryWeaponInventoryKey : 1;
            var secondaryQuality = slot != null ? slot.SecondaryWeaponQuality : 0;
            var secondaryFlavour = slot != null ? slot.SecondaryWeaponFlavour : -1;
            pcInv.SecondaryWeapon = CreateItemWithId(secondaryItemId, secondaryKey, secondaryQuality, secondaryFlavour);

            var armorItemId = (slot != null && !IsNullOrWhiteSpace(slot.ArmorItemId)) ? slot.ArmorItemId : PlayerCharacterDefaultValues.Armor;
            var armorKey = slot != null ? slot.ArmorInventoryKey : 2;
            var armorQuality = slot != null ? slot.ArmorQuality : 0;
            var armorFlavour = slot != null ? slot.ArmorFlavour : -1;
            pcInv.Armor = CreateItemWithId(armorItemId, armorKey, armorQuality, armorFlavour);

#pragma warning disable 618 // PlayerCharacterSnapshot() is obsolete; recommended factory is in unavailable server-side DLLs.
            var pcs = new PlayerCharacterSnapshot();
#pragma warning restore 618
            pcs.CharacterName = characterName;
            pcs.CharacterIdentifier = identityGuid.ToString() + ":" + careerIndex.ToString();
            pcs.DataVersion = 48;
            pcs.PlayerCharacterInventory = pcInv;
            pcs.SkillTreeDefinitions = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (slot != null && slot.SkillTreeDefinitions != null && slot.SkillTreeDefinitions.Count > 0)
            {
                foreach (var kvp in slot.SkillTreeDefinitions)
                {
                    if (string.IsNullOrEmpty(kvp.Key) || kvp.Value == null)
                    {
                        continue;
                    }
                    pcs.SkillTreeDefinitions[kvp.Key] = kvp.Value;
                }
            }
            pcs.Wallet = new Wallet();
            pcs.Wallet.Reset(CurrencyId.Karma, slot != null ? slot.Karma : 0, slot != null ? slot.SpentKarma : 0);
            pcs.Wallet.Reset(CurrencyId.Nuyen, slot != null ? slot.Nuyen : 0, 0);
            pcs.PortraitPath = (slot != null && !IsNullOrWhiteSpace(slot.PortraitPath)) ? slot.PortraitPath : PlayerCharacterDefaultValues.PortraitPath;
            pcs.Voiceset = (slot != null && !IsNullOrWhiteSpace(slot.Voiceset)) ? slot.Voiceset : PlayerCharacterDefaultValues.Voiceset;
            pcs.Bodytype = (slot != null && slot.Bodytype != 0UL) ? slot.Bodytype : PlayerCharacterDefaultValues.Bodytype;
            pcs.SkinTextureIndex = (slot != null) ? slot.SkinTextureIndex : PlayerCharacterDefaultValues.SkinTextureIndex;
            pcs.BackgroundStory = (slot != null && slot.BackgroundStory != 0UL) ? slot.BackgroundStory : PlayerCharacterDefaultValues.BackgroundStory;
            pcs.WantsBackgroundChange = slot != null && slot.WantsBackgroundChange;

            if (slot != null && slot.EquippedItems != null && slot.EquippedItems.Count > 0)
            {
                ApplyEquippedItems(pcInv, slot.EquippedItems, slot.ItemPossessions);
            }

            return pcs;
        }

        private static Item CreateItemWithId(string itemId, int inventoryKey)
        {
            return CreateItemWithId(itemId, inventoryKey, 0, -1);
        }

        private static Item CreateItemWithId(string itemId, int inventoryKey, int quality, int flavour)
        {
            var item = new Item();
            item.ItemId = itemId ?? string.Empty;
            item.InventoryKey = inventoryKey;
            item.Amount = 1;
            item.Quality = quality;
            item.FlavourIndex = flavour;
            return item;
        }

        private static void ApplyEquippedItems(PlayerCharacterInventory inventory, Dictionary<string, CareerSlot.EquippedSlotState> equipped, Dictionary<string, int> itemPossessions)
        {
            if (inventory == null || equipped == null || equipped.Count == 0)
            {
                return;
            }

            var keys = new List<string>(equipped.Keys);
            keys.Sort(StringComparer.Ordinal);

            var nextKey = 10;
            var usedInventoryKeys = new HashSet<int>();
            for (var i = 0; i < keys.Count; i++)
            {
                var slotKey = keys[i];
                if (IsNullOrWhiteSpace(slotKey))
                {
                    continue;
                }

                ulong slotId;
                if (!ulong.TryParse(slotKey, out slotId) || slotId == 0UL)
                {
                    continue;
                }

                CareerSlot.EquippedSlotState state;
                if (!equipped.TryGetValue(slotKey, out state) || state == null || IsNullOrWhiteSpace(state.ItemId))
                {
                    continue;
                }

                var def = new LogicItemslotDefinition();
                def.Id = slotId;
                def.AssignableItemTypes = new ulong[0];
                def.CannotBeEmpty = false;
                def.DefaultItem = string.Empty;

                var slot = new ItemSlot(def);
                var inventoryKey = state.InventoryKey >= 0 ? state.InventoryKey : nextKey;
                if (inventoryKey < 0 || usedInventoryKeys.Contains(inventoryKey))
                {
                    while (usedInventoryKeys.Contains(nextKey))
                    {
                        nextKey++;
                    }

                    inventoryKey = nextKey++;
                }

                usedInventoryKeys.Add(inventoryKey);
                slot.Item = CreateItemWithId(state.ItemId, inventoryKey, state.Quality, state.Flavour);
                slot.Item.Amount = ResolveEquippedItemAmount(itemPossessions, state.ItemId, state.Quality, state.Flavour);
                inventory.EquippedItems.Add(slot);
                if (inventoryKey >= nextKey)
                {
                    nextKey = inventoryKey + 1;
                }
            }
        }

        private static int ResolveEquippedItemAmount(Dictionary<string, int> itemPossessions, string itemId, int quality, int flavour)
        {
            if (itemPossessions == null || itemPossessions.Count == 0 || IsNullOrWhiteSpace(itemId))
            {
                return 1;
            }

            int amount;
            if (itemPossessions.TryGetValue(BuildPossessionKey(itemId, quality, flavour), out amount))
            {
                if (amount < 1)
                {
                    return 1;
                }

                return amount > 255 ? 255 : amount;
            }

            return 1;
        }

        private static string BuildPossessionKey(string itemId, int quality, int flavour)
        {
            return (itemId ?? string.Empty)
                + "|"
                + quality.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "|"
                + flavour.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string BuildEquippedItemsKey(CareerSlot slot)
        {
            if (slot == null || slot.EquippedItems == null || slot.EquippedItems.Count == 0)
            {
                return string.Empty;
            }

            var keys = new List<string>(slot.EquippedItems.Keys);
            keys.Sort(StringComparer.Ordinal);
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                if (IsNullOrWhiteSpace(k))
                {
                    continue;
                }
                CareerSlot.EquippedSlotState v;
                if (!slot.EquippedItems.TryGetValue(k, out v) || v == null || IsNullOrWhiteSpace(v.ItemId))
                {
                    continue;
                }
                sb.Append(k);
                sb.Append('=');
                sb.Append(v.ItemId);
                sb.Append(':');
                sb.Append(v.InventoryKey.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(v.Quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(v.Flavour.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(';');
            }
            return sb.ToString();
        }

        private static bool IsNullOrWhiteSpace(string value)
        {
            return value == null || value.Trim().Length == 0;
        }

    }
}
