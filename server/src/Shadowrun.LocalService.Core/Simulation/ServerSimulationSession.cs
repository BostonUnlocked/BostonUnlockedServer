using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cliffhanger.Core.Compatibility.Loading;
using Cliffhanger.SRO.ServerClientCommons;
using Cliffhanger.SRO.ServerClientCommons.GameLogic;
using Cliffhanger.SRO.ServerClientCommons.GameLogic.Components;
using Cliffhanger.SRO.ServerClientCommons.Gameworld;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.CommandProcessing;
using GameSimulation = Cliffhanger.SRO.ServerClientCommons.Gameworld.CommandProcessing.Simulation;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Commands;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Communication;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Locomotion;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.RandomNumbers;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.StaticGameData;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Turnbased;
using Cliffhanger.SRO.ServerClientCommons.Matchmaking;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Cliffhanger.SRO.ServerClientCommons.Trigger;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization;
using SRO.Core.Compatibility.Logging;
using SRO.Core.Compatibility.Math;
using SRO.Core.Compatibility.Utilities;
using Shadowrun.LocalService.Core.AILogic;
using Shadowrun.LocalService.Core.Levels;
using Shadowrun.LocalService.Core.Persistence;

namespace Shadowrun.LocalService.Core.Simulation
{
    public sealed partial class ServerSimulationSession
    {
        public const int EndActorTurnSkillId = 99996;
        public const int EndTeamTurnSkillId = 99997;
        public const int SwitchToCombatSkillId = 90011;

        private readonly RequestLogger _logger;
        private readonly string _peer;
        private readonly string _missionInstanceId;
        private readonly uint _initialSeed0;
        private readonly uint _initialSeed1;
        private readonly uint _initialSeed2;
        private readonly uint _initialSeed3;
        private readonly uint _aiSeed0;
        private readonly uint _aiSeed1;
        private readonly uint _aiSeed2;
        private readonly uint _aiSeed3;

        private readonly IStaticData _staticData;
        private readonly MissionDefinition _missionDefinition;
        private readonly MatchConfiguration _matchConfiguration;
        private readonly ILevelData _levelData;

        private readonly XORShiftRandomNumberGenerator _random;
        private readonly GameworldInstance _gameworld;
        private readonly GameSimulation _simulation;
        private readonly GameworldController _controller;
        private readonly TurnObserver _turnObserver;

        private readonly bool _enableAiLogic;
        private readonly IAiPlanner _aiPlanner;

        private readonly LocalMissionLootController _lootController;
        private readonly EncounterActivationTracker _encounterActivationTracker;

        private readonly object _lootPreviewLock;
        private readonly List<string> _pendingLootPreviews;
        private readonly object _missionStartSync = new object();
        private bool _missionPlayStarted;
        private int _executedCommandSequence;
        private bool _isAdversarialMode;
        private bool _isGameMasterMode;
        private bool _encounterGatedAdversary = true;
        private bool _isPausedByGm;
        private ulong _adversaryPlayerId;

        public bool IsAdversarialMode
        {
            get { return _isAdversarialMode; }
            set { _isAdversarialMode = value; }
        }

        public bool IsGameMasterMode
        {
            get { return _isGameMasterMode; }
            set { _isGameMasterMode = value; }
        }

        public bool EncounterGatedAdversary
        {
            get { return _encounterGatedAdversary; }
            set { _encounterGatedAdversary = value; }
        }

        public bool IsPausedByGm
        {
            get { return _isPausedByGm; }
            set { _isPausedByGm = value; }
        }

        public ulong AdversaryPlayerId
        {
            get { return _adversaryPlayerId; }
            set { _adversaryPlayerId = value; }
        }

        private ServerSimulationSession(
            RequestLogger logger,
            string peer,
            string missionInstanceId,
            uint initialSeed0,
            uint initialSeed1,
            uint initialSeed2,
            uint initialSeed3,
            uint aiSeed0,
            uint aiSeed1,
            uint aiSeed2,
            uint aiSeed3,
            IStaticData staticData,
            MissionDefinition missionDefinition,
            MatchConfiguration matchConfiguration,
            ILevelData levelData,
            XORShiftRandomNumberGenerator random,
            GameworldInstance gameworld,
            GameSimulation simulation,
            GameworldController controller,
            TurnObserver turnObserver,
            LocalMissionLootController lootController,
            EncounterActivationTracker encounterActivationTracker,
            object lootPreviewLock,
            List<string> pendingLootPreviews,
            bool enableAiLogic,
            IAiPlanner aiPlanner)
        {
            _logger = logger;
            _peer = peer;
            _missionInstanceId = missionInstanceId;
            _initialSeed0 = initialSeed0;
            _initialSeed1 = initialSeed1;
            _initialSeed2 = initialSeed2;
            _initialSeed3 = initialSeed3;
            _aiSeed0 = aiSeed0;
            _aiSeed1 = aiSeed1;
            _aiSeed2 = aiSeed2;
            _aiSeed3 = aiSeed3;
            _staticData = staticData;
            _missionDefinition = missionDefinition;
            _matchConfiguration = matchConfiguration;
            _levelData = levelData;
            _random = random;
            _gameworld = gameworld;
            _simulation = simulation;
            _controller = controller;
            _turnObserver = turnObserver;
            _lootController = lootController;
            _encounterActivationTracker = encounterActivationTracker ?? new EncounterActivationTracker();

            _lootPreviewLock = lootPreviewLock ?? new object();
            _pendingLootPreviews = pendingLootPreviews ?? new List<string>();

            _enableAiLogic = enableAiLogic;
            _aiPlanner = aiPlanner;
        }

        internal string MissionInstanceId
        {
            get { return _missionInstanceId; }
        }

        internal int ExecutedCommandCount
        {
            get { return _executedCommandSequence; }
        }

        internal string MissionLevelName
        {
            get { return _missionDefinition != null ? _missionDefinition.Level : null; }
        }

        internal int? StaticDataVersion
        {
            get
            {
                return _staticData != null && _staticData.Globals != null && _staticData.Globals.VersioningInfo != null
                    ? (int?)_staticData.Globals.VersioningInfo.Version
                    : null;
            }
        }

        internal uint[] InitialSeeds
        {
            get { return new uint[] { _initialSeed0, _initialSeed1, _initialSeed2, _initialSeed3 }; }
        }

        internal uint[] AiPlannerSeeds
        {
            get { return new uint[] { _aiSeed0, _aiSeed1, _aiSeed2, _aiSeed3 }; }
        }

        internal uint[] GetCurrentRngSeeds()
        {
            try
            {
                if (_random != null)
                {
                    var cur = _random.CurrentSeeds;
                    return new uint[] { cur.Seed0, cur.Seed1, cur.Seed2, cur.Seed3 };
                }
            }
            catch
            {
            }
            return null;
        }

