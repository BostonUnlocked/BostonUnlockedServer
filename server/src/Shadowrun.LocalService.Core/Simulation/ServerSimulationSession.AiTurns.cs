using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Cliffhanger.SRO.ServerClientCommons;
using Cliffhanger.SRO.ServerClientCommons.ArtificialIntelligence;
using Cliffhanger.SRO.ServerClientCommons.GameLogic;
using Cliffhanger.SRO.ServerClientCommons.GameLogic.Components;
using Cliffhanger.SRO.ServerClientCommons.Gameworld;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.CommandProcessing;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Commands;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Communication;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Locomotion;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.RandomNumbers;
using SRO.Core.Compatibility.Math;
using SRO.Core.Compatibility.Utilities;
using Shadowrun.LocalService.Core.AILogic;

namespace Shadowrun.LocalService.Core.Simulation
{
    public sealed partial class ServerSimulationSession
    {
        private static long _aiDecisionSequence;

        private sealed class AiDecisionLinkState
        {
            public long Sequence;
            public string CommandName;
        }

        private readonly Dictionary<int, AiDecisionLinkState> _aiDecisionLinkByAgentId = new Dictionary<int, AiDecisionLinkState>();

        public IList<AiTurnAction> SkipAiTurnsIfNeeded()
        {
            var actions = new List<AiTurnAction>();
            const int AI_TURN_ITERATION_CAP = 256;
            var hitIterationCap = false;
            int iterationIndex = 0;

            // Safety: avoid infinite loops if the sim gets into a bad state.
            for (iterationIndex = 0; iterationIndex < AI_TURN_ITERATION_CAP; iterationIndex++)
            {
                if (_simulation.IsMissionStopped)
                {
                    break;
                }

                var team = _turnObserver.CurrentTeam;
                if (team == null)
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim",
                        peer = _peer,
                        missionInstanceId = _missionInstanceId,
                        action = "skip-ai",
                        status = "no-current-team",
                    });
                    break;
                }

