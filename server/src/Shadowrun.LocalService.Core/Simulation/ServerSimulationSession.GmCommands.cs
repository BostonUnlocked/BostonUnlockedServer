using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cliffhanger.SRO.ServerClientCommons.GameLogic;
using Cliffhanger.SRO.ServerClientCommons.GameLogic.Calculations;
using Cliffhanger.SRO.ServerClientCommons.GameLogic.Components;
using Cliffhanger.SRO.ServerClientCommons.Gameworld;
using Cliffhanger.SRO.ServerClientCommons.Gameworld.Communication;
using SRO.Core.Compatibility.Gameplay.Levelrepresentation.Serialization;
using SRO.Core.Compatibility.Gameplay.Trigger;
using SRO.Core.Compatibility.Math;
using SRO.Core.Compatibility.Serialization;

namespace Shadowrun.LocalService.Core.Simulation
{
    public sealed partial class ServerSimulationSession
    {
        public const int MaxActiveGmActors = 40;
        private int _nextGmSpawnId = 90000;

        private static void SetTeamAiControlled(Team team, bool value)
        {
            if (team == null)
            {
                return;
            }
            try
            {
                var prop = typeof(Team).GetProperty("AIControlled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (prop != null)
                {
                    prop.SetValue(team, value, null);
                }
            }
            catch
            {
            }
        }

        private List<Entity> GetAllTeamEntitiesWithControl(TeamInfoComponent teamInfo)
        {
            var result = new List<Entity>();
            if (_gameworld == null || _gameworld.EntitySystem == null || teamInfo == null)
            {
                return result;
            }
            var seen = new HashSet<int>();
            foreach (var team in teamInfo)
            {
                if (team == null)
                {
                    continue;
                }
                foreach (var ent in team)
                {
                    if (ent == null || !seen.Add(ent.Id))
                    {
                        continue;
                    }
                    if (_gameworld.EntitySystem.HasComponent<ControlComponent>(ent))
                    {
                        result.Add(ent);
                    }
                }
            }
            return result;
        }

        private bool TryAutoSkipUnengagedAdversaryTurn(Team team, out AiTurnAction endAction)
        {
            endAction = null;
            if (team == null || _turnObserver == null || _encounterActivationTracker == null)
            {
                return false;
            }

            var members = _turnObserver.CurrentActivatableMembers;
            if (members == null || members.Length == 0)
            {
                return false;
            }

            for (var i = 0; i < members.Length; i++)
            {
                var ent = members[i];
                if (ent == null)
                {
                    continue;
                }
                string groupKey;
                if (_encounterActivationTracker.IsEntityGroupEngaged(ent, out groupKey)
                    || _encounterActivationTracker.TryEngageEntityFromCurrentPlayerVisibility(ent, out groupKey))
                {
                    // At least one enemy on this team is alerted -> let human adversary play!
                    return false;
                }
            }

            // All activatable enemies on this team are still unalerted Standby -> auto-end team turn
            var agent = members[0];
            var seeds = CreateSeedPackage();
            var pos = TryGetAgentGridPositionOrDefault(agent);
            var ok = ExecuteActivateSkill(0, 0, EndTeamTurnSkillId, agent.Id, pos.X, pos.Y, seeds);
            if (!ok)
            {
                return false;
            }

            endAction = new AiTurnAction(
                AiTurnActionKind.ActivateActiveSkill,
                agent.Id,
                pos.X,
                pos.Y,
                0,
                0,
                EndTeamTurnSkillId,
                seeds);
            return true;
        }

        public bool IsCurrentTeamAiControlled()
        {
            return _turnObserver != null && _turnObserver.CurrentTeam != null && _turnObserver.CurrentTeam.AIControlled;
        }

        public bool ExecuteGmSpawnActor(
            ulong templateId,
            int teamId,
            int x,
            int y,
            bool aiControlled,
            int hpOverride,
            out int spawnedEntityId,
            out int actualX,
            out int actualY,
            out uint[] postSeeds,
            out string error)
        {
            spawnedEntityId = 0;
            actualX = x;
            actualY = y;
            postSeeds = null;
            error = null;

            if (_gameworld == null || _gameworld.EntitySystem == null || _gameworld.CharacterSpawnService == null)
            {
                error = "Simulation is not initialized.";
                return false;
            }

            var teamInfoForCap = _gameworld.EntitySystem.GetComponent<TeamInfoComponent>(EnvironmentEntity.Instance);
            var activeCount = GetAllTeamEntitiesWithControl(teamInfoForCap).Count;
            if (activeCount >= MaxActiveGmActors)
            {
                error = string.Format("Active actor cap ({0}) reached.", MaxActiveGmActors);
                return false;
            }

            if (templateId == 0UL)
            {
                error = "Invalid enemy template ID.";
                return false;
            }

            if (teamId <= 0)
            {
                teamId = 2;
            }

            var spawnId = ++_nextGmSpawnId;
            var spawnPointDef = new SpawnpointDefinition
            {
                ID = spawnId,
                Priority = 0,
                Position = new SerializableIntVector2 { X = x, Y = y },
                ViewDirection = new SerializableIntVector2 { X = 0, Y = -1 },
                Template = templateId,
                IsPlayerSpawn = false,
                IsHenchmanSpawn = false,
                IsRoleSpawn = false,
                RoleName = string.Empty,
                SpawnPointId = "gm_spawn_" + spawnId.ToString(),
                DeathActivities = new ActivityRef[0],
                OnActivatedActivities = new ActivityRef[0],
                OnDeactivatedActivities = new ActivityRef[0],
                OnSpawnActivities = new ActivityRef[0],
                StatusValueDependentActivities = new StatusValueDependentActivity[0],
                BlockedGridCells = new SerializableIntVector2[0],
            };

            var spawnPosition = new SpawnPosition(new IntVector2D(x, y), new IntVector2D(0, -1));
            var spawnInfo = new CharacterSpawnInfo(
                new SpawnPointId(spawnId),
                teamId,
                templateId,
                spawnPosition,
                spawnPointDef,
                null,
                false);

            LogicSpawnResult spawnRes;
            try
            {
                spawnRes = _gameworld.CharacterSpawnService.SpawnCharacter(new SpawnGroupId(spawnId), spawnInfo, "gm_spawn");
            }
            catch (Exception ex)
            {
                error = "Spawn failed: " + ex.Message;
                return false;
            }

            if (spawnRes == null || spawnRes.Entity == null)
            {
                error = "Target cell is blocked or template could not be spawned.";
                return false;
            }

            var ent = spawnRes.Entity;
            spawnedEntityId = ent.Id;

            // Capture actual resolved grid position (in case requested tile was occupied and closestFreePosition shifted)
            var resolvedPos = TryGetAgentGridPositionOrDefault(ent);
            actualX = resolvedPos.X;
            actualY = resolvedPos.Y;

            // Configure Direct GM vs AI control consistently with team AIControlled flag
            _gameworld.EntitySystem.RemoveComponent<ControlComponent>(ent);
            if (aiControlled || _adversaryPlayerId == 0UL)
            {
                _gameworld.EntitySystem.AddComponent<ControlComponent>(ent, ControlComponent.CreateForAI());
            }
            else
            {
                _gameworld.EntitySystem.AddComponent<ControlComponent>(ent, ControlComponent.CreateForHumanPlayer(_adversaryPlayerId));
            }

            // Immediately engage spawned unit in combat
            if (_encounterActivationTracker != null)
            {
                _encounterActivationTracker.MoveToCombatState("gm_spawn");
            }

            // Optional HP override
            if (hpOverride > 0)
            {
                try
                {
                    var sv = _gameworld.EntitySystem.GetComponent<AttributeBackedStatusValueContainer>(ent);
                    if (sv != null && sv.DoesContain(458753UL))
                    {
                        sv[458753UL].SetUnmodifiedValue((float)hpOverride);
                    }
                }
                catch
                {
                }
            }

            var nextSeeds = CreateSeedPackage();
            postSeeds = new[] { nextSeeds.Seed0, nextSeeds.Seed1, nextSeeds.Seed2, nextSeeds.Seed3 };
            return true;
        }

        public bool ExecuteGmDespawnActor(int entityId, bool killInsteadOfRemove, out string error)
        {
            error = null;
            if (_gameworld == null || _gameworld.EntitySystem == null)
            {
                error = "Simulation not initialized.";
                return false;
            }

            Entity entity;
            if (!_gameworld.EntitySystem.TryGet(entityId, out entity) || entity == null)
            {
                error = "Entity not found.";
                return false;
            }

            try
            {
                if (!killInsteadOfRemove)
                {
                    DespawnHelper.DespawnEntity(entity, _gameworld);
                }
                else
                {
                    var sv = _gameworld.EntitySystem.GetComponent<AttributeBackedStatusValueContainer>(entity);
                    if (sv != null && sv.DoesContain(458753UL))
                    {
                        sv[458753UL].SetUnmodifiedValue(0f);
                    }
                    if (_gameworld.EntityStateChangeObserver != null)
                    {
                        _gameworld.EntityStateChangeObserver.ProcessAllEntityStates();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Despawn failed: " + ex.Message;
                return false;
            }
        }

        public bool ExecuteGmModifyActor(int entityId, int hpDelta, int apDelta, int newTeamId, out string error)
        {
            error = null;
            if (_gameworld == null || _gameworld.EntitySystem == null)
            {
                error = "Simulation not initialized.";
                return false;
            }

            Entity entity;
            if (!_gameworld.EntitySystem.TryGet(entityId, out entity) || entity == null)
            {
                error = "Entity not found.";
                return false;
            }

            try
            {
                var sv = _gameworld.EntitySystem.GetComponent<AttributeBackedStatusValueContainer>(entity);
                if (sv != null && hpDelta != 0 && sv.DoesContain(458753UL))
                {
                    var cur = sv[458753UL].Value;
                    var next = Math.Max(0f, cur + hpDelta);
                    sv[458753UL].SetUnmodifiedValue(next);
                    if (next <= 0f && _gameworld.EntityStateChangeObserver != null)
                    {
                        _gameworld.EntityStateChangeObserver.ProcessAllEntityStates();
                    }
                }
                if (sv != null && apDelta != 0 && sv.DoesContain(458754UL))
                {
                    var curAp = sv[458754UL].Value;
                    var nextAp = Math.Max(0f, curAp + apDelta);
                    sv[458754UL].SetUnmodifiedValue(nextAp);
                }
                if (newTeamId >= 0)
                {
                    var teamInfo = _gameworld.EntitySystem.GetComponent<TeamInfoComponent>(EnvironmentEntity.Instance);
                    var targetTeam = teamInfo != null ? teamInfo[newTeamId] : null;
                    if (targetTeam != null)
                    {
                        TeamComponent tc;
                        if (_gameworld.EntitySystem.TryGetComponent<TeamComponent>(entity, out tc) && tc != null)
                        {
                            var oldTeam = teamInfo[tc.TeamID];
                            if (oldTeam != null) oldTeam.Remove(entity);
                            _gameworld.EntitySystem.RemoveComponent<TeamComponent>(entity);
                        }
                        targetTeam.Add(entity);
                        _gameworld.EntitySystem.AddComponent<TeamComponent>(entity, new TeamComponent(targetTeam));

                        // Update ControlComponent & EncounterActivationTracker to match new team
                        _gameworld.EntitySystem.RemoveComponent<ControlComponent>(entity);
                        if (targetTeam.AIControlled)
                        {
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(entity, ControlComponent.CreateForAI());
                        }
                        else if (targetTeam.HumanPlayers != null && targetTeam.HumanPlayers.Any())
                        {
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(entity, ControlComponent.CreateForHumanPlayer(targetTeam.HumanPlayers.First()));
                        }
                        else
                        {
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(entity, ControlComponent.CreateForAI());
                        }

                        if (_encounterActivationTracker != null)
                        {
                            _encounterActivationTracker.ChangeTeam(entity, targetTeam);
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Modify failed: " + ex.Message;
                return false;
            }
        }

        public bool ExecuteGmToggleDoor(string doorId, bool open, out string error)
        {
            error = null;
            if (_gameworld == null || _gameworld.EntitySystem == null || string.IsNullOrEmpty(doorId))
            {
                error = "Invalid door toggle request.";
                return false;
            }

            try
            {
                // Resolve door entity by UniqueGameObjectIdentifier, CharacterId, or numeric Entity.Id
                Entity matched = null;
                int parsedId;
                if (int.TryParse(doorId, out parsedId) && parsedId > 0)
                {
                    _gameworld.EntitySystem.TryGet(parsedId, out matched);
                }

                if (matched == null)
                {
                    foreach (var candidate in _gameworld.EntitySystem.GetAllEntities())
                    {
                        if (candidate == null) continue;
                        GameplayPropertiesComponent gp;
                        if (_gameworld.EntitySystem.TryGetComponent<GameplayPropertiesComponent>(candidate, out gp) && gp != null)
                        {
                            if (string.Equals(gp.UniqueGameObjectIdentifier, doorId, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(gp.CharacterId, doorId, StringComparison.OrdinalIgnoreCase))
                            {
                                matched = candidate;
                                break;
                            }
                        }
                    }
                }

                if (matched == null)
                {
                    error = "Door entity not found: " + doorId;
                    return false;
                }

                CharacterStateComponent state;
                if (_gameworld.EntitySystem.TryGetComponent<CharacterStateComponent>(matched, out state) && state != null)
                {
                    if (open)
                    {
                        state.Deactivate();
                    }
                    else
                    {
                        state.Activate();
                    }
                    if (_gameworld.EntityStateChangeObserver != null)
                    {
                        _gameworld.EntityStateChangeObserver.ProcessAllEntityStates();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Door toggle failed: " + ex.Message;
                return false;
            }
        }

        public bool ExecuteGmSetControlMode(int entityId, int teamId, bool aiControlled, out string error)
        {
            error = null;
            if (_gameworld == null || _gameworld.EntitySystem == null)
            {
                error = "Simulation not initialized.";
                return false;
            }

            try
            {
                var teamInfo = _gameworld.EntitySystem.GetComponent<TeamInfoComponent>(EnvironmentEntity.Instance);
                if (entityId > 0)
                {
                    Entity entity;
                    if (!_gameworld.EntitySystem.TryGet(entityId, out entity) || entity == null)
                    {
                        error = "Entity not found.";
                        return false;
                    }
                    _gameworld.EntitySystem.RemoveComponent<ControlComponent>(entity);
                    if (aiControlled || _adversaryPlayerId == 0UL)
                    {
                        _gameworld.EntitySystem.AddComponent<ControlComponent>(entity, ControlComponent.CreateForAI());
                    }
                    else
                    {
                        _gameworld.EntitySystem.AddComponent<ControlComponent>(entity, ControlComponent.CreateForHumanPlayer(_adversaryPlayerId));
                    }
                    return true;
                }

                if (teamInfo != null)
                {
                    foreach (var team in teamInfo)
                    {
                        if (team == null || team.ID == 0)
                        {
                            continue;
                        }
                        if (teamId > 0 && team.ID != teamId)
                        {
                            continue;
                        }
                        SetTeamAiControlled(team, aiControlled);
                        if (!aiControlled && _adversaryPlayerId != 0UL)
                        {
                            if (team.HumanPlayers == null || !team.HumanPlayers.Contains(_adversaryPlayerId))
                            {
                                team.AddHumanPlayer(_adversaryPlayerId);
                            }
                        }
                    }

                    var allControlled = GetAllTeamEntitiesWithControl(teamInfo);
                    for (var i = 0; i < allControlled.Count; i++)
                    {
                        TeamComponent tc;
                        if (!_gameworld.EntitySystem.TryGetComponent<TeamComponent>(allControlled[i], out tc) || tc == null || tc.TeamID == 0)
                        {
                            continue;
                        }
                        if (teamId > 0 && tc.TeamID != teamId)
                        {
                            continue;
                        }
                        _gameworld.EntitySystem.RemoveComponent<ControlComponent>(allControlled[i]);
                        if (aiControlled || _adversaryPlayerId == 0UL)
                        {
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(allControlled[i], ControlComponent.CreateForAI());
                        }
                        else
                        {
                            _gameworld.EntitySystem.AddComponent<ControlComponent>(allControlled[i], ControlComponent.CreateForHumanPlayer(_adversaryPlayerId));
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Control mode switch failed: " + ex.Message;
                return false;
            }
        }

        public Dictionary<string, object> BuildLightStateChecksum()
        {
            var actorCount = 0;
            try
            {
                if (_gameworld != null && _gameworld.EntitySystem != null)
                {
                    var teamInfo = _gameworld.EntitySystem.GetComponent<TeamInfoComponent>(EnvironmentEntity.Instance);
                    actorCount = GetAllTeamEntitiesWithControl(teamInfo).Count;
                }
            }
            catch
            {
            }

            return new Dictionary<string, object>
            {
                { "round", GetCurrentRound() },
                { "currentTeamId", _turnObserver != null && _turnObserver.CurrentTeam != null ? _turnObserver.CurrentTeam.ID : -1 },
                { "actorCount", actorCount },
                { "commandCount", ExecutedCommandCount },
                { "isStopped", _simulation != null && _simulation.IsMissionStopped },
            };
        }
    }
}