        internal int? GetCurrentRound()
        {
            try
            {
                if (_gameworld != null && _gameworld.EntitySystem != null)
                {
                    AttributeBackedStatusValueContainer envStatus;
                    if (_gameworld.EntitySystem.TryGetComponent<AttributeBackedStatusValueContainer>(EnvironmentEntity.Instance, out envStatus)
                        && envStatus != null
                        && envStatus.DoesContain(524291UL))
                    {
                        return (int)envStatus[524291UL].Value;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        internal bool HasMissionEnded()
        {
            try
            {
                return _gameworld != null
                    && _gameworld.MissionOutcomeTrackingSystem != null
                    && _gameworld.MissionOutcomeTrackingSystem.HasMissionEnded;
            }
            catch
            {
                return false;
            }
        }

        internal object BuildCompactLogSnapshot(bool includeInactive, bool includeInteractives)
        {
            try
            {
                return BuildDebugStateSnapshot(
                    _missionInstanceId,
                    _initialSeed0,
                    _initialSeed1,
                    _initialSeed2,
                    _initialSeed3,
                    includeInactive,
                    includeInteractives,
                    false);
            }
            catch
            {
                return null;
            }
        }

        internal LocalMissionLootController.LootGrant[] ResolvePendingLootForParticipant(string participantKey, LocalUserStore userStore, Guid identityGuid, CareerSlot slot)
        {
            return _lootController != null
                ? _lootController.ResolveLootForParticipant(participantKey, userStore, identityGuid, slot)
                : new LocalMissionLootController.LootGrant[0];
        }

        internal LocalMissionLootController.LootGrant[] ResolvePendingLootPreviewsForParticipant(string participantKey, LocalUserStore userStore, Guid identityGuid, CareerSlot slot)
        {
            return _lootController != null
                ? _lootController.ResolvePreviewLootForParticipant(participantKey, userStore, identityGuid, slot)
                : new LocalMissionLootController.LootGrant[0];
        }

        internal string[] DrainPendingLootPreviews()
        {
            if (_pendingLootPreviews == null)
            {
                return new string[0];
            }

            lock (_lootPreviewLock)
            {
                if (_pendingLootPreviews.Count == 0)
                {
                    return new string[0];
                }

                var copy = _pendingLootPreviews.ToArray();
                _pendingLootPreviews.Clear();
                return copy;
            }
        }

        internal bool IsMissionStarted
        {
            get { return _simulation != null && _simulation.IsMissionStarted; }
        }

        internal bool IsMissionStopped
        {
            get { return _simulation != null && _simulation.IsMissionStopped; }
        }

        internal bool TryGetMissionOutcomeForPlayer(ulong playerId, out string outcome)
        {
            outcome = null;
            try
            {
                if (_gameworld == null || _gameworld.MissionOutcomeTrackingSystem == null)
                {
                    return false;
                }

                var tracker = _gameworld.MissionOutcomeTrackingSystem;
                if (!tracker.HasMissionEnded)
                {
                    return false;
                }

                var victors = tracker.GetVictoriousPlayers();
                if (victors == null)
                {
                    return false;
                }

                // If the player is not listed as victorious, treat it as a defeat/failure.
                var didWin = victors.Contains(playerId);
                outcome = didWin ? "Victory" : "Defeat";
                return true;
            }
            catch
            {
                outcome = null;
                return false;
            }
        }

        public static ServerSimulationSession Create(
            RequestLogger logger,
            string peer,
            string staticDataDir,
            string streamingAssetsDir,
            string mapName,
            string compressedMatchConfiguration,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3,
            string storyLine,
            int chapter,
            bool enableAiLogic)
        {
            return Create(
                logger,
                peer,
                staticDataDir,
                streamingAssetsDir,
                mapName,
                compressedMatchConfiguration,
                seed0,
                seed1,
                seed2,
                seed3,
                storyLine,
                chapter,
                enableAiLogic,
                null);
        }

        public static ServerSimulationSession Create(
            RequestLogger logger,
            string peer,
            string staticDataDir,
            string streamingAssetsDir,
            string mapName,
            string compressedMatchConfiguration,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3,
            string storyLine,
            int chapter,
            bool enableAiLogic,
            string missionInstanceId)
        {
            if (logger == null) throw new ArgumentNullException("logger");
            if (staticDataDir == null) throw new ArgumentNullException("staticDataDir");
            if (streamingAssetsDir == null) throw new ArgumentNullException("streamingAssetsDir");
            if (mapName == null) throw new ArgumentNullException("mapName");
            if (compressedMatchConfiguration == null) throw new ArgumentNullException("compressedMatchConfiguration");

            var jsonAdapter = new JsonCompositeFileAdapter(staticDataDir, "json");
            var staticData = StaticDataInstance.Load(StaticDataLoader.CreateForClient(jsonAdapter)).StaticData;

            MissionDefinition missionDefinition = null;
            ILevelData levelData = null;
            if (CustomLevelRegistry.IsCustomMapName(mapName) && CustomLevelRegistry.Shared != null)
            {
                CustomLevelRegistry.Shared.TryLoadForSimulation(mapName, staticData, out missionDefinition, out levelData);
            }
            if (missionDefinition == null)
            {
                missionDefinition = ResolveMissionDefinition(staticData, mapName);
            }
            if (levelData == null)
            {
                levelData = LoadLevelData(streamingAssetsDir, missionDefinition);
            }

            var matchConfiguration = MissionSerializer.DeserializeMatchConfiguration(compressedMatchConfiguration, staticData.MetagameplayData);

            var random = new XORShiftRandomNumberGenerator(seed0, seed1, seed2, seed3);

            var missionId = new MissionID(1L);

            var settings = new GameworldInstanceFactorySettings();
            var factory = new GameworldInstanceFactory(staticData, settings);

            var gameworldInstance = factory.CreateGameworldInstance(levelData, random, missionDefinition, missionId) as GameworldInstance;

            // Retail uses a server-side MissionLootController; the client build ships with a no-op DefaultMissionLootController.
            // Install our own controller so GiveLootCalculationResult actually produces rewards.
            // We store grants in-memory and apply them to persistence on mission exit.
            var lootPreviewLock = new object();
            var pendingLootPreviews = new List<string>();
            var lootController = new LocalMissionLootController(
                staticData,
                seed0,
                seed1,
                seed2,
                seed3,
                storyLine,
                chapter,
                delegate(string lootTable)
                {
                    try
                    {
                        logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "mission-loot-call",
                            peer = peer,
                            missionInstanceId = missionInstanceId,
                            lootTable = lootTable,
                        });
                    }
                    catch
                    {
                    }
                });
            gameworldInstance.MissionLootController = lootController;

            // Environment entity + core components
            RegisterEnvironmentEntity(staticData, matchConfiguration, gameworldInstance.EntitySystem, gameworldInstance.Factions, levelData);
            MissionActivityDiagnostics.Install(logger, peer, gameworldInstance, missionInstanceId);

            // Critical: feed player/henchman snapshots into the mission template resolver before any spawns occur.
            // If we skip this, player spawns fall back to default templates and diverge from client stats (e.g., metatype movement bonuses).
            PopulateMissionEntityTemplateResolver(matchConfiguration, levelData, gameworldInstance);

            // Controllers and simulation
            gameworldInstance.TickTriggerController = new TickTriggerController(levelData);
            gameworldInstance.LieutenantSpawner = new LieutenantSpawner(staticData.AgentData);

            var simulation = CreateSimulation(missionId, gameworldInstance, levelData, random);

            var playerIds = GetAllPlayerIds(matchConfiguration);
            var controller = new GameworldController(gameworldInstance, simulation, playerIds);

            simulation.Initialize(controller);

            gameworldInstance.MetagameplayrelevantChangeObserver = NullMetagameplayrelevantChangeObserver.Instance;
            NullMetagameplayrelevantChangeObserver.Instance.Initialize(gameworldInstance.EntitySystem);

            gameworldInstance.Simulation = simulation;
            gameworldInstance.ActivePlayers = controller;

            var summonAttributeModificationFactory = new SummonAttributeModificationFactory(gameworldInstance.EntitySystem);
            var summoningSpawnServiceModule = new SummoningSpawnServiceModule(gameworldInstance.EntitySystem, summonAttributeModificationFactory);
            gameworldInstance.CharacterSpawnService = new CharacterSpawnService(gameworldInstance, summoningSpawnServiceModule);
            gameworldInstance.EntityStateChangeObserver.AddListener(gameworldInstance.CharacterSpawnService);
            gameworldInstance.EntityStateChangeObserver.AddListener(new MissionEntityStateDiagnosticsListener(logger, peer, gameworldInstance.EntitySystem, missionInstanceId));

            gameworldInstance.PointOfInterestController = new PointOfInterestController(gameworldInstance.TriggerSystem, levelData, gameworldInstance.EntitySystem);

            var turnObserver = new TurnObserver();
            simulation.AddTurnPhaseListener(turnObserver);

            var encounterActivationTracker = new EncounterActivationTracker(
                logger,
                peer,
                gameworldInstance.EntitySystem,
                gameworldInstance.LineOfSightEvaluator,
                staticData,
                gameworldInstance.Factions,
                missionDefinition != null ? missionDefinition.Name : null,
                missionInstanceId);
            if (gameworldInstance.InMissionEventObserver != null)
            {
                gameworldInstance.InMissionEventObserver.Add(encounterActivationTracker);
            }

            var aiSeed0 = seed0 ^ 0x9E3779B9u;
            var aiSeed1 = seed1 ^ 0x85EBCA6Bu;
            var aiSeed2 = seed2 ^ 0xC2B2AE35u;
            var aiSeed3 = seed3 ^ 0x27D4EB2Fu;
            if ((aiSeed0 | aiSeed1 | aiSeed2 | aiSeed3) == 0u)
            {
                aiSeed3 = 1u;
            }

            var initialSeedArray = new uint[] { seed0, seed1, seed2, seed3 };
            var aiSeedArray = new uint[] { aiSeed0, aiSeed1, aiSeed2, aiSeed3 };

            try
            {
                logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = peer,
                    missionInstanceId = missionInstanceId,
                    status = "created",
                    mapName = mapName,
                    missionLevel = missionDefinition.Level,
                    staticDataVersion = staticData.Globals.VersioningInfo != null ? (int?)staticData.Globals.VersioningInfo.Version : null,
                    seed0 = seed0,
                    seed1 = seed1,
                    seed2 = seed2,
                    seed3 = seed3,
                    seeds = initialSeedArray,
                    seedsHex = RequestLogger.FormatSeedsHex(initialSeedArray),
                    aiPlannerSeeds = aiSeedArray,
                    enableAiLogic = enableAiLogic,
                    storyLine = storyLine,
                    chapter = chapter,
                    match = BuildMatchRosterSummary(matchConfiguration),
                    entities = BuildEntityRosterSummary(gameworldInstance),
                });
            }
            catch (Exception ex)
            {
                logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = peer,
                    missionInstanceId = missionInstanceId,
                    status = "roster-failed",
                    message = ex.Message,
                });
            }