                if (!team.AIControlled)
                {
                    // In Encounter-Gated Adversarial Mode, auto-skip hostile human team turns if zero units are alerted yet
                    if (_isAdversarialMode && !_isGameMasterMode && _encounterGatedAdversary && team.ID != 0)
                    {
                        AiTurnAction standbyEndAction;
                        if (TryAutoSkipUnengagedAdversaryTurn(team, out standbyEndAction))
                        {
                            if (standbyEndAction != null)
                            {
                                actions.Add(standbyEndAction);
                            }
                            continue;
                        }
                    }

                    // In Hybrid GM Mode, a human-controlled hostile team may still have AI-controlled
                    // units (e.g. spawned with aiControlled=true). If no human-controlled activatable
                    // units remain on this team, let the server AI run the remaining AI-controlled units.
                    var allowHybridGmAi = false;
                    if (_isGameMasterMode && team.ID != 0 && _turnObserver.CurrentActivatableMembers != null && _turnObserver.CurrentActivatableMembers.Length > 0)
                    {
                        var hasHumanActivatable = false;
                        var hasAiActivatable = false;
                        for (var mi = 0; mi < _turnObserver.CurrentActivatableMembers.Length; mi++)
                        {
                            ControlComponent mCtrl;
                            if (_gameworld.EntitySystem.TryGetComponent<ControlComponent>(_turnObserver.CurrentActivatableMembers[mi], out mCtrl)
                                && mCtrl != null && mCtrl.IsAIControlled)
                            {
                                hasAiActivatable = true;
                            }
                            else
                            {
                                hasHumanActivatable = true;
                            }
                        }
                        allowHybridGmAi = !hasHumanActivatable && hasAiActivatable;
                    }

                    if (!allowHybridGmAi)
                    {
                        _logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "sim",
                            peer = _peer,
                            missionInstanceId = _missionInstanceId,
                            action = "skip-ai",
                            status = "current-team-not-ai",
                            teamId = team.ID,
                        });
                        break;
                    }
                }

                AiTurnAction action;
                if (!TryExecuteAiTurnStep(team, out action))
                {
                    break;
                }

                actions.Add(action);
            }

            // Track if we exited due to hitting the iteration cap (not a normal break condition)
            if (iterationIndex >= AI_TURN_ITERATION_CAP)
            {
                hitIterationCap = true;
            }

            if (actions.Count > 0)
            {
                var logEntry = new Dictionary<string, object>
                {
                    { "ts", RequestLogger.UtcNowIso() },
                    { "type", "sim" },
                    { "peer", _peer },
                    { "missionInstanceId", _missionInstanceId },
                    { "action", "skip-ai" },
                    { "count", actions.Count },
                    { "agents", actions.Select(a => a.AgentId).ToArray() },
                    { "capValue", AI_TURN_ITERATION_CAP },
                    { "hitCap", hitIterationCap },
                };

                // If we hit the cap, include context about remaining AI team
                if (hitIterationCap)
                {
                    var team = _turnObserver.CurrentTeam;
                    if (team != null)
                    {
                        logEntry["remainingTeamId"] = team.ID;
                        logEntry["remainingTeamAiControlled"] = team.AIControlled;
                        if (_turnObserver.CurrentActivatableMembers != null)
                        {
                            logEntry["remainingActivatableCount"] = _turnObserver.CurrentActivatableMembers.Length;
                        }
                    }
                }

                _logger.Log(logEntry);
            }

            return actions;
        }

        private bool TryExecuteAiTurnStep(Team team, out AiTurnAction action)
        {
            action = null;

            // Keep attack-planner fidelity: make attackable interactive entities satisfy
            // existing target-component requirements instead of loosening AI checks.
            EnsureAttackableInteractiveEntitiesHaveDetection(team);

            // Choose a valid activatable member; never guess IDs.
            if (_turnObserver.CurrentActivatableMembers == null || _turnObserver.CurrentActivatableMembers.Length == 0)
            {
                // No-one can act, simulation should advance on its own. If it doesn't, break.
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    action = "skip-ai",
                    status = "no-activatable-members",
                    teamId = team.ID,
                });
                return false;
            }

            var activatableMembers = OrderByInitiative(_turnObserver.CurrentActivatableMembers);
            Entity actingEntity = null;
            PortedAiAgent actingAgent = null;
            string inactiveSpawnManagerTag = null;

            for (var memberIndex = 0; memberIndex < activatableMembers.Length; memberIndex++)
            {
                var candidate = activatableMembers[memberIndex];
                // Never hijack a human-controlled actor (e.g. direct-controlled GM unit on a hybrid team).
                ControlComponent candidateControl;
                if (_gameworld != null && _gameworld.EntitySystem != null
                    && _gameworld.EntitySystem.TryGetComponent<ControlComponent>(candidate, out candidateControl)
                    && candidateControl != null && !candidateControl.IsAIControlled)
                {
                    continue;
                }
                string candidateSpawnManagerTag;
                PortedAiAgent candidateAgent;
                if (_encounterActivationTracker != null
                    && _encounterActivationTracker.TryGetAiAgent(candidate, out candidateAgent, out candidateSpawnManagerTag))
                {
                    actingEntity = candidate;
                    actingAgent = candidateAgent;
                    inactiveSpawnManagerTag = candidateSpawnManagerTag;
                    break;
                }
            }

            if (actingAgent == null || actingEntity == null)
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    action = "skip-ai",
                    status = "no-registered-ai-agent",
                    teamId = team.ID,
                    activatableCount = activatableMembers.Length,
                });
                return false;
            }

            if (_encounterActivationTracker != null)
            {
                _encounterActivationTracker.OnAiControlledAgentsTurn(actingEntity);
            }

            var forceEndTurnForInactiveGroup = _encounterActivationTracker != null
                && !_encounterActivationTracker.IsEntityGroupEngaged(actingEntity, out inactiveSpawnManagerTag);

            if (forceEndTurnForInactiveGroup)
            {
                var engagedTagSnapshot = _encounterActivationTracker != null
                    ? _encounterActivationTracker.GetEngagedTagSnapshot()
                    : new string[0];

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    action = "skip-ai",
                    status = "inactive-ai-group",
                    teamId = team.ID,
                    entityId = actingEntity.Id,
                    inactiveSpawnManagerTag = inactiveSpawnManagerTag,
                    engagedTagCount = engagedTagSnapshot.Length,
                    engagedTags = engagedTagSnapshot,
                });
            }

            var plan = actingAgent.Act(_aiPlanner, _gameworld, forceEndTurnForInactiveGroup);
            if (plan == null || plan.Agent == null)
            {
                return false;
            }

            var diagnostics = plan.Diagnostics ?? new AiPlanningDiagnostics();
            diagnostics.InactiveSpawnManagerTag = inactiveSpawnManagerTag;
            diagnostics.ForceEndTurnForInactiveGroup = forceEndTurnForInactiveGroup;

            var decisionSequence = Interlocked.Increment(ref _aiDecisionSequence);
            long? parentSequence = null;
            string decisionPhase = plan.IsMove ? "move-plan" : (plan.IsEndTurn ? "direct-end-turn" : "attack-plan");
            AiDecisionLinkState priorState;
            if (plan.Agent != null
                && _aiDecisionLinkByAgentId.TryGetValue(plan.Agent.Id, out priorState)
                && priorState != null
                && string.Equals(priorState.CommandName, "AI.Move", System.StringComparison.Ordinal))
            {
                parentSequence = priorState.Sequence;
                decisionPhase = plan.IsMove ? "post-move-replan-move" : (plan.IsEndTurn ? "post-move-replan-end-turn" : "post-move-replan-attack");
            }

            diagnostics.DebugDecisionSequence = decisionSequence;
            diagnostics.DebugDecisionParentSequence = parentSequence;
            diagnostics.DebugDecisionPhase = decisionPhase;

            if (_enableAiLogic)
            {
                try
                {
                    var debugReasoning = BuildAiDecisionReasoning(plan);

                    _logger.LogAi(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "ai",
                        peer = _peer,
                        missionInstanceId = _missionInstanceId,
                        teamId = team != null ? (int?)team.ID : null,
                        agentId = plan.Agent != null ? (int?)plan.Agent.Id : null,
                        decisionSkillId = plan.SkillId,
                        decisionWeaponIndex = plan.WeaponIndex,
                        decisionSkillIndex = plan.SkillIndex,
                        debugDecisionSequence = diagnostics.DebugDecisionSequence,
                        debugDecisionParentSequence = diagnostics.DebugDecisionParentSequence,
                        debugDecisionPhase = diagnostics.DebugDecisionPhase,
                        decisionNote = diagnostics.DecisionNote,
                        debugStage = diagnostics.DebugStage,
                        debugRotationType = diagnostics.DebugRotationType,
                        debugRotationCount = diagnostics.DebugRotationCount,
                        debugRawSelection = diagnostics.DebugRawSelection,
                        debugResolvedActivityId = diagnostics.DebugResolvedActivityId,
                        debugHasAiConfig = diagnostics.DebugHasAiConfig,
                        debugHasLoadout = diagnostics.DebugHasLoadout,
                        debugSelectedWeaponIndex = diagnostics.DebugSelectedWeaponIndex,
                        debugSelectedWeaponSkillCount = diagnostics.DebugSelectedWeaponSkillCount,
                        debugPreferredEnemyId = diagnostics.DebugPreferredEnemyId,
                        debugChosenEnemyId = diagnostics.DebugChosenEnemyId,
                        debugChosenEnemyTeamId = diagnostics.DebugChosenEnemyTeamId,
                        debugChosenEnemyTeamAi = diagnostics.DebugChosenEnemyTeamAi,
                        debugChosenEnemyControlPlayerId = diagnostics.DebugChosenEnemyControlPlayerId,
                        debugChosenEnemyControlAi = diagnostics.DebugChosenEnemyControlAi,
                        debugChosenEnemyIsPlayersPlayerCharacter = diagnostics.DebugChosenEnemyIsPlayersPlayerCharacter,
                        debugChosenEnemyInteractiveObject = diagnostics.DebugChosenEnemyInteractiveObject,
                        debugChosenTargetRelationship = diagnostics.DebugChosenTargetRelationship,
                        debugEnemyPick = diagnostics.DebugEnemyPick,
                        debugEnemyReason = diagnostics.DebugEnemyReason,
                        debugEnemyX = diagnostics.DebugEnemyX,
                        debugEnemyY = diagnostics.DebugEnemyY,
                        debugEnemyCandidateCount = diagnostics.DebugEnemyCandidateCount,
                        debugAttackCandidateCount = diagnostics.DebugAttackCandidateCount,
                        debugAttackEvaluatedTargetCount = diagnostics.DebugAttackEvaluatedTargetCount,
                        debugAttackUsedSelfTarget = diagnostics.DebugAttackUsedSelfTarget,
                        debugAttackFailureReason = diagnostics.DebugAttackFailureReason,
                        debugAttackDetailCount = diagnostics.DebugAttackDetailCount,
                        debugAttackRejectionCounts = diagnostics.DebugAttackRejectionCounts,
                        debugAttackTargetDetails = diagnostics.DebugAttackTargetDetails,
                        debugReachableCellCount = diagnostics.DebugReachableCellCount,
                        debugReducingCellCount = diagnostics.DebugReducingCellCount,
                        debugAvoidedImmediateBacktrack = diagnostics.DebugAvoidedImmediateBacktrack,
                        debugMoveSourceX = diagnostics.DebugMoveSourceX,
                        debugMoveSourceY = diagnostics.DebugMoveSourceY,
                        debugMoveBaselineScore = diagnostics.DebugMoveBaselineScore,
                        debugCurrentDistToEnemy = diagnostics.DebugCurrentDistToEnemy,
                        debugChosenMoveDistToEnemy = diagnostics.DebugChosenMoveDistToEnemy,
                        debugChosenMoveDefensiveCover = diagnostics.DebugChosenMoveDefensiveCover,
                        debugChosenMoveTargetCover = diagnostics.DebugChosenMoveTargetCover,
                        debugChosenMoveScore = diagnostics.DebugChosenMoveScore,
                        debugChosenMoveChanceToHit = diagnostics.DebugChosenMoveChanceToHit,
                        debugChosenMoveWithinWalkRange = diagnostics.DebugChosenMoveWithinWalkRange,
                        debugProfileRange = diagnostics.DebugProfileRange,
                        debugShotDistanceToTarget = diagnostics.DebugShotDistanceToTarget,
                        debugShotChanceToHit = diagnostics.DebugShotChanceToHit,
                        inactiveSpawnManagerTag = diagnostics.InactiveSpawnManagerTag,
                        forceEndTurnForInactiveGroup = diagnostics.ForceEndTurnForInactiveGroup,
                        debugReasoning = debugReasoning,
                        command = plan.CommandName,
                        targetX = plan.TargetPosition.X,
                        targetY = plan.TargetPosition.Y,
                    });
                }
                catch
                {
                }
            }

            var executedPlan = plan;
            var seeds = executedPlan.IsMove ? new SeedPackage(0u, 0u, 0u, 0u) : _random.CreateSeedPackage();

            ICommand cmd;
            try
            {
                if (executedPlan.IsMove)
                {
                    cmd = new FollowPathCommand(executedPlan.Agent.Id, executedPlan.TargetPosition, _gameworld);
                }
                else
                {
                    cmd = new ActivatePositionTargetedActiveSkillCommand(
                        executedPlan.WeaponIndex,
                        executedPlan.SkillIndex,
                        executedPlan.SkillId,
                        executedPlan.Agent.Id,
                        executedPlan.TargetPosition,
                        _gameworld,
                        _random,
                        seeds);
                }
            }
            catch
            {
                // Fall back to end-turn if decision command construction fails.
                executedPlan = PlannedAiAction.CreateEndTurn(plan.Agent, TryGetAgentGridPositionOrDefault(plan.Agent), "command-build-fallback", "command-build-fallback", EndActorTurnSkillId);
                seeds = _random.CreateSeedPackage();
                cmd = new ActivatePositionTargetedActiveSkillCommand(
                    0,
                    0,
                    EndActorTurnSkillId,
                    executedPlan.Agent.Id,
                    executedPlan.TargetPosition,
                    _gameworld,
                    _random,
                    seeds);
            }

            bool madeProgress;
            if (executedPlan.IsMove)
            {
                madeProgress = ExecuteCommand(cmd, executedPlan.CommandName, null, null, null, executedPlan.TargetPosition.X, executedPlan.TargetPosition.Y, null);
            }
            else
            {
                madeProgress = ExecuteCommand(cmd, executedPlan.CommandName, executedPlan.WeaponIndex, executedPlan.SkillIndex, executedPlan.SkillId, executedPlan.TargetPosition.X, executedPlan.TargetPosition.Y, seeds);
            }

            // If the AI command was effectively a no-op (common when activity conditions fail), don't spin.
            // Instead, end the unit/team turn and move on.
            if (!madeProgress && !executedPlan.IsEndTurn)
            {
                var fallbackSeeds = _random.CreateSeedPackage();
                var fallbackPos = TryGetAgentGridPositionOrDefault(executedPlan.Agent);
                var fallbackDiagnostics = executedPlan.Diagnostics != null
                    ? CloneAiDiagnostics(executedPlan.Diagnostics)
                    : new AiPlanningDiagnostics();
                fallbackDiagnostics.DecisionNote = "fallback-end-turn";
                fallbackDiagnostics.DebugStage = "fallback-end-turn";
                if (string.IsNullOrEmpty(fallbackDiagnostics.DebugAttackFailureReason))
                {
                    fallbackDiagnostics.DebugAttackFailureReason = "command-execution-fallback";
                }
                var fallbackCmd = new ActivatePositionTargetedActiveSkillCommand(
                    0,
                    0,
                    EndTeamTurnSkillId,
                    executedPlan.Agent.Id,
                    fallbackPos,
                    _gameworld,
                    _random,
                    fallbackSeeds);

                var fallbackProgress = ExecuteCommand(fallbackCmd, "AI.EndTeamTurn", 0, 0, EndTeamTurnSkillId, fallbackPos.X, fallbackPos.Y, fallbackSeeds);
                if (!fallbackProgress)
                {
                    return false;
                }

                if (executedPlan.Agent != null)
                {
                    _aiDecisionLinkByAgentId.Remove(executedPlan.Agent.Id);
                }

                action = new AiTurnAction(
                    AiTurnActionKind.ActivateActiveSkill,
                    executedPlan.Agent.Id,
                    0,
                    0,
                    0,
                    0,
                    EndTeamTurnSkillId,
                    fallbackSeeds);
                return true;
            }

            if (executedPlan.IsMove)
            {
                if (executedPlan.Agent != null)
                {
                    _aiDecisionLinkByAgentId[executedPlan.Agent.Id] = new AiDecisionLinkState
                    {
                        Sequence = decisionSequence,
                        CommandName = executedPlan.CommandName,
                    };
                }

                action = new AiTurnAction(
                    AiTurnActionKind.FollowPath,
                    executedPlan.Agent.Id,
                    executedPlan.TargetPosition.X,
                    executedPlan.TargetPosition.Y,
                    0,
                    0,
                    0,
                    new SeedPackage(0u, 0u, 0u, 0u));
                return true;
            }

            if (executedPlan.Agent != null)
            {
                _aiDecisionLinkByAgentId.Remove(executedPlan.Agent.Id);
            }

            action = new AiTurnAction(
                AiTurnActionKind.ActivateActiveSkill,
                executedPlan.Agent.Id,
                executedPlan.TargetPosition.X,
                executedPlan.TargetPosition.Y,
                executedPlan.WeaponIndex,
                executedPlan.SkillIndex,
                executedPlan.SkillId,
                seeds);
            return true;
        }

        private Entity[] OrderByInitiative(Entity[] activatableMembers)
        {
            return (activatableMembers ?? new Entity[0])
                .Where(entity => entity != null)
                .OrderByDescending(entity => GetAiInitiative(entity))
                .ToArray();
        }

        private int GetAiInitiative(Entity entity)
        {
            if (_gameworld == null || _gameworld.EntitySystem == null || entity == null)
            {
                return 0;
            }

            AIBehaviourConfigurationComponent config;
            if (_gameworld.EntitySystem.TryGetComponent<AIBehaviourConfigurationComponent>(entity, out config) && config != null)
            {
                return config.Initiative;
            }

            return 0;
        }

        private void EnsureAttackableInteractiveEntitiesHaveDetection(Team actingTeam)
        {
            if (actingTeam == null || _gameworld == null || _gameworld.EntitySystem == null)
            {
                return;
            }

            TeamInfoComponent teamInfo;
            if (!_gameworld.EntitySystem.TryGetComponent<TeamInfoComponent>(EnvironmentEntity.Instance, out teamInfo) || teamInfo == null)
            {
                return;
            }

            foreach (var entity in _gameworld.EntitySystem.GetAllEntities())
            {
                if (entity == null || _gameworld.EntitySystem.HasComponent<DetectionComponent>(entity))
                {
                    continue;
                }

                TeamComponent team;
                if (!_gameworld.EntitySystem.TryGetComponent<TeamComponent>(entity, out team) || team == null)
                {
                    continue;
                }

                GameplayPropertiesComponent gp;
                if (!_gameworld.EntitySystem.TryGetComponent<GameplayPropertiesComponent>(entity, out gp)
                    || gp == null
                    || !gp.InteractiveObject
                    || gp.ActivityRequiredForInteraction != 90006UL)
                {
                    continue;
                }

                if (!_gameworld.EntitySystem.HasComponent<AttributeBackedStatusValueContainer>(entity)
                    || _gameworld.EntitySystem.IsAgentDeadOrDespawned(entity))
                {
                    continue;
                }

                var relation = teamInfo.GetRelationship(actingTeam.ID, team.TeamID);
                if (relation == null || relation.Id == Relationship.Ignored.Id)
                {
                    continue;
                }

                var detection = new DetectionComponent();
                _gameworld.EntitySystem.AddComponent<DetectionComponent>(entity, detection);

                CharacterSpawnInfoComponent spawnInfo;
                _gameworld.EntitySystem.TryGetComponent<CharacterSpawnInfoComponent>(entity, out spawnInfo);

                _logger.LogLow(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim-interactive-target-normalized",
                    peer = _peer,
                    missionInstanceId = _missionInstanceId,
                    mapName = _missionDefinition != null ? _missionDefinition.Name : null,
                    entityId = entity.Id,
                    teamId = team.TeamID,
                    relationId = relation.Id,
                    relationHostile = relation.Hostile,
                    interactiveObject = gp.InteractiveObject,
                    activityRequiredForInteraction = gp.ActivityRequiredForInteraction,
                    detectionRange = detection.Range,
                    spawnManagerTag = spawnInfo != null ? spawnInfo.SpawnManagerTag : null,
                });
            }
        }

        private bool IsAgentEligibleForCombatAction(Entity agent, out string spawnManagerTag)
        {
            spawnManagerTag = null;
            if (!HasHostileCombatTargetForAgent(agent))
            {
                return false;
            }

            if (_encounterActivationTracker == null || _gameworld == null || _gameworld.EntitySystem == null)
            {
                return true;
            }

            return _encounterActivationTracker.IsEntityGroupEngaged(agent, out spawnManagerTag);
        }

        private bool HasHostileCombatTargetForAgent(Entity agent)
        {
            if (_gameworld == null || _gameworld.EntitySystem == null || agent == null)
            {
                return true;
            }

            TeamComponent myTeam;
            if (!_gameworld.EntitySystem.TryGetComponent<TeamComponent>(agent, out myTeam) || myTeam == null)
            {
                return true;
            }

            TeamInfoComponent teamInfo;
            if (!_gameworld.EntitySystem.TryGetComponent<TeamInfoComponent>(EnvironmentEntity.Instance, out teamInfo) || teamInfo == null)
            {
                return true;
            }

            var hostileTeams = teamInfo.GetAllHostileTeamsFor(myTeam.TeamID);
            if (hostileTeams == null)
            {
                return false;
            }

            var hostileTeamSet = new HashSet<int>(hostileTeams);
            if (hostileTeamSet.Count == 0)
            {
                return false;
            }

            foreach (var other in _gameworld.EntitySystem.GetAllEntities())
            {
                if (other == null || other == agent)
                {
                    continue;
                }

                TeamComponent otherTeam;
                if (!_gameworld.EntitySystem.TryGetComponent<TeamComponent>(other, out otherTeam) || otherTeam == null)
                {
                    continue;
                }

                if (!hostileTeamSet.Contains(otherTeam.TeamID))
                {
                    continue;
                }

                GameplayPropertiesComponent gp;
                if (_gameworld.EntitySystem.TryGetComponent<GameplayPropertiesComponent>(other, out gp)
                    && gp != null
                    && gp.InteractiveObject)
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        private static AiPlanningDiagnostics CloneAiDiagnostics(AiPlanningDiagnostics source)
        {
            if (source == null)
            {
                return new AiPlanningDiagnostics();
            }

            return new AiPlanningDiagnostics
            {
                DecisionNote = source.DecisionNote,
                DebugStage = source.DebugStage,
                DebugDecisionSequence = source.DebugDecisionSequence,
                DebugDecisionParentSequence = source.DebugDecisionParentSequence,
                DebugDecisionPhase = source.DebugDecisionPhase,
                DebugRotationType = source.DebugRotationType,
                DebugRotationCount = source.DebugRotationCount,
                DebugRawSelection = source.DebugRawSelection,
                DebugResolvedActivityId = source.DebugResolvedActivityId,
                DebugHasAiConfig = source.DebugHasAiConfig,
                DebugHasLoadout = source.DebugHasLoadout,
                DebugSelectedWeaponIndex = source.DebugSelectedWeaponIndex,
                DebugSelectedWeaponSkillCount = source.DebugSelectedWeaponSkillCount,
                DebugPreferredEnemyId = source.DebugPreferredEnemyId,
                DebugChosenEnemyId = source.DebugChosenEnemyId,
                DebugChosenEnemyTeamId = source.DebugChosenEnemyTeamId,
                DebugChosenEnemyTeamAi = source.DebugChosenEnemyTeamAi,
                DebugChosenEnemyControlPlayerId = source.DebugChosenEnemyControlPlayerId,
                DebugChosenEnemyControlAi = source.DebugChosenEnemyControlAi,
                DebugChosenEnemyIsPlayersPlayerCharacter = source.DebugChosenEnemyIsPlayersPlayerCharacter,
                DebugChosenEnemyInteractiveObject = source.DebugChosenEnemyInteractiveObject,
                DebugChosenTargetRelationship = source.DebugChosenTargetRelationship,
                DebugEnemyPick = source.DebugEnemyPick,
                DebugEnemyReason = source.DebugEnemyReason,
                DebugEnemyX = source.DebugEnemyX,
                DebugEnemyY = source.DebugEnemyY,
                DebugEnemyCandidateCount = source.DebugEnemyCandidateCount,
                DebugAttackCandidateCount = source.DebugAttackCandidateCount,
                DebugAttackEvaluatedTargetCount = source.DebugAttackEvaluatedTargetCount,
                DebugAttackUsedSelfTarget = source.DebugAttackUsedSelfTarget,
                DebugAttackFailureReason = source.DebugAttackFailureReason,
                DebugAttackDetailCount = source.DebugAttackDetailCount,
                DebugAttackRejectionCounts = source.DebugAttackRejectionCounts,
                DebugAttackTargetDetails = source.DebugAttackTargetDetails,
                DebugReachableCellCount = source.DebugReachableCellCount,
                DebugReducingCellCount = source.DebugReducingCellCount,
                DebugAvoidedImmediateBacktrack = source.DebugAvoidedImmediateBacktrack,
                DebugMoveSourceX = source.DebugMoveSourceX,
                DebugMoveSourceY = source.DebugMoveSourceY,
                DebugMoveBaselineScore = source.DebugMoveBaselineScore,
                DebugCurrentDistToEnemy = source.DebugCurrentDistToEnemy,
                DebugChosenMoveDistToEnemy = source.DebugChosenMoveDistToEnemy,
                DebugChosenMoveDefensiveCover = source.DebugChosenMoveDefensiveCover,
                DebugChosenMoveTargetCover = source.DebugChosenMoveTargetCover,
                DebugChosenMoveScore = source.DebugChosenMoveScore,
                DebugChosenMoveChanceToHit = source.DebugChosenMoveChanceToHit,
                DebugChosenMoveWithinWalkRange = source.DebugChosenMoveWithinWalkRange,
                DebugProfileRange = source.DebugProfileRange,
                DebugShotDistanceToTarget = source.DebugShotDistanceToTarget,
                DebugShotChanceToHit = source.DebugShotChanceToHit,
                InactiveSpawnManagerTag = source.InactiveSpawnManagerTag,
                ForceEndTurnForInactiveGroup = source.ForceEndTurnForInactiveGroup,
            };
        }

        private static string BuildAiDecisionReasoning(PlannedAiAction action)
        {
            var diagnostics = action != null && action.Diagnostics != null ? action.Diagnostics : new AiPlanningDiagnostics();
            var targetPos = action != null ? action.TargetPosition : IntVector2D.Zero;
            var sb = new StringBuilder(256);

            sb.Append("note=");
            sb.Append(string.IsNullOrEmpty(diagnostics.DecisionNote) ? "none" : diagnostics.DecisionNote);

            sb.Append(";command=");
            sb.Append(action == null || string.IsNullOrEmpty(action.CommandName) ? "unknown" : action.CommandName);

            if (!string.IsNullOrEmpty(diagnostics.DebugStage))
            {
                sb.Append(";stage=");
                sb.Append(diagnostics.DebugStage);
            }

            if (action != null && action.IsMove)
            {
                sb.Append(";moveTarget=(");
                sb.Append(targetPos.X);
                sb.Append(",");
                sb.Append(targetPos.Y);
                sb.Append(")");

                if (diagnostics.DebugChosenEnemyId.HasValue)
                {
                    sb.Append(";enemyId=");
                    sb.Append(diagnostics.DebugChosenEnemyId.Value);
                }
                if (!string.IsNullOrEmpty(diagnostics.DebugEnemyPick))
                {
                    sb.Append(";enemyPick=");
                    sb.Append(diagnostics.DebugEnemyPick);
                }
                if (!string.IsNullOrEmpty(diagnostics.DebugEnemyReason))
                {
                    sb.Append(";enemyReason=");
                    sb.Append(diagnostics.DebugEnemyReason);
                }
                if (diagnostics.DebugEnemyX.HasValue && diagnostics.DebugEnemyY.HasValue)
                {
                    sb.Append(";enemyPos=(");
                    sb.Append(diagnostics.DebugEnemyX.Value);
                    sb.Append(",");
                    sb.Append(diagnostics.DebugEnemyY.Value);
                    sb.Append(")");
                }
                if (diagnostics.DebugCurrentDistToEnemy.HasValue)
                {
                    sb.Append(";distToEnemy=");
                    sb.Append(diagnostics.DebugCurrentDistToEnemy.Value);
                }
                if (diagnostics.DebugChosenMoveDistToEnemy.HasValue)
                {
                    sb.Append(";distAfterMove=");
                    sb.Append(diagnostics.DebugChosenMoveDistToEnemy.Value);
                }
                if (diagnostics.DebugReachableCellCount.HasValue)
                {
                    sb.Append(";reachable=");
                    sb.Append(diagnostics.DebugReachableCellCount.Value);
                }
                if (diagnostics.DebugReducingCellCount.HasValue)
                {
                    sb.Append(";reducing=");
                    sb.Append(diagnostics.DebugReducingCellCount.Value);
                }
                if (diagnostics.DebugAvoidedImmediateBacktrack.HasValue)
                {
                    sb.Append(";avoidedBacktrack=");
                    sb.Append(diagnostics.DebugAvoidedImmediateBacktrack.Value ? "true" : "false");
                }
                if (diagnostics.DebugChosenMoveDefensiveCover.HasValue)
                {
                    sb.Append(";defCover=");
                    sb.Append(diagnostics.DebugChosenMoveDefensiveCover.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (diagnostics.DebugChosenMoveTargetCover.HasValue)
                {
                    sb.Append(";targetCover=");
                    sb.Append(diagnostics.DebugChosenMoveTargetCover.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                    sb.Append(";targetExposure=");
                    sb.Append((1f - diagnostics.DebugChosenMoveTargetCover.Value).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (diagnostics.DebugChosenMoveScore.HasValue)
                {
                    sb.Append(";moveScore=");
                    sb.Append(diagnostics.DebugChosenMoveScore.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (diagnostics.DebugChosenMoveChanceToHit.HasValue)
                {
                    sb.Append(";offCth=");
                    sb.Append(diagnostics.DebugChosenMoveChanceToHit.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (diagnostics.DebugChosenMoveWithinWalkRange.HasValue)
                {
                    sb.Append(";walkMove=");
                    sb.Append(diagnostics.DebugChosenMoveWithinWalkRange.Value ? "true" : "false");
                }
            }
            else
            {
                sb.Append(";skill=");
                sb.Append(action != null ? action.SkillId : 0);
                sb.Append(";weaponIndex=");
                sb.Append(action != null ? action.WeaponIndex : 0);
                sb.Append(";skillIndex=");
                sb.Append(action != null ? action.SkillIndex : 0);
                sb.Append(";target=(");
                sb.Append(targetPos.X);
                sb.Append(",");
                sb.Append(targetPos.Y);
                sb.Append(")");

                if (diagnostics.DebugShotDistanceToTarget.HasValue)
                {
                    sb.Append(";shotDist=");
                    sb.Append(diagnostics.DebugShotDistanceToTarget.Value);
                }
                if (diagnostics.DebugShotChanceToHit.HasValue)
                {
                    sb.Append(";shotCth=");
                    sb.Append(diagnostics.DebugShotChanceToHit.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (!string.IsNullOrEmpty(diagnostics.DebugChosenTargetRelationship))
                {
                    sb.Append(";targetRelation=");
                    sb.Append(diagnostics.DebugChosenTargetRelationship);
                }
                if (diagnostics.DebugAttackUsedSelfTarget.HasValue)
                {
                    sb.Append(";selfTarget=");
                    sb.Append(diagnostics.DebugAttackUsedSelfTarget.Value ? "true" : "false");
                }
                if (diagnostics.DebugAttackCandidateCount.HasValue)
                {
                    sb.Append(";attackCandidates=");
                    sb.Append(diagnostics.DebugAttackCandidateCount.Value);
                }
                if (diagnostics.DebugAttackEvaluatedTargetCount.HasValue)
                {
                    sb.Append(";attackEvaluated=");
                    sb.Append(diagnostics.DebugAttackEvaluatedTargetCount.Value);
                }
                if (!string.IsNullOrEmpty(diagnostics.DebugAttackFailureReason))
                {
                    sb.Append(";attackFailure=");
                    sb.Append(diagnostics.DebugAttackFailureReason);
                }
            }

            if (diagnostics.DebugProfileRange.HasValue)
            {
                sb.Append(";profileRange=");
                sb.Append(diagnostics.DebugProfileRange.Value);
            }

            if (diagnostics.DebugResolvedActivityId != 0UL)
            {
                sb.Append(";resolvedActivity=");
                sb.Append(diagnostics.DebugResolvedActivityId);
            }
            if (diagnostics.DebugRawSelection != 0UL)
            {
                sb.Append(";rawSelection=");
                sb.Append(diagnostics.DebugRawSelection);
            }
            if (!string.IsNullOrEmpty(diagnostics.DebugRotationType))
            {
                sb.Append(";rotationType=");
                sb.Append(diagnostics.DebugRotationType);
            }
            if (diagnostics.DebugRotationCount.HasValue)
            {
                sb.Append(";rotationCount=");
                sb.Append(diagnostics.DebugRotationCount.Value);
            }
            if (diagnostics.DebugEnemyCandidateCount.HasValue)
            {
                sb.Append(";enemyCandidates=");
                sb.Append(diagnostics.DebugEnemyCandidateCount.Value);
            }

            return sb.ToString();
        }
    }
}
