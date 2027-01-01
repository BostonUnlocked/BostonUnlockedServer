using System;
using System.Collections.Generic;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Levels;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub
    {
        private sealed class ExtendedLobbyMember
        {
            public Guid AccountId;
            public string DisplayName;
            public string Role; // "runner" | "adversary" | "gm"
            public bool Ready;
        }

        private sealed class ExtendedMatchLobby
        {
            public string LobbyId;
            public Guid HostAccountId;
            public string Mode; // "Adversarial" | "GameMaster" | "CustomCoop"
            public string MapName;
            public bool EncounterGated = true;
            public int TurnTimerSeconds = 90;
            public bool AdversaryFullVision;
            public bool GmBlankCanvas;
            public string State = "Open"; // "Open" | "Launching" | "InMission" | "Closed"
            public List<ExtendedLobbyMember> Members = new List<ExtendedLobbyMember>();
            public Dictionary<Guid, string> PendingInvites = new Dictionary<Guid, string>(); // accountId -> role
            public DateTime CreatedUtc = DateTime.UtcNow;
        }

        private sealed class LobbyBroadcastPacket
        {
            public Guid[] Recipients;
            public Dictionary<string, object> Payload;
            public string EventName;
        }

        private readonly object _extLobbyLock = new object();
        private readonly Dictionary<string, ExtendedMatchLobby> _extLobbiesById = new Dictionary<string, ExtendedMatchLobby>(StringComparer.OrdinalIgnoreCase);

        private void ResetExtendedLobbyAfterMission(string lobbyId)
        {
            if (IsNullOrWhiteSpace(lobbyId))
            {
                return;
            }

            LobbyBroadcastPacket pkt = null;
            lock (_extLobbyLock)
            {
                ExtendedMatchLobby lobby;
                if (_extLobbiesById.TryGetValue(lobbyId, out lobby) && lobby != null)
                {
                    if (lobby.Members.Count == 0)
                    {
                        lobby.State = "Closed";
                        _extLobbiesById.Remove(lobbyId);
                    }
                    else
                    {
                        lobby.State = "Open";
                        for (var i = 0; i < lobby.Members.Count; i++)
                        {
                            lobby.Members[i].Ready = lobby.Members[i].AccountId == lobby.HostAccountId;
                        }
                        pkt = BuildLobbyBroadcastPacketLocked(lobby, "mission_ended");
                    }
                }
            }

            DispatchLobbyBroadcastPacket(pkt);
        }

        private void HandleLobbyDisconnectForAccount(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return;
            }

            var packets = new List<LobbyBroadcastPacket>();
            lock (_extLobbyLock)
            {
                var removeIds = new List<string>();
                foreach (var kvp in _extLobbiesById)
                {
                    var lobby = kvp.Value;
                    if (lobby == null) continue;
                    var changed = lobby.PendingInvites.Remove(accountId);
                    for (var i = lobby.Members.Count - 1; i >= 0; i--)
                    {
                        if (lobby.Members[i].AccountId == accountId)
                        {
                            lobby.Members.RemoveAt(i);
                            changed = true;
                        }
                    }

                    if (lobby.Members.Count == 0)
                    {
                        lobby.State = "Closed";
                        removeIds.Add(kvp.Key);
                    }
                    else if (changed)
                    {
                        if (lobby.HostAccountId == accountId)
                        {
                            lobby.HostAccountId = lobby.Members[0].AccountId;
                        }
                        packets.Add(BuildLobbyBroadcastPacketLocked(lobby, "member_disconnected"));
                    }
                }

                for (var i = 0; i < removeIds.Count; i++)
                {
                    _extLobbiesById.Remove(removeIds[i]);
                }
            }

            for (var i = 0; i < packets.Count; i++)
            {
                DispatchLobbyBroadcastPacket(packets[i]);
            }
        }

        public Dictionary<string, object> GetMatchLobbies(Guid callerAccountId)
        {
            Dictionary<string, object> activeLobby = null;
            var invites = new List<object>();

            lock (_extLobbyLock)
            {
                foreach (var kvp in _extLobbiesById)
                {
                    var l = kvp.Value;
                    if (l == null || string.Equals(l.State, "Closed", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isMember = false;
                    for (var i = 0; i < l.Members.Count; i++)
                    {
                        if (l.Members[i].AccountId == callerAccountId)
                        {
                            isMember = true;
                            break;
                        }
                    }

                    if (isMember)
                    {
                        activeLobby = BuildLobbyDtoLocked(l);
                    }
                    else if (l.PendingInvites.ContainsKey(callerAccountId))
                    {
                        invites.Add(new Dictionary<string, object>
                        {
                            { "lobbyId", l.LobbyId },
                            { "mode", l.Mode },
                            { "mapName", l.MapName },
                            { "role", l.PendingInvites[callerAccountId] },
                            { "hostAccountId", l.HostAccountId.ToString("D") },
                            { "hostDisplayName", _commandService != null ? _commandService.GetAccountDisplayName(l.HostAccountId) : string.Empty },
                        });
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "activeLobby", activeLobby },
                { "pendingInvites", invites.ToArray() },
            };
        }

        public Dictionary<string, object> CreateMatchLobby(Guid hostAccountId, string mode, string mapName, bool importParty, IDictionary<string, object> rules)
        {
            var normalizedMode = NormalizeExtendedMode(mode);
            var requiredCaps = ResolveRequiredCapabilitiesForMode(normalizedMode, mapName);

            var initialMembers = new List<Guid>();
            initialMembers.Add(hostAccountId);
            if (importParty && _commandService != null)
            {
                var partyMembers = _commandService.GetPartyMemberAccountIds(hostAccountId);
                for (var i = 0; i < partyMembers.Length; i++)
                {
                    if (partyMembers[i] != Guid.Empty && !initialMembers.Contains(partyMembers[i]))
                    {
                        initialMembers.Add(partyMembers[i]);
                    }
                }
            }

            if (!CheckAllMembersHaveCapabilities(initialMembers.ToArray(), requiredCaps))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "LegacyClientInParty" },
                    { "message", "Cannot create extended lobby: one or more party members are using the legacy client or lack support for this mode." },
                };
            }

            if (_commandService == null || _commandService.RequireAdminForExtendedFeatures)
            {
                for (var i = 0; i < initialMembers.Count; i++)
                {
                    if (_commandService == null || !_commandService.IsAccountAdminById(initialMembers[i]))
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "AdminRequired" },
                            { "message", "Extended features are currently restricted to administrators; all party members must be admins." },
                        };
                    }
                }
            }

            // Remove all imported members from any prior lobby first (prevents multi-lobby leak)
            for (var i = 0; i < initialMembers.Count; i++)
            {
                LeaveMatchLobby(initialMembers[i], null);
            }

            var lobby = new ExtendedMatchLobby
            {
                LobbyId = "lobby_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                HostAccountId = hostAccountId,
                Mode = normalizedMode,
                MapName = !IsNullOrWhiteSpace(mapName) ? mapName.Trim() : "1_010_Prologue",
                EncounterGated = GetExtBool(rules, "encounterGated", true),
                TurnTimerSeconds = Math.Max(0, Math.Min(300, GetExtInt(rules, "turnTimerSeconds", 90))),
                AdversaryFullVision = GetExtBool(rules, "adversaryFullVision", false),
                GmBlankCanvas = GetExtBool(rules, "gmBlankCanvas", false),
                State = "Open",
            };

            for (var i = 0; i < initialMembers.Count; i++)
            {
                var mid = initialMembers[i];
                var role = "runner";
                if (i == 0 && string.Equals(normalizedMode, "GameMaster", StringComparison.OrdinalIgnoreCase))
                {
                    role = "gm";
                }
                lobby.Members.Add(new ExtendedLobbyMember
                {
                    AccountId = mid,
                    DisplayName = _commandService != null ? _commandService.GetAccountDisplayName(mid) : mid.ToString("D"),
                    Role = role,
                    Ready = mid == hostAccountId,
                });
            }

            Dictionary<string, object> dto;
            LobbyBroadcastPacket pkt;
            lock (_extLobbyLock)
            {
                _extLobbiesById[lobby.LobbyId] = lobby;
                dto = BuildLobbyDtoLocked(lobby);
                pkt = BuildLobbyBroadcastPacketLocked(lobby, "created");
            }

            DispatchLobbyBroadcastPacket(pkt);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "lobby", dto },
            };
        }

        public Dictionary<string, object> InviteToMatchLobby(Guid callerAccountId, string lobbyId, Guid targetAccountId, string role)
        {
            if (targetAccountId == Guid.Empty)
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "InvalidTarget" }, { "message", "Target account ID is required." } };
            }

            if (!ClientCapabilityRegistry.Shared.IsNewClient(targetAccountId))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "LegacyClientBlocked" }, { "message", "Cannot invite a legacy client to an extended 5-slot lobby." } };
            }

            if (_commandService == null || (_commandService.RequireAdminForExtendedFeatures && !_commandService.IsAccountAdminById(targetAccountId)))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "AdminRequired" }, { "message", "Extended features are currently restricted to administrators." } };
            }

            Dictionary<string, object> dto;
            LobbyBroadcastPacket pkt;
            string resolvedLobbyId;
            lock (_extLobbyLock)
            {
                var lobby = FindLobbyForMemberLocked(callerAccountId, lobbyId);
                if (lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotFound" }, { "message", "Lobby not found." } };
                }
                if (!string.Equals(lobby.State, "Open", StringComparison.OrdinalIgnoreCase))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotOpen" }, { "message", "Cannot invite while match is launching or in progress." } };
                }
                if (lobby.HostAccountId != callerAccountId)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NotHost" }, { "message", "Only the lobby host can invite players." } };
                }
                if (lobby.Members.Count >= 5)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyFull" }, { "message", "Lobby is full (5-slot 4v1 maximum)." } };
                }

                var desiredRole = NormalizeRole(role, lobby.Mode);
                lobby.PendingInvites[targetAccountId] = desiredRole;
                resolvedLobbyId = lobby.LobbyId;
                dto = BuildLobbyDtoLocked(lobby);
                pkt = BuildLobbyBroadcastPacketLocked(lobby, "invite_sent");
            }

            DispatchLobbyBroadcastPacket(pkt);
            SendExtendedEventToAccount(targetAccountId, ExtFieldMatchLobbyEvent, new Dictionary<string, object>
            {
                { "event", "invited" },
                { "lobbyId", resolvedLobbyId },
                { "lobby", dto },
            }, "sent ExtendedMatchLobby invite");

            return new Dictionary<string, object> { { "ok", true }, { "lobby", dto } };
        }

        public Dictionary<string, object> RespondToMatchLobby(Guid callerAccountId, string lobbyId, bool accept)
        {
            if (accept)
            {
                if (!ClientCapabilityRegistry.Shared.IsNewClient(callerAccountId))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LegacyClientBlocked" }, { "message", "Boston Recompiled client is required." } };
                }
                if (_commandService == null || (_commandService.RequireAdminForExtendedFeatures && !_commandService.IsAccountAdminById(callerAccountId)))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "AdminRequired" }, { "message", "Extended features are currently restricted to administrators." } };
                }
                // Leave any prior lobby before joining the new one
                LeaveMatchLobby(callerAccountId, null);
            }

            Dictionary<string, object> dto = null;
            LobbyBroadcastPacket pkt = null;
            lock (_extLobbyLock)
            {
                ExtendedMatchLobby lobby;
                if (IsNullOrWhiteSpace(lobbyId) || !_extLobbiesById.TryGetValue(lobbyId, out lobby) || lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotFound" }, { "message", "Lobby no longer exists." } };
                }

                string invitedRole;
                if (!lobby.PendingInvites.TryGetValue(callerAccountId, out invitedRole))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NoInvite" }, { "message", "No pending invite found." } };
                }

                lobby.PendingInvites.Remove(callerAccountId);
                if (!accept)
                {
                    pkt = BuildLobbyBroadcastPacketLocked(lobby, "invite_declined");
                }
                else
                {
                    if (!string.Equals(lobby.State, "Open", StringComparison.OrdinalIgnoreCase))
                    {
                        return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotOpen" }, { "message", "Lobby is already in a match." } };
                    }
                    if (lobby.Members.Count >= 5)
                    {
                        return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyFull" }, { "message", "Lobby is full." } };
                    }

                    var assignedRole = ChooseAvailableRoleLocked(lobby, invitedRole);
                    lobby.Members.Add(new ExtendedLobbyMember
                    {
                        AccountId = callerAccountId,
                        DisplayName = _commandService != null ? _commandService.GetAccountDisplayName(callerAccountId) : callerAccountId.ToString("D"),
                        Role = assignedRole,
                        Ready = false,
                    });
                    dto = BuildLobbyDtoLocked(lobby);
                    pkt = BuildLobbyBroadcastPacketLocked(lobby, "member_joined");
                }
            }

            DispatchLobbyBroadcastPacket(pkt);
            if (!accept)
            {
                return new Dictionary<string, object> { { "ok", true }, { "accepted", false } };
            }
            return new Dictionary<string, object> { { "ok", true }, { "accepted", true }, { "lobby", dto } };
        }

        public Dictionary<string, object> UpdateMatchLobby(Guid callerAccountId, string lobbyId, string mapName, IDictionary<string, object> rules, Guid assignAccountId, string assignRole)
        {
            Dictionary<string, object> dto;
            LobbyBroadcastPacket pkt;
            lock (_extLobbyLock)
            {
                var lobby = FindLobbyForMemberLocked(callerAccountId, lobbyId);
                if (lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotFound" }, { "message", "Lobby not found." } };
                }
                if (!string.Equals(lobby.State, "Open", StringComparison.OrdinalIgnoreCase))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotOpen" }, { "message", "Cannot update lobby while match is in progress." } };
                }
                if (lobby.HostAccountId != callerAccountId)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NotHost" }, { "message", "Only the lobby host can update settings." } };
                }

                if (!IsNullOrWhiteSpace(mapName))
                {
                    lobby.MapName = mapName.Trim();
                }

                if (rules != null)
                {
                    if (rules.ContainsKey("encounterGated")) lobby.EncounterGated = GetExtBool(rules, "encounterGated", true);
                    if (rules.ContainsKey("turnTimerSeconds")) lobby.TurnTimerSeconds = Math.Max(0, Math.Min(300, GetExtInt(rules, "turnTimerSeconds", 90)));
                    if (rules.ContainsKey("adversaryFullVision")) lobby.AdversaryFullVision = GetExtBool(rules, "adversaryFullVision", false);
                    if (rules.ContainsKey("gmBlankCanvas")) lobby.GmBlankCanvas = GetExtBool(rules, "gmBlankCanvas", false);
                    var nextMode = GetExtString(rules, "mode");
                    if (!IsNullOrWhiteSpace(nextMode))
                    {
                        lobby.Mode = NormalizeExtendedMode(nextMode);
                    }
                }

                if (assignAccountId != Guid.Empty && !IsNullOrWhiteSpace(assignRole))
                {
                    var normalizedRole = NormalizeRole(assignRole, lobby.Mode);
                    if (normalizedRole == "adversary" || normalizedRole == "gm")
                    {
                        for (var i = 0; i < lobby.Members.Count; i++)
                        {
                            if (lobby.Members[i].AccountId != assignAccountId && (lobby.Members[i].Role == "adversary" || lobby.Members[i].Role == "gm"))
                            {
                                lobby.Members[i].Role = "runner";
                            }
                        }
                    }

                    for (var i = 0; i < lobby.Members.Count; i++)
                    {
                        if (lobby.Members[i].AccountId == assignAccountId)
                        {
                            lobby.Members[i].Role = normalizedRole;
                            break;
                        }
                    }
                }

                dto = BuildLobbyDtoLocked(lobby);
                pkt = BuildLobbyBroadcastPacketLocked(lobby, "updated");
            }

            DispatchLobbyBroadcastPacket(pkt);
            return new Dictionary<string, object> { { "ok", true }, { "lobby", dto } };
        }

        public Dictionary<string, object> SetMatchLobbyReady(Guid callerAccountId, string lobbyId, bool ready)
        {
            Dictionary<string, object> dto;
            LobbyBroadcastPacket pkt;
            lock (_extLobbyLock)
            {
                var lobby = FindLobbyForMemberLocked(callerAccountId, lobbyId);
                if (lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotFound" }, { "message", "Lobby not found." } };
                }

                for (var i = 0; i < lobby.Members.Count; i++)
                {
                    if (lobby.Members[i].AccountId == callerAccountId)
                    {
                        lobby.Members[i].Ready = ready;
                        break;
                    }
                }

                dto = BuildLobbyDtoLocked(lobby);
                pkt = BuildLobbyBroadcastPacketLocked(lobby, "ready_changed");
            }

            DispatchLobbyBroadcastPacket(pkt);
            return new Dictionary<string, object> { { "ok", true }, { "lobby", dto } };
        }

        public Dictionary<string, object> LeaveMatchLobby(Guid callerAccountId, string lobbyId)
        {
            LobbyBroadcastPacket pkt = null;
            var closed = false;
            lock (_extLobbyLock)
            {
                var lobby = FindLobbyForMemberLocked(callerAccountId, lobbyId);
                if (lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", true }, { "message", "Not in a lobby." } };
                }

                for (var i = lobby.Members.Count - 1; i >= 0; i--)
                {
                    if (lobby.Members[i].AccountId == callerAccountId)
                    {
                        lobby.Members.RemoveAt(i);
                    }
                }

                if (lobby.Members.Count == 0)
                {
                    lobby.State = "Closed";
                    _extLobbiesById.Remove(lobby.LobbyId);
                    closed = true;
                }
                else
                {
                    if (lobby.HostAccountId == callerAccountId)
                    {
                        lobby.HostAccountId = lobby.Members[0].AccountId;
                    }
                    pkt = BuildLobbyBroadcastPacketLocked(lobby, "member_left");
                }
            }

            DispatchLobbyBroadcastPacket(pkt);
            return new Dictionary<string, object> { { "ok", true }, { "closed", closed } };
        }

        public Dictionary<string, object> LaunchMatchLobby(Guid callerAccountId, string lobbyId)
        {
            ExtendedMatchLobby lobby = null;
            ExtendedLobbyMember[] members;
            string mapName;
            string mode;
            bool encounterGated;
            bool adversaryFullVision;
            bool gmBlankCanvas;
            int turnTimerSeconds;
            string resolvedLobbyId;

            // Atomically validate state & transition Open -> Launching under _extLobbyLock
            lock (_extLobbyLock)
            {
                lobby = FindLobbyForMemberLocked(callerAccountId, lobbyId);
                if (lobby == null)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyNotFound" }, { "message", "Lobby not found." } };
                }
                if (lobby.HostAccountId != callerAccountId)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "NotHost" }, { "message", "Only the host can launch the match." } };
                }
                if (!string.Equals(lobby.State, "Open", StringComparison.OrdinalIgnoreCase))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "LobbyAlreadyLaunching" }, { "message", "Lobby is already launching or in a match." } };
                }

                lobby.State = "Launching";
                resolvedLobbyId = lobby.LobbyId;
                members = lobby.Members.ToArray();
                mapName = lobby.MapName;
                mode = lobby.Mode;
                encounterGated = lobby.EncounterGated;
                adversaryFullVision = lobby.AdversaryFullVision;
                gmBlankCanvas = lobby.GmBlankCanvas;
                turnTimerSeconds = lobby.TurnTimerSeconds;
            }

            var revertState = true;
            try
            {
                var memberIds = new Guid[members.Length];
                var runnerMembers = new List<ExtendedLobbyMember>();
                ExtendedLobbyMember adversaryOrGm = null;

                for (var i = 0; i < members.Length; i++)
                {
                    memberIds[i] = members[i].AccountId;
                    if (members[i].Role == "adversary" || members[i].Role == "gm")
                    {
                        adversaryOrGm = members[i];
                    }
                    else
                    {
                        runnerMembers.Add(members[i]);
                    }
                }

                // Authoritative re-validation of ALL capabilities + Admin gate across ALL members
                var reqCaps = ResolveRequiredCapabilitiesForMode(mode, mapName);
                if (!CheckAllMembersHaveCapabilities(memberIds, reqCaps))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "LegacyClientBlocked" },
                        { "message", "Launch blocked: all participants must use the Boston Recompiled client with required capabilities." },
                    };
                }

                if (_commandService == null || _commandService.RequireAdminForExtendedFeatures)
                {
                    for (var i = 0; i < memberIds.Length; i++)
                    {
                        if (_commandService == null || !_commandService.IsAccountAdminById(memberIds[i]))
                        {
                            return new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "code", "AdminRequired" },
                                { "message", "Launch blocked: extended features are currently restricted to administrators." },
                            };
                        }
                    }
                }

                if (CustomLevelRegistry.IsCustomMapName(mapName))
                {
                    var isHostAdmin = _commandService != null && _commandService.IsAccountAdminById(callerAccountId);
                    var customMeta = CustomLevelRegistry.Shared != null ? CustomLevelRegistry.Shared.GetMetadata(mapName) : null;
                    if (customMeta == null || !CustomLevelRegistry.CanCallerRead(customMeta, callerAccountId, isHostAdmin))
                    {
                        return new Dictionary<string, object> { { "ok", false }, { "code", "CustomLevelNotFound" }, { "message", "Selected custom level was not found or is not accessible." } };
                    }
                }

                var isAdversarial = string.Equals(mode, "Adversarial", StringComparison.OrdinalIgnoreCase);
                var isGm = string.Equals(mode, "GameMaster", StringComparison.OrdinalIgnoreCase);

                if ((isAdversarial || isGm) && adversaryOrGm == null)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "MissingAdversaryOrGm" },
                        { "message", isGm ? "Assign a player to the Game Master slot before launching." : "Assign a player to the Adversary slot before launching." },
                    };
                }

                if (runnerMembers.Count == 0 && !isGm)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "MissingRunners" }, { "message", "At least 1 Runner is required." } };
                }

                if (runnerMembers.Count > 4)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "TooManyRunners" }, { "message", "Maximum 4 Runners allowed." } };
                }

                // Ensure every participant has a live BostonRecompiled APlay connection
                var peerSessions = new Dictionary<Guid, ActiveAPlayPeerSession>();
                for (var i = 0; i < members.Length; i++)
                {
                    var ps = TryGetActivePeerForAccount(members[i].AccountId);
                    if (ps == null || ps.Stream == null || !ps.IsBostonRecompiledPeer)
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "ParticipantDisconnected" },
                            { "message", string.Format("Player '{0}' does not have an active Boston Recompiled game connection.", members[i].DisplayName) },
                        };
                    }
                    peerSessions[members[i].AccountId] = ps;
                }

                var isSoloGmTest = isGm && runnerMembers.Count == 0;
                var runnerList = !isSoloGmTest ? runnerMembers : new List<ExtendedLobbyMember> { adversaryOrGm };
                var runnerGuids = new Guid[runnerList.Count];
                var runnerCareers = new int[runnerList.Count];
                var runnerSlots = new CareerSlot[runnerList.Count];
                var runnerPlayerIds = new ulong[runnerList.Count];

                for (var i = 0; i < runnerList.Count; i++)
                {
                    var m = runnerList[i];
                    var ps = peerSessions[m.AccountId];
                    runnerGuids[i] = m.AccountId;
                    runnerCareers[i] = ps.CareerIndex;
                    runnerSlots[i] = _userStore != null ? _userStore.GetOrCreateCareer(m.AccountId.ToString("D"), ps.CareerIndex, false) : null;
                    runnerPlayerIds[i] = ps.GameClientEntityId != 0UL ? ps.GameClientEntityId : (ulong)(i + 1);
                }

                string compressedMatchConfig;
                ulong adversaryPlayerId = 0UL;
                if (isAdversarial || isGm)
                {
                    var advPs = peerSessions[adversaryOrGm.AccountId];
                    adversaryPlayerId = advPs.GameClientEntityId != 0UL ? advPs.GameClientEntityId : 9000UL;
                    // For solo GM test (0 runners), keep Team 0 owned by GM and assign distinct synthetic ID or same ID safely
                    if (isSoloGmTest)
                    {
                        runnerPlayerIds[0] = adversaryPlayerId;
                    }
                    compressedMatchConfig = _matchConfigurationGenerator.GetCompressedAdversarialMatchConfiguration(
                        mapName,
                        _options != null ? _options.StaticDataDir : null,
                        _options != null ? _options.StreamingAssetsDir : null,
                        runnerGuids,
                        runnerCareers,
                        runnerSlots,
                        runnerPlayerIds,
                        null,
                        adversaryOrGm.AccountId,
                        adversaryPlayerId);
                }
                else
                {
                    compressedMatchConfig = _matchConfigurationGenerator.GetCompressedCoopMatchConfiguration(
                        mapName,
                        runnerGuids,
                        runnerCareers,
                        runnerSlots,
                        runnerPlayerIds,
                        null);
                }

                if (IsNullOrWhiteSpace(compressedMatchConfig))
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "MatchConfigFailed" }, { "message", "Failed to build MatchConfiguration for extended lobby." } };
                }

                var coopGroupName = "ExtLobby_" + resolvedLobbyId + "_On_" + mapName;
                var seeds = AllocateMissionSeeds("extended-lobby", coopGroupName, mapName, coopGroupName);
                var missionLog = _logger != null
                    ? _logger.StartMissionLog(
                        mode.ToLowerInvariant(),
                        mapName,
                        peerSessions[callerAccountId].CharacterName,
                        _commandService != null ? _commandService.GetAccountDisplayName(callerAccountId) : string.Empty,
                        callerAccountId.ToString("D"),
                        peerSessions[callerAccountId].Peer,
                        coopGroupName,
                        new uint[] { seeds.Seed0, seeds.Seed1, seeds.Seed2, seeds.Seed3 })
                    : null;
                var missionInstanceId = missionLog != null && !IsNullOrWhiteSpace(missionLog.MissionInstanceId)
                    ? missionLog.MissionInstanceId
                    : ("ext_" + Guid.NewGuid().ToString("N").Substring(0, 12));

                ServerSimulationSession sim;
                try
                {
                    sim = ServerSimulationSession.Create(
                        _logger,
                        coopGroupName,
                        _options.StaticDataDir,
                        _options.StreamingAssetsDir,
                        mapName,
                        compressedMatchConfig,
                        seeds.Seed0,
                        seeds.Seed1,
                        seeds.Seed2,
                        seeds.Seed3,
                        "Extended",
                        0,
                        _options.EnableAiLogic,
                        missionInstanceId);
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "code", "SimulationCreateFailed" }, { "message", "Failed to initialize mission simulation: " + ex.Message } };
                }

                sim.IsAdversarialMode = isAdversarial || isGm;
                sim.IsGameMasterMode = isGm;
                sim.EncounterGatedAdversary = isAdversarial && encounterGated;
                sim.AdversaryPlayerId = adversaryPlayerId;

                var coopSession = new CoopMissionSessionState(coopGroupName)
                {
                    MapName = mapName,
                    MissionInstanceId = missionInstanceId,
                    Seed0 = seeds.Seed0,
                    Seed1 = seeds.Seed1,
                    Seed2 = seeds.Seed2,
                    Seed3 = seeds.Seed3,
                    CompressedMatchConfiguration = compressedMatchConfig,
                    Simulation = sim,
                    ExpectedParticipantCount = members.Length,
                    ExtendedMode = mode,
                    ExtendedLobbyId = resolvedLobbyId,
                    GmAccountId = isGm && adversaryOrGm != null ? adversaryOrGm.AccountId : Guid.Empty,
                    AdversaryAccountId = adversaryOrGm != null ? adversaryOrGm.AccountId : Guid.Empty,
                    SkipCampaignRewards = true,
                };

                lock (_coopMissionLock)
                {
                    _coopMissionSessions[coopGroupName] = coopSession;
                }

                // Register every participant cleanly via RegisterCoopMissionParticipant + clear any active spectating
                for (var i = 0; i < members.Length; i++)
                {
                    var ps = peerSessions[members[i].AccountId];
                    RemoveSpectatorByPeer(ps.Peer);
                    RegisterCoopMissionParticipant(coopGroupName, ps.Peer, ps.Stream, ps.IdentityHash, ps.AccountId, ps.CareerIndex, ps.GameClientEntityId);
                    RegisterOrUpdateSpectatableCoopMission(
                        coopGroupName,
                        missionInstanceId,
                        isGm ? "gm" : (isAdversarial ? "adversarial" : "custom"),
                        mapName,
                        seeds.Seed0,
                        seeds.Seed1,
                        seeds.Seed2,
                        seeds.Seed3,
                        compressedMatchConfig,
                        sim,
                        coopSession.SyncRoot,
                        ps.AccountId);
                }

                var modeMeta = new Dictionary<string, object>
                {
                    { "event", "match_launching" },
                    { "lobbyId", resolvedLobbyId },
                    { "coopGroupName", coopGroupName },
                    { "mode", mode },
                    { "mapName", mapName },
                    { "encounterGated", encounterGated },
                    { "turnTimerSeconds", turnTimerSeconds },
                    { "adversaryFullVision", adversaryFullVision },
                    { "gmBlankCanvas", gmBlankCanvas },
                    { "isSoloGmTest", isSoloGmTest },
                    { "adversaryAccountId", adversaryOrGm != null ? adversaryOrGm.AccountId.ToString("D") : string.Empty },
                    { "gmAccountId", (isGm && adversaryOrGm != null) ? adversaryOrGm.AccountId.ToString("D") : string.Empty },
                    { "isCustomLevel", CustomLevelRegistry.IsCustomMapName(mapName) },
                };

                for (var i = 0; i < members.Length; i++)
                {
                    var ps = peerSessions[members[i].AccountId];
                    SetPendingMissionAttachment(ps.Peer, coopGroupName, mapName, sim, coopSession.SyncRoot);
                    SendExtendedEventToPeer(ps.Peer, ExtFieldMatchLobbyEvent, modeMeta, "sent ExtendedMatchLobby launch metadata");

                    var msgBase = ReserveMetaGameplayMsgNos(16);
                    var introSent = ps.HasMissionEntitiesIntroduced;
                    EnsureMissionEntitiesIntroduced(
                        ps.Stream,
                        ps.Peer,
                        msgBase,
                        5UL,
                        6UL,
                        7UL,
                        7,
                        9,
                        10,
                        ref introSent);
                    ps.HasMissionEntitiesIntroduced = introSent;

                    SendMissionStartAccepted(
                        ps.Stream,
                        ps.Peer,
                        msgBase + 8UL,
                        seeds.Seed0,
                        seeds.Seed1,
                        seeds.Seed2,
                        seeds.Seed3,
                        compressedMatchConfig,
                        5UL,
                        6UL,
                        7UL,
                        "sent StartMissionAccepted for extended 4v1 lobby (" + mode + ")");
                }

                Dictionary<string, object> launchedDto;
                lock (_extLobbyLock)
                {
                    lobby.State = "InMission";
                    launchedDto = BuildLobbyDtoLocked(lobby);
                }
                revertState = false;

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "coopGroupName", coopGroupName },
                    { "missionInstanceId", missionInstanceId },
                    { "lobby", launchedDto },
                };
            }
            finally
            {
                if (revertState && lobby != null)
                {
                    lock (_extLobbyLock)
                    {
                        if (string.Equals(lobby.State, "Launching", StringComparison.OrdinalIgnoreCase))
                        {
                            lobby.State = "Open";
                        }
                    }
                }
            }
        }

        private ExtendedMatchLobby FindLobbyForMemberLocked(Guid accountId, string lobbyId)
        {
            if (!IsNullOrWhiteSpace(lobbyId))
            {
                ExtendedMatchLobby byId;
                if (_extLobbiesById.TryGetValue(lobbyId, out byId) && byId != null)
                {
                    for (var i = 0; i < byId.Members.Count; i++)
                    {
                        if (byId.Members[i].AccountId == accountId)
                        {
                            return byId;
                        }
                    }
                }
                return null;
            }

            foreach (var kvp in _extLobbiesById)
            {
                var l = kvp.Value;
                if (l == null || string.Equals(l.State, "Closed", StringComparison.OrdinalIgnoreCase)) continue;
                for (var i = 0; i < l.Members.Count; i++)
                {
                    if (l.Members[i].AccountId == accountId)
                    {
                        return l;
                    }
                }
            }
            return null;
        }

        private static LobbyBroadcastPacket BuildLobbyBroadcastPacketLocked(ExtendedMatchLobby lobby, string eventName)
        {
            if (lobby == null)
            {
                return null;
            }

            var recipients = new Guid[lobby.Members.Count];
            for (var i = 0; i < lobby.Members.Count; i++)
            {
                recipients[i] = lobby.Members[i].AccountId;
            }

            return new LobbyBroadcastPacket
            {
                Recipients = recipients,
                EventName = eventName,
                Payload = new Dictionary<string, object>
                {
                    { "event", eventName },
                    { "lobbyId", lobby.LobbyId },
                    { "lobby", BuildLobbyDtoLocked(lobby) },
                },
            };
        }

        private void DispatchLobbyBroadcastPacket(LobbyBroadcastPacket pkt)
        {
            if (pkt == null || pkt.Recipients == null || pkt.Payload == null)
            {
                return;
            }

            for (var i = 0; i < pkt.Recipients.Length; i++)
            {
                SendExtendedEventToAccount(pkt.Recipients[i], ExtFieldMatchLobbyEvent, pkt.Payload, "sent ExtendedMatchLobby update (" + pkt.EventName + ")");
            }
        }

        private static Dictionary<string, object> BuildLobbyDtoLocked(ExtendedMatchLobby l)
        {
            var membersOut = new List<object>(l.Members.Count);
            for (var i = 0; i < l.Members.Count; i++)
            {
                var m = l.Members[i];
                membersOut.Add(new Dictionary<string, object>
                {
                    { "accountId", m.AccountId.ToString("D") },
                    { "displayName", m.DisplayName ?? string.Empty },
                    { "role", m.Role ?? "runner" },
                    { "ready", m.Ready },
                    { "isHost", m.AccountId == l.HostAccountId },
                });
            }

            var invitesOut = new List<object>(l.PendingInvites.Count);
            foreach (var kvp in l.PendingInvites)
            {
                invitesOut.Add(new Dictionary<string, object>
                {
                    { "accountId", kvp.Key.ToString("D") },
                    { "role", kvp.Value },
                });
            }

            return new Dictionary<string, object>
            {
                { "lobbyId", l.LobbyId },
                { "hostAccountId", l.HostAccountId.ToString("D") },
                { "mode", l.Mode },
                { "mapName", l.MapName },
                { "state", l.State },
                { "maxSlots", 5 },
                {
                    "rules",
                    new Dictionary<string, object>
                    {
                        { "encounterGated", l.EncounterGated },
                        { "turnTimerSeconds", l.TurnTimerSeconds },
                        { "adversaryFullVision", l.AdversaryFullVision },
                        { "gmBlankCanvas", l.GmBlankCanvas },
                    }
                },
                { "members", membersOut.ToArray() },
                { "pendingInvites", invitesOut.ToArray() },
            };
        }

        private static string ChooseAvailableRoleLocked(ExtendedMatchLobby lobby, string requestedRole)
        {
            var role = NormalizeRole(requestedRole, lobby.Mode);
            var hasSpecial = false;
            var runnerCount = 0;
            for (var i = 0; i < lobby.Members.Count; i++)
            {
                if (lobby.Members[i].Role == "adversary" || lobby.Members[i].Role == "gm") hasSpecial = true;
                else runnerCount++;
            }

            if ((role == "adversary" || role == "gm") && !hasSpecial)
            {
                return role;
            }
            if (runnerCount < 4)
            {
                return "runner";
            }
            return string.Equals(lobby.Mode, "GameMaster", StringComparison.OrdinalIgnoreCase) ? "gm" : "adversary";
        }

        private static string NormalizeExtendedMode(string mode)
        {
            if (string.Equals(mode, "GameMaster", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "GM", StringComparison.OrdinalIgnoreCase))
            {
                return "GameMaster";
            }
            if (string.Equals(mode, "CustomCoop", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                return "CustomCoop";
            }
            return "Adversarial";
        }

        private static string NormalizeRole(string role, string mode)
        {
            var low = (role ?? string.Empty).Trim().ToLowerInvariant();
            if (low == "gm" || low == "gamemaster")
            {
                return "gm";
            }
            if (low == "adversary" || low == "enemy")
            {
                return string.Equals(mode, "GameMaster", StringComparison.OrdinalIgnoreCase) ? "gm" : "adversary";
            }
            return "runner";
        }

        private static string[] ResolveRequiredCapabilitiesForMode(string mode, string mapName)
        {
            var caps = new List<string>();
            if (string.Equals(mode, "GameMaster", StringComparison.OrdinalIgnoreCase))
            {
                caps.Add(ExtendedFeatureNames.GameMaster);
            }
            else if (string.Equals(mode, "Adversarial", StringComparison.OrdinalIgnoreCase))
            {
                caps.Add(ExtendedFeatureNames.Adversarial);
            }
            if (CustomLevelRegistry.IsCustomMapName(mapName) || string.Equals(mode, "CustomCoop", StringComparison.OrdinalIgnoreCase))
            {
                if (!caps.Contains(ExtendedFeatureNames.CustomLevels))
                {
                    caps.Add(ExtendedFeatureNames.CustomLevels);
                }
            }
            return caps.ToArray();
        }

        private static bool CheckAllMembersHaveCapabilities(Guid[] memberIds, string[] requiredCaps)
        {
            if (requiredCaps == null || requiredCaps.Length == 0)
            {
                return ClientCapabilityRegistry.Shared.EvaluateParty(memberIds, null).Allowed;
            }
            for (var i = 0; i < requiredCaps.Length; i++)
            {
                if (!ClientCapabilityRegistry.Shared.EvaluateParty(memberIds, requiredCaps[i]).Allowed)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
