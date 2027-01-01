using System;
using System.Collections.Generic;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub
    {
        private const int MaxRecordedMissionCommands = 4096;

        private sealed class RecordedMissionCommand
        {
            public int Seq;
            public string Kind; // "follow_path" | "activate_skill" | "leave_mission" | "stop" | "gm_event"
            public int AgentId;
            public int TargetX;
            public int TargetY;
            public int WeaponIndex;
            public int SkillIndex;
            public int SkillId;
            public uint[] Seeds;
            public ulong ParticipantId;
            public string GmAction;
            public Dictionary<string, object> GmPayload;

            public Dictionary<string, object> ToDto(string sessionId)
            {
                var d = new Dictionary<string, object>
                {
                    { "seq", Seq },
                    { "sessionId", sessionId ?? string.Empty },
                    { "kind", Kind ?? string.Empty },
                };

                if (string.Equals(Kind, "follow_path", StringComparison.Ordinal))
                {
                    d["agentId"] = AgentId;
                    d["targetX"] = TargetX;
                    d["targetY"] = TargetY;
                }
                else if (string.Equals(Kind, "activate_skill", StringComparison.Ordinal))
                {
                    d["weaponIndex"] = WeaponIndex;
                    d["skillIndex"] = SkillIndex;
                    d["skillId"] = SkillId;
                    d["agentId"] = AgentId;
                    d["targetX"] = TargetX;
                    d["targetY"] = TargetY;
                    d["seeds"] = Seeds ?? new uint[4];
                }
                else if (string.Equals(Kind, "leave_mission", StringComparison.Ordinal))
                {
                    d["participantId"] = ParticipantId.ToString();
                }
                else if (string.Equals(Kind, "gm_event", StringComparison.Ordinal))
                {
                    d["action"] = GmAction ?? string.Empty;
                    d["payload"] = GmPayload ?? new Dictionary<string, object>();
                }

                return d;
            }
        }

        private sealed class SpectatorSubscriber
        {
            public string Peer;
            public Guid AccountId;
            public string SessionId;
        }

        private sealed class SpectatableMissionRecord
        {
            public readonly object Sync = new object();
            public string SessionId;
            public string Mode; // "solo" | "coop" | "adversarial" | "gm" | "custom"
            public string MapName;
            public string SoloPeer;
            public string CoopGroupName;
            public uint Seed0;
            public uint Seed1;
            public uint Seed2;
            public uint Seed3;
            public string CompressedMatchConfiguration;
            public ServerSimulationSession Simulation;
            public object SimulationSync;
            public Guid HostAccountId;
            public HashSet<Guid> ParticipantAccountIds = new HashSet<Guid>();
            public List<RecordedMissionCommand> CommandLog = new List<RecordedMissionCommand>();
            public List<SpectatorSubscriber> Spectators = new List<SpectatorSubscriber>();
            public int NextSeq;
            public bool LogTruncated;
            public bool Ended;
        }

        private readonly object _spectateLock = new object();
        private readonly Dictionary<string, SpectatableMissionRecord> _spectatableBySessionId = new Dictionary<string, SpectatableMissionRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _spectateSessionBySoloPeer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _spectateSessionByCoopGroup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _spectatingSessionBySpectatorPeer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private void RegisterSpectatableSoloMission(
            string peer,
            string missionInstanceId,
            string mapName,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3,
            string compressedMatchConfiguration,
            ServerSimulationSession simulation,
            object simulationSync,
            Guid accountId)
        {
            if (IsNullOrWhiteSpace(peer) || IsNullOrWhiteSpace(compressedMatchConfiguration))
            {
                return;
            }

            var sessionId = !IsNullOrWhiteSpace(missionInstanceId)
                ? missionInstanceId
                : ("solo_" + Guid.NewGuid().ToString("N").Substring(0, 12));

            var rec = new SpectatableMissionRecord
            {
                SessionId = sessionId,
                Mode = Levels.CustomLevelRegistry.IsCustomMapName(mapName) ? "custom" : "solo",
                MapName = mapName ?? string.Empty,
                SoloPeer = peer,
                Seed0 = seed0,
                Seed1 = seed1,
                Seed2 = seed2,
                Seed3 = seed3,
                CompressedMatchConfiguration = compressedMatchConfiguration,
                Simulation = simulation,
                SimulationSync = simulationSync,
                HostAccountId = accountId,
            };
            if (accountId != Guid.Empty)
            {
                rec.ParticipantAccountIds.Add(accountId);
            }

            lock (_spectateLock)
            {
                _spectatableBySessionId[sessionId] = rec;
                _spectateSessionBySoloPeer[peer] = sessionId;
            }
        }

        private void RegisterOrUpdateSpectatableCoopMission(
            string coopGroupName,
            string missionInstanceId,
            string mode,
            string mapName,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3,
            string compressedMatchConfiguration,
            ServerSimulationSession simulation,
            object simulationSync,
            Guid participantAccountId)
        {
            if (IsNullOrWhiteSpace(coopGroupName))
            {
                return;
            }

            lock (_spectateLock)
            {
                string existingId;
                SpectatableMissionRecord rec = null;
                if (_spectateSessionByCoopGroup.TryGetValue(coopGroupName, out existingId) && !IsNullOrWhiteSpace(existingId))
                {
                    _spectatableBySessionId.TryGetValue(existingId, out rec);
                }

                if (rec == null)
                {
                    var sessionId = !IsNullOrWhiteSpace(missionInstanceId)
                        ? missionInstanceId
                        : ("coop_" + Guid.NewGuid().ToString("N").Substring(0, 12));
                    rec = new SpectatableMissionRecord
                    {
                        SessionId = sessionId,
                        Mode = !IsNullOrWhiteSpace(mode) ? mode : "coop",
                        MapName = mapName ?? string.Empty,
                        CoopGroupName = coopGroupName,
                        Seed0 = seed0,
                        Seed1 = seed1,
                        Seed2 = seed2,
                        Seed3 = seed3,
                        CompressedMatchConfiguration = compressedMatchConfiguration ?? string.Empty,
                        Simulation = simulation,
                        SimulationSync = simulationSync,
                        HostAccountId = participantAccountId,
                    };
                    _spectatableBySessionId[sessionId] = rec;
                    _spectateSessionByCoopGroup[coopGroupName] = sessionId;
                }
                else
                {
                    if (!IsNullOrWhiteSpace(compressedMatchConfiguration))
                    {
                        rec.CompressedMatchConfiguration = compressedMatchConfiguration;
                    }
                    if (simulation != null)
                    {
                        rec.Simulation = simulation;
                    }
                    if (simulationSync != null)
                    {
                        rec.SimulationSync = simulationSync;
                    }
                    if (!IsNullOrWhiteSpace(mode))
                    {
                        rec.Mode = mode;
                    }
                }

                if (participantAccountId != Guid.Empty)
                {
                    lock (rec.Sync)
                    {
                        rec.ParticipantAccountIds.Add(participantAccountId);
                    }
                }
            }
        }

        private SpectatableMissionRecord ResolveSpectatableRecord(string peer, string coopGroupName)
        {
            lock (_spectateLock)
            {
                string sid = null;
                if (!IsNullOrWhiteSpace(coopGroupName))
                {
                    _spectateSessionByCoopGroup.TryGetValue(coopGroupName, out sid);
                }
                else if (!IsNullOrWhiteSpace(peer))
                {
                    _spectateSessionBySoloPeer.TryGetValue(peer, out sid);
                }

                if (IsNullOrWhiteSpace(sid))
                {
                    return null;
                }

                SpectatableMissionRecord rec;
                return _spectatableBySessionId.TryGetValue(sid, out rec) ? rec : null;
            }
        }

        private void RecordAndFanoutFollowPath(string peer, string coopGroupName, int agentId, int targetX, int targetY)
        {
            var rec = ResolveSpectatableRecord(peer, coopGroupName);
            if (rec == null)
            {
                return;
            }

            AppendAndFanoutCommand(rec, new RecordedMissionCommand
            {
                Kind = "follow_path",
                AgentId = agentId,
                TargetX = targetX,
                TargetY = targetY,
            });
        }

        private void RecordAndFanoutActivateSkill(
            string peer,
            string coopGroupName,
            int weaponIndex,
            int skillIndex,
            int skillId,
            int agentId,
            int targetX,
            int targetY,
            uint seed0,
            uint seed1,
            uint seed2,
            uint seed3)
        {
            var rec = ResolveSpectatableRecord(peer, coopGroupName);
            if (rec == null)
            {
                return;
            }

            AppendAndFanoutCommand(rec, new RecordedMissionCommand
            {
                Kind = "activate_skill",
                WeaponIndex = weaponIndex,
                SkillIndex = skillIndex,
                SkillId = skillId,
                AgentId = agentId,
                TargetX = targetX,
                TargetY = targetY,
                Seeds = new[] { seed0, seed1, seed2, seed3 },
            });
        }

        private void RecordAndFanoutLeaveMission(string peer, string coopGroupName, ulong participantId)
        {
            var rec = ResolveSpectatableRecord(peer, coopGroupName);
            if (rec == null)
            {
                return;
            }

            AppendAndFanoutCommand(rec, new RecordedMissionCommand
            {
                Kind = "leave_mission",
                ParticipantId = participantId,
            });
        }

        private void RecordAndFanoutGmEvent(string peer, string coopGroupName, string gmAction, Dictionary<string, object> gmPayload)
        {
            var rec = ResolveSpectatableRecord(peer, coopGroupName);
            if (rec == null)
            {
                return;
            }

            AppendAndFanoutCommand(rec, new RecordedMissionCommand
            {
                Kind = "gm_event",
                GmAction = gmAction,
                GmPayload = gmPayload,
            });
        }

        private void CloseSpectatableMission(string peer, string coopGroupName)
        {
            SpectatableMissionRecord rec = null;
            lock (_spectateLock)
            {
                string sid = null;
                if (!IsNullOrWhiteSpace(coopGroupName))
                {
                    if (_spectateSessionByCoopGroup.TryGetValue(coopGroupName, out sid))
                    {
                        _spectateSessionByCoopGroup.Remove(coopGroupName);
                    }
                }
                else if (!IsNullOrWhiteSpace(peer))
                {
                    if (_spectateSessionBySoloPeer.TryGetValue(peer, out sid))
                    {
                        _spectateSessionBySoloPeer.Remove(peer);
                    }
                }

                if (!IsNullOrWhiteSpace(sid) && _spectatableBySessionId.TryGetValue(sid, out rec))
                {
                    _spectatableBySessionId.Remove(sid);
                }
            }

            if (rec == null)
            {
                return;
            }

            SpectatorSubscriber[] subs;
            Dictionary<string, object> stopDto;
            lock (rec.Sync)
            {
                rec.Ended = true;
                var cmd = new RecordedMissionCommand
                {
                    Seq = ++rec.NextSeq,
                    Kind = "stop",
                };
                stopDto = cmd.ToDto(rec.SessionId);
                subs = rec.Spectators.ToArray();
                rec.Spectators.Clear();
            }

            for (var i = 0; i < subs.Length; i++)
            {
                var sub = subs[i];
                if (sub == null)
                {
                    continue;
                }
                lock (_spectateLock)
                {
                    _spectatingSessionBySpectatorPeer.Remove(sub.Peer);
                }
                SendExtendedEventToPeer(sub.Peer, ExtFieldSpectateEvent, stopDto, "sent Spectate stop event");
            }
        }

        private void AppendAndFanoutCommand(SpectatableMissionRecord rec, RecordedMissionCommand cmd)
        {
            if (rec == null || cmd == null)
            {
                return;
            }

            SpectatorSubscriber[] subs;
            Dictionary<string, object> dto;
            lock (rec.Sync)
            {
                if (rec.Ended)
                {
                    return;
                }
                cmd.Seq = ++rec.NextSeq;
                if (rec.CommandLog.Count < MaxRecordedMissionCommands)
                {
                    rec.CommandLog.Add(cmd);
                }
                else
                {
                    rec.LogTruncated = true;
                }
                subs = rec.Spectators.Count > 0 ? rec.Spectators.ToArray() : null;
                dto = subs != null ? cmd.ToDto(rec.SessionId) : null;
            }

            if (subs == null || dto == null)
            {
                return;
            }

            for (var i = 0; i < subs.Length; i++)
            {
                var sub = subs[i];
                if (sub == null)
                {
                    continue;
                }
                if (!SendExtendedEventToPeer(sub.Peer, ExtFieldSpectateEvent, dto, "sent Spectate live event"))
                {
                    RemoveSpectatorByPeer(sub.Peer);
                }
            }
        }

        private bool IsPeerSpectating(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return false;
            }
            lock (_spectateLock)
            {
                return _spectatingSessionBySpectatorPeer.ContainsKey(peer);
            }
        }

        private void RemoveSpectatorByPeer(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            string sessionId = null;
            SpectatableMissionRecord rec = null;
            lock (_spectateLock)
            {
                if (_spectatingSessionBySpectatorPeer.TryGetValue(peer, out sessionId))
                {
                    _spectatingSessionBySpectatorPeer.Remove(peer);
                    if (!IsNullOrWhiteSpace(sessionId))
                    {
                        _spectatableBySessionId.TryGetValue(sessionId, out rec);
                    }
                }
            }

            if (rec != null)
            {
                lock (rec.Sync)
                {
                    for (var i = rec.Spectators.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(rec.Spectators[i].Peer, peer, StringComparison.OrdinalIgnoreCase))
                        {
                            rec.Spectators.RemoveAt(i);
                        }
                    }
                }
            }
        }

        public Dictionary<string, object> GetSpectateTargets(Guid callerAccountId, bool includeNonFriendsForAdmin)
        {
            var friends = _commandService != null
                ? new HashSet<Guid>(_commandService.GetFriendAccountIds(callerAccountId))
                : new HashSet<Guid>();

            var items = new List<object>();
            SpectatableMissionRecord[] snapshot;
            lock (_spectateLock)
            {
                snapshot = new SpectatableMissionRecord[_spectatableBySessionId.Count];
                _spectatableBySessionId.Values.CopyTo(snapshot, 0);
            }

            for (var i = 0; i < snapshot.Length; i++)
            {
                var rec = snapshot[i];
                if (rec == null || rec.Ended)
                {
                    continue;
                }

                Guid[] participants;
                int cmdCount;
                int specCount;
                lock (rec.Sync)
                {
                    if (rec.Ended || rec.ParticipantAccountIds.Contains(callerAccountId))
                    {
                        continue;
                    }
                    participants = new Guid[rec.ParticipantAccountIds.Count];
                    rec.ParticipantAccountIds.CopyTo(participants);
                    cmdCount = rec.CommandLog.Count;
                    specCount = rec.Spectators.Count;
                }

                Guid matchedFriend = Guid.Empty;
                var allowedByPrivacy = true;
                for (var p = 0; p < participants.Length; p++)
                {
                    var pid = participants[p];
                    if (friends.Contains(pid))
                    {
                        matchedFriend = pid;
                    }
                    if (_commandService != null && !_commandService.IsAccountAllowedToBeSpectated(pid))
                    {
                        allowedByPrivacy = false;
                    }
                }

                var isFriendMatch = matchedFriend != Guid.Empty;
                if (!isFriendMatch && !includeNonFriendsForAdmin)
                {
                    continue;
                }

                var targetId = isFriendMatch ? matchedFriend : rec.HostAccountId;
                var targetName = _commandService != null ? _commandService.GetAccountDisplayName(targetId) : targetId.ToString("D");
                var targetIsLegacy = !ClientCapabilityRegistry.Shared.IsNewClient(targetId);

                items.Add(new Dictionary<string, object>
                {
                    { "sessionId", rec.SessionId },
                    { "targetAccountId", targetId.ToString("D") },
                    { "targetDisplayName", targetName },
                    { "isFriend", isFriendMatch },
                    { "targetIsLegacyClient", targetIsLegacy },
                    { "mapName", rec.MapName },
                    { "mode", rec.Mode },
                    { "participantCount", participants.Length },
                    { "commandCount", cmdCount },
                    { "spectatorCount", specCount },
                    { "spectatable", allowedByPrivacy && !IsNullOrWhiteSpace(rec.CompressedMatchConfiguration) },
                });
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "targets", items.ToArray() },
            };
        }

        public Dictionary<string, object> JoinSpectate(Guid callerAccountId, Guid targetAccountId, string sessionId)
        {
            var peerSession = TryGetActivePeerForAccount(callerAccountId);
            if (peerSession == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "NoActiveAPlayConnection" },
                    { "message", "Active game connection required before spectating." },
                };
            }

            SpectatableMissionRecord rec = null;
            lock (_spectateLock)
            {
                if (!IsNullOrWhiteSpace(sessionId))
                {
                    _spectatableBySessionId.TryGetValue(sessionId, out rec);
                }

                if (rec == null && targetAccountId != Guid.Empty)
                {
                    foreach (var kvp in _spectatableBySessionId)
                    {
                        var candidate = kvp.Value;
                        if (candidate == null || candidate.Ended)
                        {
                            continue;
                        }
                        lock (candidate.Sync)
                        {
                            if (candidate.ParticipantAccountIds.Contains(targetAccountId))
                            {
                                rec = candidate;
                                break;
                            }
                        }
                    }
                }
            }

            if (rec == null || rec.Ended)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "MissionNotFound" },
                    { "message", "Target player is not currently in a spectatable mission." },
                };
            }

            // Ensure caller is not already a participant in this mission
            bool alreadyInMission;
            bool privacyAllowed = true;
            lock (rec.Sync)
            {
                alreadyInMission = rec.ParticipantAccountIds.Contains(callerAccountId);
                if (_commandService != null)
                {
                    foreach (var pid in rec.ParticipantAccountIds)
                    {
                        if (!_commandService.IsAccountAllowedToBeSpectated(pid))
                        {
                            privacyAllowed = false;
                            break;
                        }
                    }
                }
            }

            if (alreadyInMission)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "AlreadyParticipant" },
                    { "message", "Cannot spectate a mission you are participating in." },
                };
            }

            if (!privacyAllowed)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "SpectateDisabled" },
                    { "message", "A player in this mission has disabled spectating." },
                };
            }

            // Check friendship strictly unless caller is admin (fixes sessionId-without-target bypass)
            var isAdmin = _commandService != null && _commandService.IsAccountAdminById(callerAccountId);
            if (!isAdmin)
            {
                if (_commandService == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "Unauthorized" }, { "message", "Unable to verify friendship." } };
                }

                var hasValidFriendTarget = false;
                lock (rec.Sync)
                {
                    if (targetAccountId != Guid.Empty)
                    {
                        hasValidFriendTarget = rec.ParticipantAccountIds.Contains(targetAccountId)
                            && _commandService.AreAccountsFriends(callerAccountId, targetAccountId);
                    }
                    else
                    {
                        foreach (var pid in rec.ParticipantAccountIds)
                        {
                            if (_commandService.AreAccountsFriends(callerAccountId, pid))
                            {
                                hasValidFriendTarget = true;
                                break;
                            }
                        }
                    }
                }

                if (!hasValidFriendTarget)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "NotFriends" },
                        { "message", "You can only spectate missions with a friend participating." },
                    };
                }
            }

            // Leave any prior spectated mission cleanly
            RemoveSpectatorByPeer(peerSession.Peer);
            EnsureExtendedEntityIntroduced(peerSession.Peer);

            // Snapshot command log [0..N] and register live subscription atomically under rec.Sync
            var logDtos = new List<object>();
            int currentSeq;
            string mapName;
            string mode;
            uint[] seeds;
            string matchCfg;
            ServerSimulationSession simRef;
            object simSyncRef;

            lock (rec.Sync)
            {
                if (rec.Ended)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "MissionEnded" },
                        { "message", "Mission has already ended." },
                    };
                }

                if (rec.LogTruncated)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "CommandLogTruncated" },
                        { "message", "Mission command history exceeded the catch-up limit and can no longer be late-joined." },
                    };
                }

                for (var i = 0; i < rec.CommandLog.Count; i++)
                {
                    logDtos.Add(rec.CommandLog[i].ToDto(rec.SessionId));
                }

                currentSeq = rec.NextSeq;
                mapName = rec.MapName;
                mode = rec.Mode;
                seeds = new[] { rec.Seed0, rec.Seed1, rec.Seed2, rec.Seed3 };
                matchCfg = rec.CompressedMatchConfiguration;
                simRef = rec.Simulation;
                simSyncRef = rec.SimulationSync;

                rec.Spectators.Add(new SpectatorSubscriber
                {
                    Peer = peerSession.Peer,
                    AccountId = callerAccountId,
                    SessionId = rec.SessionId,
                });
            }

            var checksum = new Dictionary<string, object>();
            if (simRef != null)
            {
                try
                {
                    if (simSyncRef != null)
                    {
                        lock (simSyncRef)
                        {
                            checksum = simRef.BuildLightStateChecksum();
                        }
                    }
                    else
                    {
                        checksum = simRef.BuildLightStateChecksum();
                    }
                }
                catch
                {
                }
            }

            lock (_spectateLock)
            {
                _spectatingSessionBySpectatorPeer[peerSession.Peer] = rec.SessionId;
            }

            var displayTarget = targetAccountId != Guid.Empty ? targetAccountId : rec.HostAccountId;
            var targetDisplayName = _commandService != null ? _commandService.GetAccountDisplayName(displayTarget) : string.Empty;

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "sessionId", rec.SessionId },
                { "mapName", mapName },
                { "mode", mode },
                { "targetAccountId", displayTarget.ToString("D") },
                { "targetDisplayName", targetDisplayName },
                { "seeds", seeds },
                { "compressedMatchConfiguration", matchCfg },
                { "currentSeq", currentSeq },
                { "commandLog", logDtos.ToArray() },
                { "stateChecksum", checksum },
                { "isAdversarial", string.Equals(mode, "adversarial", StringComparison.OrdinalIgnoreCase) },
            };
        }

        public Dictionary<string, object> LeaveSpectate(Guid callerAccountId, string sessionId)
        {
            var peerSession = TryGetActivePeerForAccount(callerAccountId);
            if (peerSession != null)
            {
                RemoveSpectatorByPeer(peerSession.Peer);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "message", "Stopped spectating." },
            };
        }
    }
}
