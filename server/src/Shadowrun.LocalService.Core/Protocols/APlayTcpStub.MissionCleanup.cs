using System;
using System.Collections.Generic;
using System.Threading;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub
    {
        private sealed class SoloMissionSessionState
        {
            public SoloMissionSessionState(string peer, string mapName, uint seed0, uint seed1, uint seed2, uint seed3, ServerSimulationSession simulation, string missionInstanceId)
            {
                Peer = peer;
                MapName = mapName;
                Seed0 = seed0;
                Seed1 = seed1;
                Seed2 = seed2;
                Seed3 = seed3;
                Simulation = simulation;
                MissionInstanceId = missionInstanceId;
                CreatedUtc = DateTime.UtcNow;
            }

            public readonly string Peer;
            public readonly string MapName;
            public readonly uint Seed0;
            public readonly uint Seed1;
            public readonly uint Seed2;
            public readonly uint Seed3;
            public readonly DateTime CreatedUtc;
            public readonly ServerSimulationSession Simulation;
            public readonly string MissionInstanceId;
        }

        private static readonly TimeSpan MissionCleanupInterval = TimeSpan.FromSeconds(30);

        private readonly object _soloMissionLock = new object();
        private readonly Dictionary<string, SoloMissionSessionState> _soloMissionSessions = new Dictionary<string, SoloMissionSessionState>(StringComparer.OrdinalIgnoreCase);
        private readonly Timer _missionCleanupTimer;
        private int _missionCleanupInProgress;

        private void ResolveHostNamesForMissionLog(
            string coopGroupName,
            Guid activeIdentityGuid,
            string activeIdentityHash,
            int activeCareerIndex,
            string activeCharacterName,
            out Guid hostAccountId,
            out string hostCharacterName,
            out string hostDisplayName)
        {
            hostAccountId = activeIdentityGuid;
            hostCharacterName = activeCharacterName;
            hostDisplayName = null;

            if (!IsNullOrWhiteSpace(coopGroupName))
            {
                Guid leaderAccountId;
                if (CoopGroupHostRegistry.TryGetLeader(coopGroupName, out leaderAccountId) && leaderAccountId != Guid.Empty)
                {
                    hostAccountId = leaderAccountId;
                    if (leaderAccountId != activeIdentityGuid)
                    {
                        hostCharacterName = null;
                    }
                }
            }

            var hostIdentityHash = hostAccountId != Guid.Empty
                ? hostAccountId.ToString("D")
                : activeIdentityHash;

            if (IsNullOrWhiteSpace(hostCharacterName) && hostAccountId != Guid.Empty && _hubPresenceRegistry != null)
            {
                try
                {
                    HubPresenceRegistry.Participant presence;
                    if (_hubPresenceRegistry.TryGetParticipantForAccount(hostAccountId, out presence)
                        && presence != null
                        && !IsNullOrWhiteSpace(presence.CharacterName))
                    {
                        hostCharacterName = presence.CharacterName;
                    }
                }
                catch
                {
                }
            }

            if (IsNullOrWhiteSpace(hostCharacterName) && !IsNullOrWhiteSpace(coopGroupName) && hostAccountId != Guid.Empty)
            {
                try
                {
                    var participants = GetCoopMissionParticipantsSnapshot(coopGroupName);
                    for (var i = 0; i < participants.Length; i++)
                    {
                        var participant = participants[i];
                        if (participant != null && participant.IdentityGuid == hostAccountId && _userStore != null && !IsNullOrWhiteSpace(participant.IdentityHash))
                        {
                            var participantSlot = _userStore.GetOrCreateCareer(participant.IdentityHash, participant.CareerIndex, false);
                            if (participantSlot != null && !IsNullOrWhiteSpace(participantSlot.CharacterName))
                            {
                                hostCharacterName = participantSlot.CharacterName;
                                break;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            if (_userStore != null && !IsNullOrWhiteSpace(hostIdentityHash))
            {
                try
                {
                    if (IsNullOrWhiteSpace(hostCharacterName))
                    {
                        var careerIndex = hostAccountId == activeIdentityGuid
                            ? activeCareerIndex
                            : _userStore.GetLastCareerIndex(hostIdentityHash);
                        if (careerIndex < 0)
                        {
                            careerIndex = 0;
                        }

                        var slot = _userStore.GetOrCreateCareer(hostIdentityHash, careerIndex, false);
                        if (slot != null && !IsNullOrWhiteSpace(slot.CharacterName))
                        {
                            hostCharacterName = slot.CharacterName;
                        }
                    }

                    hostDisplayName = _userStore.GetDisplayName(hostIdentityHash);
                }
                catch
                {
                }
            }

            if (IsNullOrWhiteSpace(hostCharacterName))
            {
                hostCharacterName = !IsNullOrWhiteSpace(activeCharacterName) ? activeCharacterName : hostDisplayName;
            }
        }

        private void LogMissionReplayConfig(
            string missionInstanceId,
            string mode,
            string mapName,
            string coopGroupName,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3,
            string compressedMatchConfiguration,
            string storyLine,
            int chapter,
            ServerSimulationSession simulationSession,
            object[] participants)
        {
            if (_logger == null || IsNullOrWhiteSpace(missionInstanceId))
            {
                return;
            }

            try
            {
                var seeds = new uint[] { seed0, seed1, seed2, seed3 };
                var aiSeeds = simulationSession != null ? simulationSession.AiPlannerSeeds : null;
                var initialSnapshot = simulationSession != null ? simulationSession.BuildCompactLogSnapshot(true, true) : null;

                _logger.LogMissionOnly(missionInstanceId, "info", new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "mission-replay-config",
                    missionInstanceId = missionInstanceId,
                    mode = mode,
                    mapName = mapName,
                    missionLevel = simulationSession != null ? simulationSession.MissionLevelName : null,
                    coopGroupName = coopGroupName,
                    seed0 = seed0,
                    seed1 = seed1,
                    seed2 = seed2,
                    seed3 = seed3,
                    seeds = seeds,
                    seedsHex = RequestLogger.FormatSeedsHex(seeds),
                    aiPlannerSeeds = aiSeeds,
                    aiPlannerSeedsHex = RequestLogger.FormatSeedsHex(aiSeeds),
                    useFixedMissionSeeds = _options != null && _options.UseFixedMissionSeeds,
                    enableAiLogic = _options != null && _options.EnableAiLogic,
                    storyLine = storyLine,
                    chapter = chapter,
                    staticDataVersion = simulationSession != null ? simulationSession.StaticDataVersion : null,
                    compressedMatchConfiguration = compressedMatchConfiguration,
                    participants = participants,
                    initialSnapshot = initialSnapshot,
                });
            }
            catch
            {
            }
        }

        private static object BuildMissionEndSummary(ServerSimulationSession simulationSession)
        {
            if (simulationSession == null)
            {
                return null;
            }

            try
            {
                return new
                {
                    commandCount = simulationSession.ExecutedCommandCount,
                    round = simulationSession.GetCurrentRound(),
                    isMissionStarted = simulationSession.IsMissionStarted,
                    isMissionStopped = simulationSession.IsMissionStopped,
                    hasMissionEnded = simulationSession.HasMissionEnded(),
                    finalRngSeeds = simulationSession.GetCurrentRngSeeds(),
                    finalSnapshot = simulationSession.BuildCompactLogSnapshot(true, false),
                };
            }
            catch
            {
                return null;
            }
        }

        private void RegisterSoloMissionSession(string peer, string mapName, uint seed0, uint seed1, uint seed2, uint seed3, ServerSimulationSession simulationSession, Guid accountId, int careerIndex, object syncRoot, string missionInstanceId)
        {
            if (IsNullOrWhiteSpace(peer) || simulationSession == null)
            {
                return;
            }

            var current = new SoloMissionSessionState(peer, mapName, seed0, seed1, seed2, seed3, simulationSession, missionInstanceId);
            SoloMissionSessionState previous = null;
            lock (_soloMissionLock)
            {
                if (_soloMissionSessions.TryGetValue(peer, out previous)
                    && previous != null
                    && object.ReferenceEquals(previous.Simulation, simulationSession))
                {
                    previous = null;
                }

                _soloMissionSessions[peer] = current;
            }

            if (_debugMissionRegistry != null)
            {
                _debugMissionRegistry.RegisterMission(peer, "solo", peer, null, accountId, careerIndex, mapName, seed0, seed1, seed2, seed3, simulationSession, syncRoot);
            }

            if (previous != null)
            {
                var previousSummary = BuildMissionEndSummary(previous.Simulation);
                if (previous.Simulation != null)
                {
                    try
                    {
                        previous.Simulation.Stop();
                    }
                    catch
                    {
                    }
                }

                if (!IsNullOrWhiteSpace(previous.MissionInstanceId))
                {
                    _logger.EndMissionLog(previous.MissionInstanceId, "superseded", previousSummary);
                }
            }
        }

        private void StopAndForgetSoloMission(string peer, string reason)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            SoloMissionSessionState sessionState = null;
            lock (_soloMissionLock)
            {
                if (_soloMissionSessions.TryGetValue(peer, out sessionState) && sessionState != null)
                {
                    _soloMissionSessions.Remove(peer);
                }
                else
                {
                    sessionState = null;
                }
            }

            var simulationSession = sessionState != null ? sessionState.Simulation : null;
            var missionInstanceId = sessionState != null ? sessionState.MissionInstanceId : null;
            var endSummary = BuildMissionEndSummary(simulationSession);

            CloseSpectatableMission(peer, null);

            if (simulationSession != null)
            {
                try
                {
                    simulationSession.Stop();
                }
                catch
                {
                }

                try
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim-cleanup",
                        peer = peer,
                        missionInstanceId = missionInstanceId,
                        reason = reason ?? string.Empty,
                    });
                }
                catch
                {
                }
            }

            if (!IsNullOrWhiteSpace(missionInstanceId))
            {
                _logger.EndMissionLog(missionInstanceId, reason ?? "solo-stop", endSummary);
            }

            if (_debugMissionRegistry != null)
            {
                _debugMissionRegistry.UnregisterMission(peer);
            }

            MissionRuntimeRegistry.MarkSoloMissionEnded(peer);
        }

        private void SweepDisconnectedMissionSessions(object state)
        {
            if (Interlocked.Exchange(ref _missionCleanupInProgress, 1) != 0)
            {
                return;
            }

            try
            {
                CleanupDisconnectedSoloMissionSessions();
                CleanupDisconnectedCoopMissionSessions();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _missionCleanupInProgress, 0);
            }
        }

        private void CleanupDisconnectedSoloMissionSessions()
        {
            List<string> disconnectedPeers = null;
            lock (_soloMissionLock)
            {
                foreach (var kvp in _soloMissionSessions)
                {
                    if (!ConnectedPeerRegistry.IsConnected(kvp.Key))
                    {
                        if (disconnectedPeers == null)
                        {
                            disconnectedPeers = new List<string>();
                        }

                        disconnectedPeers.Add(kvp.Key);
                    }
                }
            }

            if (disconnectedPeers == null)
            {
                return;
            }

            for (var i = 0; i < disconnectedPeers.Count; i++)
            {
                StopAndForgetSoloMission(disconnectedPeers[i], "background-disconnect-sweep");
            }
        }

        private void CleanupDisconnectedCoopMissionSessions()
        {
            List<KeyValuePair<string, string>> staleParticipants = null;
            List<string> emptyGroups = null;

            lock (_coopMissionLock)
            {
                foreach (var kvp in _coopMissionParticipants)
                {
                    var coopGroupName = kvp.Key;
                    var list = kvp.Value;
                    var hasConnectedParticipant = false;

                    if (list != null)
                    {
                        for (var i = 0; i < list.Count; i++)
                        {
                            var participant = list[i];
                            if (participant == null || IsNullOrWhiteSpace(participant.Peer) || !ConnectedPeerRegistry.IsConnected(participant.Peer))
                            {
                                if (staleParticipants == null)
                                {
                                    staleParticipants = new List<KeyValuePair<string, string>>();
                                }

                                staleParticipants.Add(new KeyValuePair<string, string>(coopGroupName, participant != null ? participant.Peer : null));
                                continue;
                            }

                            hasConnectedParticipant = true;
                        }
                    }

                    if (!hasConnectedParticipant)
                    {
                        if (emptyGroups == null)
                        {
                            emptyGroups = new List<string>();
                        }

                        emptyGroups.Add(coopGroupName);
                    }
                }

                foreach (var kvp in _coopMissionSessions)
                {
                    if (_coopMissionParticipants.ContainsKey(kvp.Key))
                    {
                        continue;
                    }

                    if (emptyGroups == null)
                    {
                        emptyGroups = new List<string>();
                    }

                    emptyGroups.Add(kvp.Key);
                }
            }

            if (staleParticipants != null)
            {
                for (var i = 0; i < staleParticipants.Count; i++)
                {
                    var stale = staleParticipants[i];
                    if (!IsNullOrWhiteSpace(stale.Value))
                    {
                        UnregisterCoopMissionParticipant(stale.Key, stale.Value);
                    }
                }
            }

            if (emptyGroups != null)
            {
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < emptyGroups.Count; i++)
                {
                    var coopGroupName = emptyGroups[i];
                    if (IsNullOrWhiteSpace(coopGroupName) || !visited.Add(coopGroupName))
                    {
                        continue;
                    }

                    TryStopEmptyCoopMissionGroup(coopGroupName, "background-disconnect-sweep");
                }
            }
        }
    }
}