            logger.Log(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "sim",
                peer = peer,
                missionInstanceId = missionInstanceId,
                status = "turn-initial",
                missionStarted = simulation.IsMissionStarted,
                missionStopped = simulation.IsMissionStopped,
                teamId = turnObserver.CurrentTeam != null ? (int?)turnObserver.CurrentTeam.ID : null,
                teamAi = turnObserver.CurrentTeam != null ? (bool?)turnObserver.CurrentTeam.AIControlled : null,
                activatable = turnObserver.CurrentActivatableMembers != null ? turnObserver.CurrentActivatableMembers.Length : 0,
                activatableIds = turnObserver.CurrentActivatableMembers != null
                    ? turnObserver.CurrentActivatableMembers.Select(e => e != null ? e.Id : -1).ToArray()
                    : new int[0],
            });

            logger.Log(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "sim",
                peer = peer,
                missionInstanceId = missionInstanceId,
                status = "started",
                mapName = mapName,
                level = missionDefinition.Level,
                staticDataDir = staticDataDir,
            });

            var aiPlannerRandom = new XORShiftRandomNumberGenerator(aiSeed0, aiSeed1, aiSeed2, aiSeed3);

            IAiPlanner aiPlanner = new PortedAiPlanner(
                enableAiLogic,
                gameworldInstance,
                aiPlannerRandom,
                new EntityComponentAiBehaviourConfigLookup(),
                new SkillSelectionStrategyFactory(gameworldInstance),
                new BasicValuationFactory());

            return new ServerSimulationSession(
                logger,
                peer,
                missionInstanceId,
                seed0,
                seed1,
                seed2,
                seed3,
                aiSeed0,
                aiSeed1,
                aiSeed2,
                aiSeed3,
                staticData,
                missionDefinition,
                matchConfiguration,
                levelData,
                random,
                gameworldInstance,
                simulation,
                controller,
                turnObserver,
                lootController,
                encounterActivationTracker,
                lootPreviewLock,
                pendingLootPreviews,
                enableAiLogic,
                aiPlanner);
        }

        private static void PopulateMissionEntityTemplateResolver(MatchConfiguration matchConfiguration, ILevelData levelData, GameworldInstance gameworldInstance)
        {
            if (matchConfiguration == null || matchConfiguration.Teams == null)
            {
                return;
            }

            if (levelData == null || levelData.TeamDefinitions == null)
            {
                return;
            }

            if (gameworldInstance == null || gameworldInstance.MissionEntityTemplateResolver == null)
            {
                return;
            }

            var resolver = gameworldInstance.MissionEntityTemplateResolver;
            var teamDefinitions = levelData.TeamDefinitions.ToArray();

            for (var teamIndex = 0; teamIndex < matchConfiguration.Teams.Count && teamIndex < teamDefinitions.Length; teamIndex++)
            {
                var matchTeam = matchConfiguration.Teams[teamIndex];
                var teamDefinition = teamDefinitions[teamIndex];
                if (matchTeam == null || teamDefinition == null)
                {
                    continue;
                }

                var teamId = teamDefinition.ID;
                var players = matchTeam.Players;
                if (players == null)
                {
                    continue;
                }

                foreach (var player in players)
                {
                    var human = player as HumanPlayer;
                    if (human == null)
                    {
                        continue;
                    }

                    if (human.PlayerCharacterSnapshot != null)
                    {
                        // The snapshot coming from the stub can have PlayerId=0; the sim expects it to match the owning player.
                        human.PlayerCharacterSnapshot.PlayerId = human.ID;
                        human.PlayerCharacterSnapshot.IsHenchman = false;
                        resolver.AddPlayerCharacter(teamId, human.PlayerCharacterSnapshot);
                    }

                    if (human.Henchmen != null && human.Henchmen.Length > 0)
                    {
                        foreach (var hench in human.Henchmen)
                        {
                            if (hench == null)
                            {
                                continue;
                            }

                            hench.PlayerId = human.ID;
                            hench.IsHenchman = true;
                        }

                        resolver.AddHenchmanCharacters(teamId, human.Henchmen);
                    }
                }
            }
        }

        private static object BuildMatchRosterSummary(MatchConfiguration matchConfiguration)
        {
            if (matchConfiguration == null)
            {
                return null;
            }

            var teams = matchConfiguration.Teams != null
                ? matchConfiguration.Teams.Select(t => new
                {
                    teamId = t != null ? (int?)t.ID : null,
                    players = t != null
                        ? t.Players.Select(p => new
                        {
                            playerId = p != null ? (ulong?)p.ID : null,
                            kind = p is HumanPlayer ? "human" : "ai",
                            snapshot = (p != null && p.PlayerCharacterSnapshot != null)
                                ? new
                                {
                                    dataVersion = p.PlayerCharacterSnapshot.DataVersion,
                                    snapshotPlayerId = p.PlayerCharacterSnapshot.PlayerId,
                                    characterName = p.PlayerCharacterSnapshot.CharacterName,
                                    identifier = p.PlayerCharacterSnapshot.CharacterIdentifier,
                                    identifierGuid = SafeGetIdentifierGuid(p.PlayerCharacterSnapshot),
                                    identifierExtension = SafeGetIdentifierExtension(p.PlayerCharacterSnapshot),
                                    bodytype = p.PlayerCharacterSnapshot.Bodytype,
                                    skinTextureIndex = p.PlayerCharacterSnapshot.SkinTextureIndex,
                                    backgroundStory = p.PlayerCharacterSnapshot.BackgroundStory,
                                    voiceset = p.PlayerCharacterSnapshot.Voiceset,
                                    skillTreeCount = p.PlayerCharacterSnapshot.SkillTreeDefinitions != null ? (int?)p.PlayerCharacterSnapshot.SkillTreeDefinitions.Count : null,
                                    wallet = p.PlayerCharacterSnapshot.Wallet != null ? "present" : "null",
                                    inventory = p.PlayerCharacterSnapshot.PlayerCharacterInventory != null ? "present" : "null",
                                }
                                : null,
                            henchmen = (p != null && p.Henchmen != null)
                                ? p.Henchmen.Select(h => new
                                {
                                    dataVersion = h != null ? (int?)h.DataVersion : null,
                                    identifier = h != null ? h.CharacterIdentifier : null,
                                    identifierExtension = h != null ? SafeGetIdentifierExtension(h) : null,
                                    bodytype = h != null ? (ulong?)h.Bodytype : null,
                                }).ToArray()
                                : new object[0],
                        }).ToArray()
                        : new object[0],
                }).ToArray()
                : new object[0];

            return new
            {
                mapName = matchConfiguration.Mapname,
                teams = teams,
            };
        }

        private static object BuildEntityRosterSummary(GameworldInstance gameworldInstance)
        {
            if (gameworldInstance == null || gameworldInstance.EntitySystem == null)
            {
                return null;
            }

            var entitySystem = gameworldInstance.EntitySystem;

            // Limit to character-like entities: must be on a team and not be an interactive object.
            var entities = entitySystem.GetAllEntities()
                .Where(e => entitySystem.HasComponent<TeamComponent>(e))
                .Where(e => entitySystem.HasComponent<GameplayPropertiesComponent>(e))
                .Select(e =>
                {
                    GameplayPropertiesComponent gp;
                    entitySystem.TryGetComponent<GameplayPropertiesComponent>(e, out gp);

                    if (gp != null && gp.InteractiveObject)
                    {
                        return null;
                    }

                    TeamComponent team;
                    entitySystem.TryGetComponent<TeamComponent>(e, out team);

                    ControlComponent control;
                    entitySystem.TryGetComponent<ControlComponent>(e, out control);

                    IActionCostEvaluator actionCostEvaluator;
                    var hasActionCostEvaluator = entitySystem.TryGetComponent<IActionCostEvaluator>(e, out actionCostEvaluator);

                    AttributeBackedStatusValueContainer status;
                    entitySystem.TryGetComponent<AttributeBackedStatusValueContainer>(e, out status);

                    int? posX = null;
                    int? posY = null;
                    try
                    {
                        var pos = entitySystem.GetAgentGridPosition(e);
                        posX = pos.X;
                        posY = pos.Y;
                    }
                    catch
                    {
                    }

                    return new
                    {
                        entityId = e.Id,
                        teamId = team != null ? (int?)team.TeamID : null,
                        teamAi = team != null ? (bool?)team.IsAIControlled() : null,
                        controlPlayerId = control != null ? (ulong?)control.PlayerId : null,
                        controlAi = control != null ? (bool?)control.IsAIControlled : null,
                        actionCostEvaluator = hasActionCostEvaluator && actionCostEvaluator != null ? actionCostEvaluator.GetType().FullName : null,
                        isPlayersPlayerCharacter = gp != null ? (bool?)gp.IsPlayersPlayerCharacter : null,
                        metaTypeId = gp != null ? (ulong?)gp.MetaTypeIdentifier : null,
                        animationMetaTypeId = gp != null ? (ulong?)gp.AnimationMetaTypeIdentifier : null,
                        snapshot = gp != null && gp.PlayerCharacterSnapshot != null
                            ? new
                            {
                                dataVersion = gp.PlayerCharacterSnapshot.DataVersion,
                                snapshotPlayerId = gp.PlayerCharacterSnapshot.PlayerId,
                                characterName = gp.PlayerCharacterSnapshot.CharacterName,
                                identifier = gp.PlayerCharacterSnapshot.CharacterIdentifier,
                                identifierGuid = SafeGetIdentifierGuid(gp.PlayerCharacterSnapshot),
                                identifierExtension = SafeGetIdentifierExtension(gp.PlayerCharacterSnapshot),
                                bodytype = gp.PlayerCharacterSnapshot.Bodytype,
                            }
                            : null,
                        posX = posX,
                        posY = posY,
                        walkRange = status != null ? (int?)entitySystem.GetWalkRange(e) : null,
                        sprintRange = status != null ? (int?)entitySystem.GetSprintRange(e) : null,
                        effectiveMoveRange = status != null ? (int?)entitySystem.GetEffectiveMovementRange(e, null) : null,
                        stdActions = status != null ? (float?)status.GetByIdOrReturnDefault(458754UL) : null,
                        moveActions = status != null ? (float?)status.GetByIdOrReturnDefault(458755UL) : null,
                    };
                })
                .Where(x => x != null)
                .ToArray();

            return new
            {
                count = entities.Length,
                entities = entities,
            };
        }

        private static string SafeGetIdentifierGuid(IPlayerCharacterSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return null;
            }

            try
            {
                return StringGuidUtility.GetFirstPartOfIdentifier(snapshot);
            }
            catch
            {
                return null;
            }
        }

        private static string SafeGetIdentifierExtension(IPlayerCharacterSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return null;
            }

            try
            {
                return StringGuidUtility.GetCustomExtension(snapshot.CharacterIdentifier, ":");
            }
            catch
            {
                return null;
            }
        }

        public SeedPackage CreateSeedPackage()
        {
            return _random.CreateSeedPackage();
        }

        public bool CanPlayerControlAgent(ulong playerId, int agentId)
        {
            if (playerId == 0UL || _gameworld == null || _gameworld.EntitySystem == null)
            {
                return false;
            }

            Entity entity;
            if (!_gameworld.EntitySystem.TryGet(agentId, out entity) || entity == null)
            {
                return false;
            }

            ControlComponent control;
            if (!_gameworld.EntitySystem.TryGetComponent<ControlComponent>(entity, out control) || control == null)
            {
                return false;
            }

            if (control.IsAIControlled)
            {
                return false;
            }

            if (control.PlayerId != playerId)
            {
                return false;
            }

            // GM pause blocks runner actions (Team 0) while allowing GM to continue staging
            if (_isPausedByGm && _isGameMasterMode && playerId != _adversaryPlayerId)
            {
                return false;
            }

            // Encounter-gated Adversarial Mode: block commands for unalerted hostile groups
            if (_isAdversarialMode && !_isGameMasterMode && _encounterGatedAdversary && _encounterActivationTracker != null)
            {
                TeamComponent teamComp;
                if (_gameworld.EntitySystem.TryGetComponent<TeamComponent>(entity, out teamComp) && teamComp != null && teamComp.TeamID != 0)
                {
                    string groupKey;
                    if (!_encounterActivationTracker.IsEntityGroupEngaged(entity, out groupKey))
                    {
                        if (!_encounterActivationTracker.TryEngageEntityFromCurrentPlayerVisibility(entity, out groupKey))
                        {
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        internal bool TryReassignDisconnectedPlayerControl(ulong disconnectedPlayerId, out ulong reassignedToPlayerId, out int reassignedAgentCount)
        {
            reassignedToPlayerId = 0UL;
            reassignedAgentCount = 0;

            if (disconnectedPlayerId == 0UL || _gameworld == null || _gameworld.EntitySystem == null)
            {
                return false;
            }

            try
            {
                var teamInfo = _gameworld.EntitySystem.GetComponent<TeamInfoComponent>(EnvironmentEntity.Instance);
                var entitiesWithControl = GetAllTeamEntitiesWithControl(teamInfo);
                if (entitiesWithControl.Count == 0)
                {
                    return false;
                }

                // Determine which teams the departing player belonged to
                var departingEntitiesByTeam = new Dictionary<int, List<Entity>>();
                var remainingHumansByTeam = new Dictionary<int, List<ulong>>();

                for (var i = 0; i < entitiesWithControl.Count; i++)
                {
                    var ent = entitiesWithControl[i];
                    ControlComponent ctrl;
                    if (!_gameworld.EntitySystem.TryGetComponent<ControlComponent>(ent, out ctrl) || ctrl == null || ctrl.IsAIControlled || ctrl.PlayerId == 0UL)
                    {
                        continue;
                    }

                    TeamComponent tc;
                    var tid = (_gameworld.EntitySystem.TryGetComponent<TeamComponent>(ent, out tc) && tc != null) ? tc.TeamID : 0;

                    if (ctrl.PlayerId == disconnectedPlayerId)
                    {
                        List<Entity> list;
                        if (!departingEntitiesByTeam.TryGetValue(tid, out list))
                        {
                            list = new List<Entity>();
                            departingEntitiesByTeam[tid] = list;
                        }
                        list.Add(ent);
                    }
                    else
                    {
                        List<ulong> rem;
                        if (!remainingHumansByTeam.TryGetValue(tid, out rem))
                        {
                            rem = new List<ulong>();
                            remainingHumansByTeam[tid] = rem;
                        }
                        if (!rem.Contains(ctrl.PlayerId))
                        {
                            rem.Add(ctrl.PlayerId);
                        }
                    }
                }

                if (teamInfo != null)
                {
                    foreach (var team in teamInfo)
                    {
                        if (team == null)
                        {
                            continue;
                        }
                        if (team.HumanPlayers != null && team.HumanPlayers.Contains(disconnectedPlayerId))
                        {
                            team.RemoveHumanPlayer(disconnectedPlayerId);
                            // In Adversarial / GM mode, if a non-0 team has no remaining human players, revert it to AI!
                            if (team.ID != 0 && (team.HumanPlayers == null || !team.HumanPlayers.Any()))
                            {
                                SetTeamAiControlled(team, true);
                            }
                        }
                    }
                }

                var reassigned = 0;
                foreach (var kvp in departingEntitiesByTeam)
                {
                    var tid = kvp.Key;
                    var ents = kvp.Value;
                    List<ulong> remainingOnSameTeam;
                    if (remainingHumansByTeam.TryGetValue(tid, out remainingOnSameTeam) && remainingOnSameTeam != null && remainingOnSameTeam.Count > 0)
                    {
                        var nextPlayerId = remainingOnSameTeam[0];
                        for (var i = 0; i < ents.Count; i++)
                        {
                            ControlComponent ctrl;
                            if (_gameworld.EntitySystem.TryGetComponent<ControlComponent>(ents[i], out ctrl) && ctrl != null)
                            {
                                ctrl.PlayerId = nextPlayerId;
                                reassigned++;
                            }
                        }
                        reassignedToPlayerId = nextPlayerId;
                    }
                    else if (tid != 0)
                    {
                        // Adversary/GM disconnected: revert all living units on this hostile team back to server AI!
                        for (var i = 0; i < ents.Count; i++)
                        {
                            _gameworld.EntitySystem.RemoveComponent<ControlComponent>(ents[i]);
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(ents[i], ControlComponent.CreateForAI());
                            var isLiving = true;
                            try
                            {
                                CharacterStateComponent cs;
                                if (_gameworld.EntitySystem.TryGetComponent<CharacterStateComponent>(ents[i], out cs) && cs != null)
                                {
                                    if (cs.Despawned || !cs.Active)
                                    {
                                        isLiving = false;
                                    }
                                }
                                AttributeBackedStatusValueContainer sv;
                                if (isLiving && _gameworld.EntitySystem.TryGetComponent<AttributeBackedStatusValueContainer>(ents[i], out sv)
                                    && sv != null && sv.DoesContain(458753UL) && sv[458753UL].Value <= 0f)
                                {
                                    isLiving = false;
                                }
                            }
                            catch
                            {
                            }
                            if (isLiving && _encounterActivationTracker != null && teamInfo != null)
                            {
                                _encounterActivationTracker.Spawn(ents[i], teamInfo[tid]);
                            }
                            reassigned++;
                        }
                    }
                }

                reassignedAgentCount = reassigned;
                return reassigned > 0;
            }
            catch
            {
                reassignedToPlayerId = 0UL;
                reassignedAgentCount = 0;
                return false;
            }
        }

        public void Stop()
        {
            _controller.Stop();
        }

        public bool StartMissionPlay()
        {
            lock (_missionStartSync)
            {
                if (_simulation == null || _simulation.IsMissionStopped)
                {
                    return false;
                }

                if (_missionPlayStarted || _simulation.IsMissionStarted)
                {
                    return false;
                }

                _controller.StartMission();
                _controller.StartFirstRound();
                _missionPlayStarted = true;

                try
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim",
                        peer = _peer,
                        missionInstanceId = _missionInstanceId,
                        status = "mission-play-started",
                        mapName = _missionDefinition != null ? _missionDefinition.Name : null,
                        level = _missionDefinition != null ? _missionDefinition.Level : null,
                        round = GetCurrentRound(),
                        rngSeeds = GetCurrentRngSeeds(),
                        teamId = _turnObserver.CurrentTeam != null ? (int?)_turnObserver.CurrentTeam.ID : null,
                        teamAi = _turnObserver.CurrentTeam != null ? (bool?)_turnObserver.CurrentTeam.AIControlled : null,
                    });
                }
                catch
                {
                }

                return true;
            }
        }

        private bool ExecuteCommand(
            ICommand command,
            string commandName,
            int? weaponIndex,
            int? skillIndex,
            int? skillId,
            int? targetX,
            int? targetY)
        {
            return ExecuteCommand(command, commandName, weaponIndex, skillIndex, skillId, targetX, targetY, null);
        }

        private bool ExecuteCommand(
            ICommand command,
            string commandName,
            int? weaponIndex,
            int? skillIndex,
            int? skillId,
            int? targetX,
            int? targetY,
            SeedPackage? commandSeeds)
        {
            if (command == null)
            {
                return false;
            }

            var commandSeq = ++_executedCommandSequence;
            var beforeRound = GetCurrentRound();
            var rngBefore = GetCurrentRngSeeds();
            uint[] commandSeedArray = commandSeeds.HasValue
                ? new uint[] { commandSeeds.Value.Seed0, commandSeeds.Value.Seed1, commandSeeds.Value.Seed2, commandSeeds.Value.Seed3 }
                : null;

            float beforeStd = 0f;
            float beforeMove = 0f;
            float afterStd = 0f;
            float afterMove = 0f;
            int? beforeHp = null;
            int? afterHp = null;

            int? beforePosX = null;
            int? beforePosY = null;
            int? beforeWalkRange = null;
            int? beforeSprintRange = null;
            int? beforeEffectiveMoveRange = null;

            int? afterPosX = null;
            int? afterPosY = null;
            int? afterWalkRange = null;
            int? afterSprintRange = null;
            int? afterEffectiveMoveRange = null;

            try
            {
                Entity entity;
                if (_gameworld != null && _gameworld.EntitySystem != null && _gameworld.EntitySystem.TryGet(command.AgentId, out entity))
                {
                    var status = _gameworld.EntitySystem.GetComponent<AttributeBackedStatusValueContainer>(entity);
                    beforeStd = status.GetByIdOrReturnDefault(458754UL);
                    beforeMove = status.GetByIdOrReturnDefault(458755UL);
                    beforeHp = (int)status.GetByIdOrReturnDefault(458753UL);

                    try
                    {
                        var pos = _gameworld.EntitySystem.GetAgentGridPosition(entity);
                        beforePosX = pos.X;
                        beforePosY = pos.Y;
                    }
                    catch
                    {
                    }

                    try
                    {
                        beforeWalkRange = _gameworld.EntitySystem.GetWalkRange(entity);
                        beforeSprintRange = _gameworld.EntitySystem.GetSprintRange(entity);
                        beforeEffectiveMoveRange = _gameworld.EntitySystem.GetEffectiveMovementRange(entity, null);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
                // Best-effort diagnostics only.
            }

            var beforeTeam = _turnObserver.CurrentTeam;
            var beforeTeamId = beforeTeam != null ? (int?)beforeTeam.ID : null;
            var beforeTeamAi = beforeTeam != null ? (bool?)beforeTeam.AIControlled : null;
            var beforeActivatable = _turnObserver.CurrentActivatableMembers != null ? _turnObserver.CurrentActivatableMembers.Length : 0;

            try
            {
                // Execute directly so exceptions aren't swallowed by GameworldController.
                _simulation.Execute(command);
            }
            catch (Exception ex)
            {
                RecordDebugCommandTrace(
                    commandName,
                    command.AgentId,
                    weaponIndex,
                    skillIndex,
                    skillId,
                    targetX,
                    targetY,
                    false,
                    ex.Message,
                    new { teamId = beforeTeamId, teamAi = beforeTeamAi, x = beforePosX, y = beforePosY, stdActions = beforeStd, moveActions = beforeMove },
                    null);

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    commandSeq = commandSeq,
                    status = "execute-failed",
                    cmd = commandName,
                    agentId = command.AgentId,
                    weaponIndex = weaponIndex,
                    skillIndex = skillIndex,
                    skillId = skillId,
                    targetX = targetX,
                    targetY = targetY,
                    commandSeeds = commandSeedArray,
                    rngBefore = rngBefore,
                    beforeRound = beforeRound,
                    message = ex.Message,
                });
                return false;
            }

            var afterTeam = _turnObserver.CurrentTeam;
            var afterTeamId = afterTeam != null ? (int?)afterTeam.ID : null;
            var afterTeamAi = afterTeam != null ? (bool?)afterTeam.AIControlled : null;
            var afterActivatable = _turnObserver.CurrentActivatableMembers != null ? _turnObserver.CurrentActivatableMembers.Length : 0;
            var afterRound = GetCurrentRound();
            var rngAfter = GetCurrentRngSeeds();
            var missionEnded = HasMissionEnded();

            try
            {
                Entity entity;
                if (_gameworld != null && _gameworld.EntitySystem != null && _gameworld.EntitySystem.TryGet(command.AgentId, out entity))
                {
                    var status = _gameworld.EntitySystem.GetComponent<AttributeBackedStatusValueContainer>(entity);
                    afterStd = status.GetByIdOrReturnDefault(458754UL);
                    afterMove = status.GetByIdOrReturnDefault(458755UL);
                    afterHp = (int)status.GetByIdOrReturnDefault(458753UL);

                    try
                    {
                        var pos = _gameworld.EntitySystem.GetAgentGridPosition(entity);
                        afterPosX = pos.X;
                        afterPosY = pos.Y;
                    }
                    catch
                    {
                    }

                    try
                    {
                        afterWalkRange = _gameworld.EntitySystem.GetWalkRange(entity);
                        afterSprintRange = _gameworld.EntitySystem.GetSprintRange(entity);
                        afterEffectiveMoveRange = _gameworld.EntitySystem.GetEffectiveMovementRange(entity, null);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
                // Best-effort diagnostics only.
            }

            var meaningfulProgress = false;
            if (beforeTeamId != afterTeamId)
            {
                meaningfulProgress = true;
            }
            else if (beforeTeamAi != afterTeamAi)
            {
                meaningfulProgress = true;
            }
            else if (beforeActivatable != afterActivatable)
            {
                meaningfulProgress = true;
            }
            else if (beforePosX != afterPosX || beforePosY != afterPosY)
            {
                meaningfulProgress = true;
            }
            else if (Math.Abs(beforeStd - afterStd) > 0.001f)
            {
                meaningfulProgress = true;
            }
            else if (Math.Abs(beforeMove - afterMove) > 0.001f)
            {
                meaningfulProgress = true;
            }

            // Original SRO.Server allows the transition-to-combat activity to hand control back to the
            // turn system without forcing an immediate fallback end-turn, even though the activity does
            // not consume actions or move the agent. Treat it as meaningful progress for diagnostics.
            if (!meaningfulProgress && skillId.HasValue && skillId.Value == SwitchToCombatSkillId)
            {
                meaningfulProgress = true;
            }

            RecordDebugCommandTrace(
                commandName,
                command.AgentId,
                weaponIndex,
                skillIndex,
                skillId,
                targetX,
                targetY,
                meaningfulProgress,
                null,
                new { teamId = beforeTeamId, teamAi = beforeTeamAi, activatable = beforeActivatable, x = beforePosX, y = beforePosY, stdActions = beforeStd, moveActions = beforeMove },
                new { teamId = afterTeamId, teamAi = afterTeamAi, activatable = afterActivatable, x = afterPosX, y = afterPosY, stdActions = afterStd, moveActions = afterMove });

            _logger.Log(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "sim",
                peer = _peer,
                missionInstanceId = _missionInstanceId,
                commandSeq = commandSeq,
                status = "executed",
                cmd = commandName,
                agentId = command.AgentId,
                weaponIndex = weaponIndex,
                skillIndex = skillIndex,
                skillId = skillId,
                targetX = targetX,
                targetY = targetY,
                commandSeeds = commandSeedArray,
                rngBefore = rngBefore,
                rngAfter = rngAfter,
                beforeRound = beforeRound,
                afterRound = afterRound,
                beforeHp = beforeHp,
                afterHp = afterHp,
                missionEnded = missionEnded,
                beforeTeamId = beforeTeamId,
                beforeTeamAi = beforeTeamAi,
                beforeActivatable = beforeActivatable,
                beforeStdActions = beforeStd,
                beforeMoveActions = beforeMove,
                beforePosX = beforePosX,
                beforePosY = beforePosY,
                beforeWalkRange = beforeWalkRange,
                beforeSprintRange = beforeSprintRange,
                beforeEffectiveMoveRange = beforeEffectiveMoveRange,
                afterTeamId = afterTeamId,
                afterTeamAi = afterTeamAi,
                afterActivatable = afterActivatable,
                afterStdActions = afterStd,
                afterMoveActions = afterMove,
                afterPosX = afterPosX,
                afterPosY = afterPosY,
                afterWalkRange = afterWalkRange,
                afterSprintRange = afterSprintRange,
                afterEffectiveMoveRange = afterEffectiveMoveRange,
                meaningfulProgress = meaningfulProgress,
            });

            // For player-issued commands, retail behavior is to relay once the authoritative execution
            // path has accepted the command for processing. We keep the progress heuristic as diagnostics,
            // but a no-op authoritative execution should still be mirrored back to the client.
            return true;
        }

        public bool ExecuteFollowPath(int agentId, int targetX, int targetY)
        {
            var cmd = new FollowPathCommand(agentId, new IntVector2D(targetX, targetY), _gameworld);
            return ExecuteCommand(cmd, "FollowPath", null, null, null, targetX, targetY);
        }

        public bool ExecuteActivateSkill(int weaponIndex, int skillIndex, int skillId, int agentId, int targetX, int targetY, SeedPackage seeds)
        {
            IntVector2D targetPos;

            // End-turn activities are encoded as ActivateActiveSkill, but are effectively positionless.
            // Using (0,0) breaks the authoritative sim's turn advancement.
            if (skillId == EndTeamTurnSkillId || skillId == EndActorTurnSkillId)
            {
                Entity entity;
                if (_gameworld.EntitySystem.TryGet(agentId, out entity))
                {
                    try
                    {
                        targetPos = _gameworld.EntitySystem.GetAgentGridPosition(entity);
                    }
                    catch
                    {
                        targetPos = new IntVector2D(targetX, targetY);
                    }
                }
                else
                {
                    targetPos = new IntVector2D(targetX, targetY);
                }
            }
            else
            {
                targetPos = new IntVector2D(targetX, targetY);
            }

            if (skillId == 90006)
            {
                TryLogInteractionTarget(agentId, targetPos);
            }

            var cmd = new ActivatePositionTargetedActiveSkillCommand(
                weaponIndex,
                skillIndex,
                skillId,
                agentId,
                targetPos,
                _gameworld,
                _random,
                seeds);

            return ExecuteCommand(cmd, "ActivateActiveSkill", weaponIndex, skillIndex, skillId, targetPos.X, targetPos.Y, seeds);
        }

        private void TryLogInteractionTarget(int agentId, IntVector2D targetPos)
        {
            try
            {
                if (_gameworld == null || _gameworld.EntitySystem == null || _gameworld.RuntimeGrid == null)
                {
                    return;
                }

                var es = _gameworld.EntitySystem;
                var dynamicEntity = _gameworld.RuntimeGrid.GetEntityFromPosition(targetPos);
                var staticEntity = _gameworld.RuntimeGrid.GetStaticEntityFromPosition(targetPos);

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim-interaction-target",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    agentId = agentId,
                    targetX = targetPos.X,
                    targetY = targetPos.Y,
                    dynamicEntity = BuildInteractionEntityDebug(es, dynamicEntity),
                    staticEntity = BuildInteractionEntityDebug(es, staticEntity),
                });
            }
            catch
            {
            }
        }

        private static object BuildInteractionEntityDebug(EntitySystem entitySystem, Entity entity)
        {
            if (entitySystem == null || entity == null)
            {
                return null;
            }

            GameplayPropertiesComponent gp;
            entitySystem.TryGetComponent<GameplayPropertiesComponent>(entity, out gp);

            APositionComponent pos;
            entitySystem.TryGetComponent<APositionComponent>(entity, out pos);

            object[] blocked = new object[0];
            if (pos != null)
            {
                try
                {
                    blocked = pos.BlockedGridPositions != null
                        ? pos.BlockedGridPositions.Select(p => (object)new { x = p.X, y = p.Y }).ToArray()
                        : new object[0];
                }
                catch
                {
                    blocked = new object[0];
                }
            }

            return new
            {
                id = entity.Id,
                hasGameplayProps = gp != null,
                interactiveObject = gp != null ? (bool?)gp.InteractiveObject : null,
                isActivatable = gp != null ? (bool?)gp.IsActivatable : null,
                ignoredInTargetSelection = gp != null ? (bool?)gp.IgnoredInTargetSelection : null,
                uniqueGameObjectIdentifier = gp != null ? gp.UniqueGameObjectIdentifier : null,
                characterId = gp != null ? gp.CharacterId : null,
                activityRequiredForInteraction = gp != null ? (ulong?)gp.ActivityRequiredForInteraction : null,
                spawnLootOnDeathActivity = gp != null ? (ulong?)gp.SpawnLootOnDeathActivity : null,
                specialHint = gp != null ? gp.SpecialHint : null,
                gridPosition = pos != null ? new { x = pos.GridPosition.X, y = pos.GridPosition.Y } : null,
                blockedCells = blocked,
            };
        }

        private IntVector2D TryGetAgentGridPositionOrDefault(Entity agent)
        {
            try
            {
                return _gameworld.EntitySystem.GetAgentGridPosition(agent);
            }
            catch
            {
                return new IntVector2D(0, 0);
            }
        }

        private static MissionDefinition ResolveMissionDefinition(IStaticData staticData, string mapName)
        {
            var mission = staticData.Globals.MissionData.MissionDefinitions.FirstOrDefault(m => m != null && string.Equals(m.Name, mapName, StringComparison.Ordinal));
            if (mission == null)
            {
                Logger.Default.Error("Could not resolve MissionDefinition for map '{0}'", new object[] { mapName });
                mission = staticData.Globals.MissionData.MissionDefinitions.FirstOrDefault(m => m != null) ?? new MissionDefinition();
            }
            return mission;
        }

        private static ILevelData LoadLevelData(string streamingAssetsDir, MissionDefinition missionDefinition)
        {
            var levelName = missionDefinition.Level;
            var mapDataPath = Path.Combine(Path.Combine(Path.Combine(streamingAssetsDir, "levels"), levelName), "mapdata.json");
            var serializer = new SceneObjectDataFileSerializer<Level>(JsonFxSerializerProvider.Current, new FileSystem());
            var level = serializer.LoadFromFile(mapDataPath);
            return LevelData.CreateFromSerializableLevel(levelName, level);
        }

        private static IEnumerable<ulong> GetAllPlayerIds(MatchConfiguration matchConfiguration)
        {
            var ids = new HashSet<ulong>();
            foreach (var player in matchConfiguration.Teams.SelectMany(t => t.Players))
            {
                ids.Add(player.ID);
            }
            return ids.ToArray();
        }

        private static void RegisterEnvironmentEntity(IStaticData staticData, MatchConfiguration matchConfiguration, EntitySystem entitySystem, PlayingFactions factions, ILevelData levelData)
        {
            var environmentData = staticData.Globals.EnvironmentData.Copy() as EnvironmentData;
            entitySystem.Register(EnvironmentEntity.Instance, environmentData.GameworldTemplate);

            entitySystem.AddComponent<PlayerInfoComponent>(EnvironmentEntity.Instance, new PlayerInfoComponent(matchConfiguration));
            entitySystem.AddComponent<TriggerScriptDefinition[]>(EnvironmentEntity.Instance, levelData.TriggerScriptDefinitions);

            var teamInfo = TeamInfoComponent.CreateFrom(matchConfiguration, levelData.TeamDefinitions);
            teamInfo.AddLootTeam();
            entitySystem.AddComponent<TeamInfoComponent>(EnvironmentEntity.Instance, teamInfo);

            entitySystem.AddComponent<TriggerPositionComponent>(EnvironmentEntity.Instance, new TriggerPositionComponent());

            var distinctHumanPlayers = (from team in matchConfiguration.Teams
                from player in team.Players
                where player is HumanPlayer
                select player.ID).Distinct().Count();

            Logger.Debug.Info("Setting number of distinct Human players to {0}", new object[] { distinctHumanPlayers });

            var status = entitySystem.GetComponent<AttributeBackedStatusValueContainer>(EnvironmentEntity.Instance);
            status[524288UL].SetUnmodifiedValue((float)distinctHumanPlayers);

            SetupFactionStatusValues(staticData, factions, status);
        }

        private static void SetupFactionStatusValues(IStaticData staticData, PlayingFactions factions, AttributeBackedStatusValueContainer gameworldStatusValueContainer)
        {
            foreach (string faction in factions.Factions)
            {
                var factionDef = staticData.Globals.FactionData.ResolveFaction(faction);
                if (factionDef != null)
                {
                    if (factionDef.GameworldStatusValue != 0)
                    {
                        var id = (ulong)((long)factionDef.GameworldStatusValue);
                        if (!gameworldStatusValueContainer.DoesContain(id))
                        {
                            gameworldStatusValueContainer.Add(new StatusValue(id, 1f));
                        }
                        else
                        {
                            gameworldStatusValueContainer[id].SetUnmodifiedValue(1f);
                        }
                    }
                }
                else
                {
                    Logger.Default.Error("Couldn't resolve faction {0} in definition!", new object[] { faction });
                }
            }
        }

        private static GameSimulation CreateSimulation(MissionID missionId, GameworldInstance gameworldInstance, ILevelData levelData, IRandomNumberGenerator random)
        {
            var simulation = new GameSimulation(missionId, gameworldInstance);

            simulation.AddSimulationPhaseListener(new AddMovementTriggerUpdateSimulationPhaseListener());
            simulation.AddSimulationPhaseListener(new AddSpawnManagerTriggerSimulationPhaseListener(levelData, random));
            simulation.AddSimulationPhaseListener(new AddRoundcountingTriggerSimulationPhaseListener());
            simulation.AddSimulationPhaseListener(new DecreasePlayerDeathCountdownListener());
            simulation.AddSimulationPhaseListener(new AddCheckIfMissionEndedTriggerSimulationPhaseListener(levelData));
            simulation.AddSimulationPhaseListener(new AddTriggerScriptsSimulationPhaseListener(levelData));
            simulation.AddSimulationPhaseListener(gameworldInstance.TickTriggerController);
            simulation.AddSimulationPhaseListener(gameworldInstance.TileTriggerController);

            simulation.AddTurnPhaseListener(gameworldInstance.ActionSystem);
            simulation.AddTurnPhaseListener(gameworldInstance.CooldownSystem);
            simulation.AddTurnPhaseListener(gameworldInstance.DetectionSystem);
            simulation.AddTurnPhaseListener(gameworldInstance.GameworldPresentationSystem);
            simulation.AddTurnPhaseListener(gameworldInstance.WeaponSystem);
            simulation.AddTurnPhaseListener(gameworldInstance.DerivedStatsSystem);

            return simulation;
        }

        public enum AiTurnActionKind
        {
            FollowPath = 1,
            ActivateActiveSkill = 2,
        }

        public sealed class AiTurnAction
        {
            public AiTurnAction(
                AiTurnActionKind kind,
                int agentId,
                int targetX,
                int targetY,
                int weaponIndex,
                int skillIndex,
                int skillId,
                SeedPackage seeds)
            {
                Kind = kind;
                AgentId = agentId;
                TargetX = targetX;
                TargetY = targetY;
                WeaponIndex = weaponIndex;
                SkillIndex = skillIndex;
                SkillId = skillId;
                Seeds = seeds;
            }

            public AiTurnActionKind Kind { get; private set; }
            public int AgentId { get; private set; }
            public int TargetX { get; private set; }
            public int TargetY { get; private set; }

            // ActivateActiveSkill only.
            public int WeaponIndex { get; private set; }
            public int SkillIndex { get; private set; }
            public int SkillId { get; private set; }
            public SeedPackage Seeds { get; private set; }
        }
    }
}
