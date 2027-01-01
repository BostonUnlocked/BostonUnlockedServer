using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Sockets;
using System.Threading;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub
    {
        private sealed class CoopMissionSessionState
        {
            public CoopMissionSessionState(string coopGroupName)
            {
                CoopGroupName = coopGroupName;
                SyncRoot = new object();
                CreatedUtc = DateTime.UtcNow;
                LootAppliedToParticipants = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                ReadyPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                SelectionReportedIdentities = new HashSet<Guid>();
                ExpectedSelectionIdentities = new HashSet<Guid>();
                SelectionUpdatedEvent = new ManualResetEvent(false);
            }

            public readonly string CoopGroupName;
            public readonly object SyncRoot;
            public readonly DateTime CreatedUtc;

            public string MapName;
            public string MissionInstanceId;
            public uint Seed0;
            public uint Seed1;
            public uint Seed2;
            public uint Seed3;
            public string CompressedMatchConfiguration;
            public ServerSimulationSession Simulation;
            public Dictionary<string, bool> LootAppliedToParticipants;
            public HashSet<string> ReadyPeers;
            public HashSet<Guid> SelectionReportedIdentities;
            public HashSet<Guid> ExpectedSelectionIdentities;
            public ManualResetEvent SelectionUpdatedEvent;
            public int SelectionUpdateVersion;
            public int ExpectedParticipantCount;
            public bool StartMissionForClientsSent;
            public string ExtendedMode;
            public string ExtendedLobbyId;
            public Guid GmAccountId;
            public Guid AdversaryAccountId;
            public bool SkipCampaignRewards;
        }

        private readonly object _coopMissionLock = new object();
        private readonly Dictionary<string, List<CoopMissionParticipant>> _coopMissionParticipants = new Dictionary<string, List<CoopMissionParticipant>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CoopMissionSessionState> _coopMissionSessions = new Dictionary<string, CoopMissionSessionState>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<Guid, List<ParsedHenchmanSelection>>> _coopMissionHenchSelections = new Dictionary<string, Dictionary<Guid, List<ParsedHenchmanSelection>>>(StringComparer.OrdinalIgnoreCase);

        private static Guid[] NormalizeCoopMissionMemberGuids(string memberListRaw, Guid activeIdentityGuid)
        {
            var memberGuids = ParseGuidsFromLooseText(memberListRaw, 8);
            if (memberGuids == null || memberGuids.Length == 0)
            {
                memberGuids = new[] { activeIdentityGuid };
            }

            if (!ContainsGuid(memberGuids, activeIdentityGuid))
            {
                var extended = new Guid[memberGuids.Length + 1];
                Array.Copy(memberGuids, 0, extended, 0, memberGuids.Length);
                extended[extended.Length - 1] = activeIdentityGuid;
                memberGuids = extended;
            }

            const int maxHumans = 4;
            if (memberGuids.Length > maxHumans)
            {
                var truncated = new Guid[maxHumans];
                Array.Copy(memberGuids, 0, truncated, 0, maxHumans);
                memberGuids = truncated;
            }

            return memberGuids;
        }

        private static int GetCoopMissionSelectionUpdateVersion(CoopMissionSessionState coopSession)
        {
            if (coopSession == null)
            {
                return 0;
            }

            lock (coopSession.SyncRoot)
            {
                return coopSession.SelectionUpdateVersion;
            }
        }

        private static Guid[] SnapshotExpectedCoopMissionSelectionIdentities(CoopMissionSessionState coopSession, Guid[] fallbackIdentityGuids)
        {
            if (coopSession == null)
            {
                return fallbackIdentityGuids;
            }

            lock (coopSession.SyncRoot)
            {
                if (coopSession.ExpectedSelectionIdentities == null || coopSession.ExpectedSelectionIdentities.Count == 0)
                {
                    return fallbackIdentityGuids;
                }

                var snapshot = new Guid[coopSession.ExpectedSelectionIdentities.Count];
                coopSession.ExpectedSelectionIdentities.CopyTo(snapshot);
                return snapshot;
            }
        }

        private void SignalCoopMissionSelectionUpdate(CoopMissionSessionState coopSession)
        {
            if (coopSession == null)
            {
                return;
            }

            lock (coopSession.SyncRoot)
            {
                coopSession.SelectionUpdateVersion++;
                if (coopSession.SelectionUpdatedEvent != null)
                {
                    coopSession.SelectionUpdatedEvent.Set();
                }
            }
        }

        private void UpdateCoopMissionExpectedSelectionIdentities(CoopMissionSessionState coopSession, Guid[] identityGuids)
        {
            if (coopSession == null)
            {
                return;
            }

            lock (coopSession.SyncRoot)
            {
                if (coopSession.ExpectedSelectionIdentities == null)
                {
                    coopSession.ExpectedSelectionIdentities = new HashSet<Guid>();
                }
                else
                {
                    coopSession.ExpectedSelectionIdentities.Clear();
                }

                if (identityGuids != null)
                {
                    for (var i = 0; i < identityGuids.Length; i++)
                    {
                        coopSession.ExpectedSelectionIdentities.Add(identityGuids[i]);
                    }
                }

                coopSession.SelectionUpdateVersion++;
                if (coopSession.SelectionUpdatedEvent != null)
                {
                    coopSession.SelectionUpdatedEvent.Set();
                }
            }
        }

        private static List<ParsedHenchmanSelection> ParseCoopMissionSelections(bool hasPrepareMatchPayload, string prepareMatchSelectedHenchmen, out string selectedHenchmanParseSource)
        {
            selectedHenchmanParseSource = "none";
            if (!hasPrepareMatchPayload || IsNullOrWhiteSpace(prepareMatchSelectedHenchmen))
            {
                return null;
            }

            var coopParsedSelections = TryExtractCoopPayloadHenchmanSelections(prepareMatchSelectedHenchmen);
            if (coopParsedSelections != null && coopParsedSelections.Count > 0)
            {
                selectedHenchmanParseSource = "preparematch-selected";
                return coopParsedSelections;
            }

            selectedHenchmanParseSource = "preparematch-empty";
            return coopParsedSelections ?? new List<ParsedHenchmanSelection>();
        }

        private static string ResolveCoopMissionMapName(bool hasPrepareMatchPayload, string prepareMatchMapName, List<string> payloadStrings, string coopGroupName)
        {
            string mapName = null;
            if (hasPrepareMatchPayload && !IsNullOrWhiteSpace(prepareMatchMapName))
            {
                mapName = prepareMatchMapName;
            }
            else if (payloadStrings != null && payloadStrings.Count >= 3 && !IsNullOrWhiteSpace(payloadStrings[2]))
            {
                mapName = payloadStrings[2];
            }
            else
            {
                var onIdx = !IsNullOrWhiteSpace(coopGroupName)
                    ? coopGroupName.IndexOf("_On_", StringComparison.OrdinalIgnoreCase)
                    : -1;
                if (onIdx >= 0)
                {
                    mapName = coopGroupName.Substring(onIdx + 4);
                    if (!IsNullOrWhiteSpace(mapName) && mapName.EndsWith("S", StringComparison.Ordinal))
                    {
                        mapName = mapName.Substring(0, mapName.Length - 1);
                    }
                }
            }

            return !IsNullOrWhiteSpace(mapName) ? mapName : "1_010_Prologue";
        }

        private void UpdateCoopMissionHenchSelections(string coopGroupName, Guid activeIdentityGuid, List<ParsedHenchmanSelection> coopParsedSelections)
        {
            lock (_coopMissionLock)
            {
                Dictionary<Guid, List<ParsedHenchmanSelection>> byIdentity;
                if (!_coopMissionHenchSelections.TryGetValue(coopGroupName, out byIdentity) || byIdentity == null)
                {
                    byIdentity = new Dictionary<Guid, List<ParsedHenchmanSelection>>();
                    _coopMissionHenchSelections[coopGroupName] = byIdentity;
                }

                if (coopParsedSelections != null)
                {
                    byIdentity[activeIdentityGuid] = new List<ParsedHenchmanSelection>(coopParsedSelections);
                }
                else
                {
                    byIdentity.Remove(activeIdentityGuid);
                }

                CoopMissionSessionState session;
                if (_coopMissionSessions.TryGetValue(coopGroupName, out session) && session != null)
                {
                    lock (session.SyncRoot)
                    {
                        if (session.SelectionReportedIdentities == null)
                        {
                            session.SelectionReportedIdentities = new HashSet<Guid>();
                        }

                        if (coopParsedSelections != null)
                        {
                            session.SelectionReportedIdentities.Add(activeIdentityGuid);
                        }
                        else
                        {
                            session.SelectionReportedIdentities.Remove(activeIdentityGuid);
                        }
                    }

                    SignalCoopMissionSelectionUpdate(session);
                }
            }
        }

        private static int CountMissingCoopMissionSelections(Dictionary<Guid, List<ParsedHenchmanSelection>> coopSelectionsByIdentity, Guid[] identityGuids)
        {
            if (identityGuids == null || identityGuids.Length == 0)
            {
                return 0;
            }

            var missingCount = 0;
            for (var i = 0; i < identityGuids.Length; i++)
            {
                List<ParsedHenchmanSelection> parsed;
                if (coopSelectionsByIdentity == null
                    || !coopSelectionsByIdentity.TryGetValue(identityGuids[i], out parsed)
                    || parsed == null)
                {
                    missingCount++;
                }
            }

            return missingCount;
        }

        private void ApplyCoopHostContext(string protocol, string peer, string connectionHash, string coopGroupName, Guid activeIdentityGuid)
        {
            Guid hostAccountId;
            if (CoopGroupHostRegistry.TryGetLeader(coopGroupName, out hostAccountId) && hostAccountId != Guid.Empty)
            {
                _logger.UpdateConnectionHostAccountId(protocol, peer, connectionHash, hostAccountId);
                return;
            }

            if (activeIdentityGuid != Guid.Empty)
            {
                _logger.UpdateConnectionHostAccountId(protocol, peer, connectionHash, activeIdentityGuid);
            }
        }

        private string ResolveCoopHostAccountIdText(string coopGroupName, Guid activeIdentityGuid)
        {
            Guid hostAccountId;
            if (CoopGroupHostRegistry.TryGetLeader(coopGroupName, out hostAccountId) && hostAccountId != Guid.Empty)
            {
                return hostAccountId.ToString("D");
            }

            return activeIdentityGuid != Guid.Empty ? activeIdentityGuid.ToString("D") : null;
        }

        private Dictionary<Guid, List<ParsedHenchmanSelection>> SnapshotCoopMissionHenchSelections(string coopGroupName)
        {
            lock (_coopMissionLock)
            {
                Dictionary<Guid, List<ParsedHenchmanSelection>> tmp;
                if (!_coopMissionHenchSelections.TryGetValue(coopGroupName, out tmp) || tmp == null)
                {
                    return null;
                }

                var snapshot = new Dictionary<Guid, List<ParsedHenchmanSelection>>();
                foreach (var kv in tmp)
                {
                    snapshot[kv.Key] = kv.Value != null
                        ? new List<ParsedHenchmanSelection>(kv.Value)
                        : null;
                }

                return snapshot;
            }
        }

        private Dictionary<Guid, List<ParsedHenchmanSelection>> WaitForCoopMissionHenchSelections(CoopMissionSessionState coopSession, string coopGroupName, Guid[] identityGuids, ManualResetEvent stopEvent)
        {
            var coopSelectionsByIdentity = SnapshotCoopMissionHenchSelections(coopGroupName);
            var expectedIdentityGuids = SnapshotExpectedCoopMissionSelectionIdentities(coopSession, identityGuids);
            var observedUpdateVersion = GetCoopMissionSelectionUpdateVersion(coopSession);
            while (CountMissingCoopMissionSelections(coopSelectionsByIdentity, expectedIdentityGuids) > 0)
            {
                if (coopSession == null || coopSession.SelectionUpdatedEvent == null)
                {
                    break;
                }

                if (stopEvent.WaitOne(0))
                {
                    break;
                }

                var shouldWait = true;
                lock (coopSession.SyncRoot)
                {
                    if (coopSession.SelectionUpdateVersion != observedUpdateVersion)
                    {
                        observedUpdateVersion = coopSession.SelectionUpdateVersion;
                        shouldWait = false;
                    }
                    else
                    {
                        coopSession.SelectionUpdatedEvent.Reset();
                    }
                }

                if (shouldWait)
                {
                    var waitIndex = WaitHandle.WaitAny(new WaitHandle[] { stopEvent, coopSession.SelectionUpdatedEvent }, Timeout.Infinite);
                    if (waitIndex == 0)
                    {
                        break;
                    }

                    observedUpdateVersion = GetCoopMissionSelectionUpdateVersion(coopSession);
                }

                coopSelectionsByIdentity = SnapshotCoopMissionHenchSelections(coopGroupName);
                expectedIdentityGuids = SnapshotExpectedCoopMissionSelectionIdentities(coopSession, identityGuids);
            }

            return coopSelectionsByIdentity;
        }

        private string BuildCoopCompressedMatchConfiguration(
            CoopMissionSessionState coopSession,
            string mapName,
            string coopGroupName,
            string memberListRaw,
            Guid activeIdentityGuid,
            string activeIdentityHash,
            int activeCareerIndex,
            string activeCharacterName,
            ulong gameClientEntityId,
            ManualResetEvent stopEvent)
        {
            var compressedMatchConfiguration = _matchConfigurationGenerator.GetCompressedMatchConfiguration(mapName, activeIdentityGuid, activeCareerIndex, activeCharacterName, gameClientEntityId);
            if (_userStore == null)
            {
                return compressedMatchConfiguration;
            }

            try
            {
                var memberGuids = NormalizeCoopMissionMemberGuids(memberListRaw, activeIdentityGuid);

                if (memberGuids.Length >= 2)
                {
                    Array.Sort(memberGuids, GuidStringOrdinalComparer.Instance);

                    Guid leaderAccountId;
                    if (CoopGroupHostRegistry.TryGetLeader(coopGroupName, out leaderAccountId))
                    {
                        memberGuids = OrderGuidsWithLeaderFirst(memberGuids, leaderAccountId);
                    }

                    var identityGuids = memberGuids;
                    UpdateCoopMissionExpectedSelectionIdentities(coopSession, identityGuids);
                    var careerIndices = new int[identityGuids.Length];
                    var slots = new CareerSlot[identityGuids.Length];
                    var playerIds = new ulong[identityGuids.Length];
                    var selectedHenchmenPerPlayer = new PlayerCharacterSnapshot[identityGuids.Length][];

                    var coopSelectionsByIdentity = WaitForCoopMissionHenchSelections(coopSession, coopGroupName, identityGuids, stopEvent);

                    for (var i = 0; i < identityGuids.Length; i++)
                    {
                        var guid = identityGuids[i];
                        var hash = guid.ToString();
                        var idx = guid == activeIdentityGuid ? activeCareerIndex : _userStore.GetLastCareerIndex(hash);
                        if (idx < 0)
                        {
                            idx = 0;
                        }

                        careerIndices[i] = idx;
                        slots[i] = _userStore.GetOrCreateCareer(hash, idx, false);

                        ulong mappedEntityId;
                        if (!TryGetGameClientEntityIdForIdentity(guid, out mappedEntityId) || mappedEntityId == 0UL)
                        {
                            mappedEntityId = ComputeFnv1a64(guid.ToByteArray());
                            if (mappedEntityId == 0UL)
                            {
                                mappedEntityId = (ulong)(i + 1);
                            }
                        }
                        playerIds[i] = mappedEntityId;

                        List<ParsedHenchmanSelection> parsedSelections;
                        if (coopSelectionsByIdentity != null
                            && coopSelectionsByIdentity.TryGetValue(guid, out parsedSelections)
                            && parsedSelections != null
                            && parsedSelections.Count > 0)
                        {
                            int requestedCreationIndex;
                            var snapshots = GetSnapshotsForSelectionCollection(parsedSelections, out requestedCreationIndex);
                            if (snapshots != null && snapshots.Count > 0)
                            {
                                var ownerKarma = slots[i] != null ? slots[i].Karma : 0;
                                var ownerSpentKarma = slots[i] != null ? slots[i].SpentKarma : 0;
                                var ownerNuyen = slots[i] != null ? slots[i].Nuyen : 0;

                                var resolved = new List<PlayerCharacterSnapshot>();
                                var invalidSelection = false;
                                for (var si = 0; si < parsedSelections.Count; si++)
                                {
                                    var selection = parsedSelections[si];
                                    if (selection.HenchmanId < 0 || selection.HenchmanId >= snapshots.Count)
                                    {
                                        invalidSelection = true;
                                        _logger.Log(new
                                        {
                                            ts = RequestLogger.UtcNowIso(),
                                            type = "coop-henchman-selection-invalid-index",
                                            coopGroupName = coopGroupName,
                                            mapName = mapName,
                                            identityGuid = guid,
                                            requestedCreationIndex = requestedCreationIndex,
                                            henchmanId = selection.HenchmanId,
                                            availableCount = snapshots.Count,
                                            selectionOrdinal = si,
                                        });
                                        break;
                                    }

                                    var src = snapshots[selection.HenchmanId];
                                    if (src == null)
                                    {
                                        invalidSelection = true;
                                        _logger.Log(new
                                        {
                                            ts = RequestLogger.UtcNowIso(),
                                            type = "coop-henchman-selection-null-snapshot",
                                            coopGroupName = coopGroupName,
                                            mapName = mapName,
                                            identityGuid = guid,
                                            requestedCreationIndex = requestedCreationIndex,
                                            henchmanId = selection.HenchmanId,
                                            selectionOrdinal = si,
                                        });
                                        break;
                                    }

                                    var clone = CloneHenchSnapshotForMission(src, guid, si, ownerKarma, ownerSpentKarma, ownerNuyen);
                                    if (clone == null)
                                    {
                                        invalidSelection = true;
                                        _logger.Log(new
                                        {
                                            ts = RequestLogger.UtcNowIso(),
                                            type = "coop-henchman-selection-clone-failed",
                                            coopGroupName = coopGroupName,
                                            mapName = mapName,
                                            identityGuid = guid,
                                            requestedCreationIndex = requestedCreationIndex,
                                            henchmanId = selection.HenchmanId,
                                            selectionOrdinal = si,
                                        });
                                        break;
                                    }

                                    resolved.Add(clone);
                                }

                                if (!invalidSelection && resolved.Count > 0)
                                {
                                    selectedHenchmenPerPlayer[i] = resolved.ToArray();
                                }
                            }
                            else
                            {
                                _logger.Log(new
                                {
                                    ts = RequestLogger.UtcNowIso(),
                                    type = "coop-henchman-selection-collection-miss",
                                    coopGroupName = coopGroupName,
                                    mapName = mapName,
                                    identityGuid = guid,
                                    requestedCreationIndex = requestedCreationIndex,
                                    currentCreationIndex = _cachedHenchmanCollectionCreationIndex,
                                    selectionCount = parsedSelections.Count,
                                });
                            }
                        }
                    }

                    return _matchConfigurationGenerator.GetCompressedCoopMatchConfiguration(mapName, identityGuids, careerIndices, slots, playerIds, selectedHenchmenPerPlayer);
                }

                var activeSlot = !IsNullOrWhiteSpace(activeIdentityHash) ? _userStore.GetOrCreateCareer(activeIdentityHash, activeCareerIndex, false) : null;
                if (activeSlot != null)
                {
                    return _matchConfigurationGenerator.GetCompressedMatchConfiguration(mapName, activeIdentityGuid, activeCareerIndex, activeSlot, null, gameClientEntityId);
                }
            }
            catch
            {
            }

            return compressedMatchConfiguration;
        }

        private bool TryGetOrCreateCoopMissionSession(string coopGroupName, string peer, string connectionHash, string activeIdentityHash, Guid activeIdentityGuid, int activeCareerIndex, string activeCharacterName, string mapName, HashSet<string> completedStoryMissions, out CoopMissionSessionState coopSession, out string rejectionReason)
        {
            coopSession = null;
            rejectionReason = "leader-check-not-needed";
            lock (_coopMissionLock)
            {
                if (!_coopMissionSessions.TryGetValue(coopGroupName, out coopSession) || coopSession == null)
                {
                    string authorityIdentityHash;
                    int authorityCareerIndex;
                    bool useRequesterFallbackCompletedMissions;
                    string completionGateDecision;
                    var shouldApplyCompletionGate = TryResolveCoopMissionCompletionAuthority(
                        coopGroupName,
                        activeIdentityHash,
                        activeIdentityGuid,
                        activeCareerIndex,
                        out authorityIdentityHash,
                        out authorityCareerIndex,
                        out useRequesterFallbackCompletedMissions,
                        out completionGateDecision);

                    if (shouldApplyCompletionGate
                        && !IsCheatAuthorized(activeIdentityGuid)
                        && IsMissionCompletedForCareer(
                            authorityIdentityHash,
                            authorityCareerIndex,
                            mapName,
                            useRequesterFallbackCompletedMissions ? completedStoryMissions : null))
                    {
                        rejectionReason = completionGateDecision;
                        return false;
                    }

                    coopSession = new CoopMissionSessionState(coopGroupName);
                    _coopMissionSessions[coopGroupName] = coopSession;
                }
            }

            if (coopSession != null)
            {
                string ensuredMissionInstanceId = null;
                lock (coopSession.SyncRoot)
                {
                    if (IsNullOrWhiteSpace(coopSession.MissionInstanceId))
                    {
                        Guid hostAccountId;
                        string hostCharacterName;
                        string hostDisplayName;
                        ResolveHostNamesForMissionLog(
                            coopGroupName,
                            activeIdentityGuid,
                            activeIdentityHash,
                            activeCareerIndex,
                            activeCharacterName,
                            out hostAccountId,
                            out hostCharacterName,
                            out hostDisplayName);

                        var hostAccountIdText = hostAccountId != Guid.Empty ? hostAccountId.ToString("D") : null;
                        var missionLogSession = _logger.StartMissionLog(
                            "coop",
                            mapName,
                            hostCharacterName,
                            hostDisplayName,
                            hostAccountIdText,
                            peer,
                            coopGroupName,
                            null);
                        if (missionLogSession != null)
                        {
                            coopSession.MissionInstanceId = missionLogSession.MissionInstanceId;
                        }
                    }

                    ensuredMissionInstanceId = coopSession.MissionInstanceId;
                }

                if (!IsNullOrWhiteSpace(ensuredMissionInstanceId))
                {
                    _logger.AttachPeerToMissionLog(ensuredMissionInstanceId, peer, connectionHash);
                }
            }

            return coopSession != null;
        }

        private bool TryResolveCoopMissionCompletionAuthority(
            string coopGroupName,
            string activeIdentityHash,
            Guid activeIdentityGuid,
            int activeCareerIndex,
            out string authorityIdentityHash,
            out int authorityCareerIndex,
            out bool useRequesterFallbackCompletedMissions,
            out string decision)
        {
            authorityIdentityHash = activeIdentityHash;
            authorityCareerIndex = activeCareerIndex;
            useRequesterFallbackCompletedMissions = true;
            decision = "requester-no-leader";

            Guid leaderAccountId;
            if (!CoopGroupHostRegistry.TryGetLeader(coopGroupName, out leaderAccountId) || leaderAccountId == Guid.Empty)
            {
                return !IsNullOrWhiteSpace(authorityIdentityHash);
            }

            if (leaderAccountId == activeIdentityGuid)
            {
                decision = "leader-requester";
                return !IsNullOrWhiteSpace(authorityIdentityHash);
            }

            HubPresenceRegistry.Participant leaderPresence;
            if (_hubPresenceRegistry != null
                && _hubPresenceRegistry.TryGetParticipantForAccount(leaderAccountId, out leaderPresence)
                && leaderPresence != null
                && !IsNullOrWhiteSpace(leaderPresence.IdentityHash))
            {
                authorityIdentityHash = leaderPresence.IdentityHash;
                authorityCareerIndex = leaderPresence.CareerIndex;
                useRequesterFallbackCompletedMissions = false;
                decision = "leader-hub-presence";
                return true;
            }

            var participants = GetCoopMissionParticipantsSnapshot(coopGroupName);
            for (var i = 0; i < participants.Length; i++)
            {
                var participant = participants[i];
                if (participant == null || participant.IdentityGuid != leaderAccountId || IsNullOrWhiteSpace(participant.IdentityHash))
                {
                    continue;
                }

                authorityIdentityHash = participant.IdentityHash;
                authorityCareerIndex = participant.CareerIndex;
                useRequesterFallbackCompletedMissions = false;
                decision = "leader-coop-participant";
                return true;
            }

            authorityIdentityHash = activeIdentityHash;
            authorityCareerIndex = activeCareerIndex;
            useRequesterFallbackCompletedMissions = true;
            decision = "leader-unresolved-nonhost-allowed";
            return false;
        }

        private static int CountExpectedCoopParticipants(string memberListRaw, Guid activeIdentityGuid)
        {
            var memberGuids = NormalizeCoopMissionMemberGuids(memberListRaw, activeIdentityGuid);
            return memberGuids.Length > 0 ? memberGuids.Length : 1;
        }

        private void UpdateCoopMissionExpectedParticipantCount(CoopMissionSessionState coopSession, int expectedParticipantCount)
        {
            if (coopSession == null || expectedParticipantCount <= 0)
            {
                return;
            }

            lock (coopSession.SyncRoot)
            {
                if (expectedParticipantCount > coopSession.ExpectedParticipantCount)
                {
                    coopSession.ExpectedParticipantCount = expectedParticipantCount;
                }
            }
        }

        private ServerSimulationSession AcquireCoopMissionSimulation(
            CoopMissionSessionState coopSession,
            string peer,
            string coopGroupName,
            string mapName,
            string activeIdentityHash,
            int activeCareerIndex,
            ref uint seed0,
            ref uint seed1,
            ref uint seed2,
            ref uint seed3,
            ref string compressedMatchConfiguration)
        {
            ServerSimulationSession simulationSession;
            ServerSimulationSession createdSimulation = null;
            string createdMissionInstanceId = null;
            string createdStoryLine = "Main Campaign";
            int createdChapter = 0;
            string createdMatchConfig = null;
            uint createdSeed0 = 0u;
            uint createdSeed1 = 0u;
            uint createdSeed2 = 0u;
            uint createdSeed3 = 0u;

            lock (coopSession.SyncRoot)
            {
                if (coopSession.Simulation != null
                    && !IsNullOrWhiteSpace(coopSession.CompressedMatchConfiguration)
                    && string.Equals(coopSession.MapName, mapName, StringComparison.OrdinalIgnoreCase))
                {
                    simulationSession = coopSession.Simulation;
                    seed0 = coopSession.Seed0;
                    seed1 = coopSession.Seed1;
                    seed2 = coopSession.Seed2;
                    seed3 = coopSession.Seed3;
                    compressedMatchConfiguration = coopSession.CompressedMatchConfiguration;

                    LogMissionSeedEvent(
                        "reused",
                        "coop",
                        peer,
                        mapName,
                        coopGroupName,
                        new MissionSeedSet(seed0, seed1, seed2, seed3));

                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim",
                        peer = peer,
                        missionInstanceId = coopSession.MissionInstanceId,
                        status = "coop-reuse",
                        mapName = mapName,
                        coopGroupName = coopGroupName,
                    });

                    return simulationSession;
                }

                try
                {
                    var storyLineForLoot = "Main Campaign";
                    var chapterForLoot = 0;
                    if (_userStore != null)
                    {
                        try
                        {
                            var slotForLoot = !IsNullOrWhiteSpace(activeIdentityHash) ? _userStore.GetOrCreateCareer(activeIdentityHash, activeCareerIndex, false) : null;
                            if (slotForLoot != null)
                            {
                                chapterForLoot = slotForLoot.MainCampaignCurrentChapter;
                            }
                        }
                        catch
                        {
                        }
                    }

                    coopSession.MapName = mapName;
                    coopSession.Seed0 = seed0;
                    coopSession.Seed1 = seed1;
                    coopSession.Seed2 = seed2;
                    coopSession.Seed3 = seed3;
                    coopSession.CompressedMatchConfiguration = compressedMatchConfiguration;

                    LogMissionSeedEvent(
                        "bound",
                        "coop",
                        peer,
                        mapName,
                        coopGroupName,
                        new MissionSeedSet(seed0, seed1, seed2, seed3));
                    if (coopSession.LootAppliedToParticipants == null)
                    {
                        coopSession.LootAppliedToParticipants = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        coopSession.LootAppliedToParticipants.Clear();
                    }
                    if (coopSession.ReadyPeers != null)
                    {
                        coopSession.ReadyPeers.Clear();
                    }
                    if (coopSession.SelectionReportedIdentities != null)
                    {
                        coopSession.SelectionReportedIdentities.Clear();
                    }
                    if (coopSession.ExpectedSelectionIdentities != null)
                    {
                        coopSession.ExpectedSelectionIdentities.Clear();
                    }
                    coopSession.StartMissionForClientsSent = false;

                    coopSession.Simulation = ServerSimulationSession.Create(
                        _logger,
                        peer,
                        _options.StaticDataDir,
                        _options.StreamingAssetsDir,
                        mapName,
                        compressedMatchConfiguration,
                        seed0,
                        seed1,
                        seed2,
                        seed3,
                        storyLineForLoot,
                        chapterForLoot,
                        _options != null && _options.EnableAiLogic,
                        coopSession.MissionInstanceId);
                    simulationSession = coopSession.Simulation;
                    createdSimulation = simulationSession;
                    createdMissionInstanceId = coopSession.MissionInstanceId;
                    createdStoryLine = storyLineForLoot;
                    createdChapter = chapterForLoot;
                    createdMatchConfig = compressedMatchConfiguration;
                    createdSeed0 = seed0;
                    createdSeed1 = seed1;
                    Guid activeAccountGuid;
                    if (Guid.TryParse(activeIdentityHash, out activeAccountGuid))
                    {
                        RegisterOrUpdateSpectatableCoopMission(
                            coopGroupName,
                            coopSession.MissionInstanceId,
                            !IsNullOrWhiteSpace(coopSession.ExtendedMode) ? coopSession.ExtendedMode.ToLowerInvariant() : "coop",
                            mapName,
                            seed0,
                            seed1,
                            seed2,
                            seed3,
                            compressedMatchConfiguration,
                            simulationSession,
                            coopSession.SyncRoot,
                            activeAccountGuid);
                    }
                    createdSeed2 = seed2;
                    createdSeed3 = seed3;

                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim",
                        peer = peer,
                        missionInstanceId = coopSession.MissionInstanceId,
                        status = "coop-created",
                        mapName = mapName,
                        coopGroupName = coopGroupName,
                    });
                }
                catch (Exception ex)
                {
                    coopSession.Simulation = null;
                    createdSimulation = null;
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "sim",
                        peer = peer,
                        missionInstanceId = coopSession.MissionInstanceId,
                        status = "failed",
                        mapName = mapName,
                        coopGroupName = coopGroupName,
                        message = ex.Message,
                    });
                }
            }

            if (createdSimulation != null)
            {
                var coopParticipantsForReplay = GetCoopMissionParticipantsSnapshot(coopGroupName);
                var replayParticipantEntries = new List<object>();
                if (coopParticipantsForReplay != null)
                {
                    for (var i = 0; i < coopParticipantsForReplay.Length; i++)
                    {
                        var participant = coopParticipantsForReplay[i];
                        if (participant == null)
                        {
                            continue;
                        }

                        string charName = null;
                        string displayName = null;
                        if (_userStore != null && !IsNullOrWhiteSpace(participant.IdentityHash))
                        {
                            try
                            {
                                var pSlot = _userStore.GetOrCreateCareer(participant.IdentityHash, participant.CareerIndex, false);
                                if (pSlot != null)
                                {
                                    charName = pSlot.CharacterName;
                                }
                                displayName = _userStore.GetDisplayName(participant.IdentityHash);
                            }
                            catch
                            {
                            }
                        }

                        replayParticipantEntries.Add(new
                        {
                            peer = participant.Peer,
                            accountId = participant.IdentityGuid != Guid.Empty ? participant.IdentityGuid.ToString("D") : null,
                            careerIndex = participant.CareerIndex,
                            characterName = charName,
                            displayName = displayName,
                            gameClientEntityId = participant.GameClientEntityId,
                        });
                    }
                }

                LogMissionReplayConfig(
                    createdMissionInstanceId,
                    "coop",
                    mapName,
                    coopGroupName,
                    createdSeed0,
                    createdSeed1,
                    createdSeed2,
                    createdSeed3,
                    createdMatchConfig,
                    createdStoryLine,
                    createdChapter,
                    createdSimulation,
                    replayParticipantEntries.ToArray());
                if (_debugMissionRegistry != null && !IsNullOrWhiteSpace(coopGroupName))
                {
                    Guid hostOrCreatorGuid = Guid.Empty;
                    if (!IsNullOrWhiteSpace(activeIdentityHash))
                    {
                        Guid.TryParse(activeIdentityHash, out hostOrCreatorGuid);
                    }

                    _debugMissionRegistry.RegisterMission(
                        coopGroupName,
                        "coop",
                        peer,
                        coopGroupName,
                        hostOrCreatorGuid,
                        activeCareerIndex,
                        mapName,
                        createdSeed0,
                        createdSeed1,
                        createdSeed2,
                        createdSeed3,
                        createdSimulation,
                        coopSession.SyncRoot);

                    var participants = GetCoopMissionParticipantsSnapshot(coopGroupName);
                    if (participants != null && participants.Length > 0)
                    {
                        var participantGuids = new List<Guid>(participants.Length);
                        for (var i = 0; i < participants.Length; i++)
                        {
                            if (participants[i] != null && participants[i].IdentityGuid != Guid.Empty)
                            {
                                participantGuids.Add(participants[i].IdentityGuid);
                            }
                        }
                        _debugMissionRegistry.SetParticipantAccounts(coopGroupName, participantGuids);
                    }
                }

                return createdSimulation;
            }

            return null;
        }

        private void RegisterCoopMissionParticipant(string coopGroupName, string peer, NetworkStream stream, string identityHash, Guid identityGuid, int careerIndex)
        {
            RegisterCoopMissionParticipant(coopGroupName, peer, stream, identityHash, identityGuid, careerIndex, 0UL);
        }

        private void RegisterCoopMissionParticipant(string coopGroupName, string peer, NetworkStream stream, string identityHash, Guid identityGuid, int careerIndex, ulong gameClientEntityId)
        {
            if (IsNullOrWhiteSpace(coopGroupName) || stream == null)
            {
                return;
            }

            lock (_coopMissionLock)
            {
                List<CoopMissionParticipant> list;
                if (!_coopMissionParticipants.TryGetValue(coopGroupName, out list) || list == null)
                {
                    list = new List<CoopMissionParticipant>();
                    _coopMissionParticipants[coopGroupName] = list;
                }

                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] == null || string.Equals(list[i].Peer, peer, StringComparison.OrdinalIgnoreCase))
                    {
                        CoopMissionSessionState session;
                        if (_coopMissionSessions.TryGetValue(coopGroupName, out session) && session != null && session.ReadyPeers != null)
                        {
                            lock (session.SyncRoot)
                            {
                                session.ReadyPeers.Remove(peer);
                            }
                        }
                        list.RemoveAt(i);
                        if (session != null)
                        {
                            lock (session.SyncRoot)
                            {
                                if (!session.StartMissionForClientsSent && session.ExpectedParticipantCount > list.Count)
                                {
                                    session.ExpectedParticipantCount = list.Count;
                                }
                            }
                        }
                    }
                }

                list.Add(new CoopMissionParticipant(peer, stream, identityHash, identityGuid, careerIndex, gameClientEntityId));

                CoopMissionSessionState sessionToSignal;
                if (_coopMissionSessions.TryGetValue(coopGroupName, out sessionToSignal) && sessionToSignal != null && sessionToSignal.SelectionUpdatedEvent != null)
                {
                    sessionToSignal.SelectionUpdatedEvent.Set();
                }
            }

            MissionRuntimeRegistry.MarkCoopMissionParticipantJoined(coopGroupName, peer, identityGuid);
            if (_debugMissionRegistry != null && identityGuid != Guid.Empty)
            {
                _debugMissionRegistry.AddParticipantAccount(coopGroupName, identityGuid);
            }
        }

        private CoopMissionParticipant[] GetCoopMissionParticipantsSnapshot(string coopGroupName)
        {
            if (IsNullOrWhiteSpace(coopGroupName))
            {
                return new CoopMissionParticipant[0];
            }

            lock (_coopMissionLock)
            {
                List<CoopMissionParticipant> list;
                if (!_coopMissionParticipants.TryGetValue(coopGroupName, out list) || list == null || list.Count == 0)
                {
                    return new CoopMissionParticipant[0];
                }

                return list.ToArray();
            }
        }

        private void UnregisterCoopMissionParticipant(string coopGroupName, string peer)
        {
            string unusedMissionId;
            string unusedDeferredId;
            object unusedDeferredSummary;
            UnregisterCoopMissionParticipant(coopGroupName, peer, true, false, out unusedMissionId, out unusedDeferredId, out unusedDeferredSummary);
        }

        private void UnregisterCoopMissionParticipant(string coopGroupName, string peer, bool notifyPeersOfLeaveMission)
        {
            string unusedMissionId;
            string unusedDeferredId;
            object unusedDeferredSummary;
            UnregisterCoopMissionParticipant(coopGroupName, peer, notifyPeersOfLeaveMission, false, out unusedMissionId, out unusedDeferredId, out unusedDeferredSummary);
        }

        private void UnregisterCoopMissionParticipant(
            string coopGroupName,
            string peer,
            bool notifyPeersOfLeaveMission,
            bool deferMissionLogClose,
            out string activeMissionInstanceId,
            out string deferredCloseMissionInstanceId,
            out object deferredCloseEndSummary)
        {
            activeMissionInstanceId = null;
            deferredCloseMissionInstanceId = null;
            deferredCloseEndSummary = null;

            if (IsNullOrWhiteSpace(coopGroupName) || IsNullOrWhiteSpace(peer))
            {
                return;
            }

            MissionRuntimeRegistry.MarkCoopMissionParticipantLeft(coopGroupName, peer);

            ulong departingPlayerIdForLeaveNotify = 0UL;
            List<Guid> departingIdentityGuids = null;

            IList<ServerSimulationSession.AiTurnAction> postDisconnectAiActions = null;
            ServerSimulationSession simForPostDisconnectAi = null;

            lock (_coopMissionLock)
            {
                List<CoopMissionParticipant> list;
                if (!_coopMissionParticipants.TryGetValue(coopGroupName, out list) || list == null)
                {
                    return;
                }

                CoopMissionSessionState session;
                if (_coopMissionSessions.TryGetValue(coopGroupName, out session) && session != null)
                {
                    activeMissionInstanceId = session.MissionInstanceId;
                    if (session.ReadyPeers != null)
                    {
                        lock (session.SyncRoot)
                        {
                            session.ReadyPeers.Remove(peer);
                        }
                    }
                }

                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] == null || string.Equals(list[i].Peer, peer, StringComparison.OrdinalIgnoreCase))
                    {
                        var departingIdentityGuid = list[i] != null ? list[i].IdentityGuid : Guid.Empty;
                        if (departingIdentityGuid != Guid.Empty)
                        {
                            if (departingIdentityGuids == null)
                            {
                                departingIdentityGuids = new List<Guid>();
                            }
                            departingIdentityGuids.Add(departingIdentityGuid);
                        }

                        if (session != null && session.Simulation != null && departingIdentityGuid != Guid.Empty)
                        {
                            try
                            {
                                var departingPlayerId = list[i] != null ? list[i].GameClientEntityId : 0UL;
                                if (departingPlayerId == 0UL)
                                {
                                    TryGetGameClientEntityIdForIdentity(departingIdentityGuid, out departingPlayerId);
                                }

                                if (departingPlayerId != 0UL)
                                {
                                    if (notifyPeersOfLeaveMission)
                                    {
                                        departingPlayerIdForLeaveNotify = departingPlayerId;
                                    }

                                    ulong reassignedToPlayerId;
                                    int reassignedAgentCount;
                                    bool reassigned;

                                    lock (session.SyncRoot)
                                    {
                                        reassigned = session.Simulation.TryReassignDisconnectedPlayerControl(
                                            departingPlayerId,
                                            out reassignedToPlayerId,
                                            out reassignedAgentCount);
                                        if (reassigned && session.Simulation.IsCurrentTeamAiControlled())
                                        {
                                            postDisconnectAiActions = session.Simulation.SkipAiTurnsIfNeeded();
                                            simForPostDisconnectAi = session.Simulation;
                                        }
                                    }

                                    _logger.Log(new
                                    {
                                        ts = RequestLogger.UtcNowIso(),
                                        type = "coop-disconnect-control-reassign",
                                        coopGroupName = coopGroupName,
                                        peer = peer,
                                        leavingPlayerId = departingPlayerId,
                                        reassigned = reassigned,
                                        reassignedToPlayerId = reassignedToPlayerId,
                                        reassignedAgentCount = reassignedAgentCount,
                                    });
                                }
                                else
                                {
                                    _logger.Log(new
                                    {
                                        ts = RequestLogger.UtcNowIso(),
                                        type = "coop-disconnect-control-reassign",
                                        coopGroupName = coopGroupName,
                                        peer = peer,
                                        status = "missing-player-id",
                                        departingIdentityGuid = departingIdentityGuid,
                                    });
                                }
                            }
                            catch
                            {
                            }
                        }

                        Dictionary<Guid, List<ParsedHenchmanSelection>> byIdentity;
                        if (_coopMissionHenchSelections.TryGetValue(coopGroupName, out byIdentity) && byIdentity != null && departingIdentityGuid != Guid.Empty)
                        {
                            byIdentity.Remove(departingIdentityGuid);
                        }

                        if (session != null)
                        {
                            lock (session.SyncRoot)
                            {
                                if (session.SelectionReportedIdentities != null && departingIdentityGuid != Guid.Empty)
                                {
                                    session.SelectionReportedIdentities.Remove(departingIdentityGuid);
                                }
                                if (session.ExpectedSelectionIdentities != null && departingIdentityGuid != Guid.Empty)
                                {
                                    session.ExpectedSelectionIdentities.Remove(departingIdentityGuid);
                                }
                            }
                        }

                        list.RemoveAt(i);
                        if (session != null)
                        {
                            lock (session.SyncRoot)
                            {
                                if (!session.StartMissionForClientsSent && session.ExpectedParticipantCount > list.Count)
                                {
                                    session.ExpectedParticipantCount = list.Count;
                                }
                            }
                        }
                    }
                }

                if (session != null)
                {
                    SignalCoopMissionSelectionUpdate(session);
                }
            }

            if (_debugMissionRegistry != null && departingIdentityGuids != null)
            {
                for (var i = 0; i < departingIdentityGuids.Count; i++)
                {
                    _debugMissionRegistry.RemoveParticipantAccount(coopGroupName, departingIdentityGuids[i]);
                }
            }

            if (notifyPeersOfLeaveMission && departingPlayerIdForLeaveNotify != 0UL)
            {
                TryBroadcastCoopParticipantLeaveMission(coopGroupName, peer, departingPlayerIdForLeaveNotify);
                RecordAndFanoutLeaveMission(null, coopGroupName, departingPlayerIdForLeaveNotify);
            }

            if (postDisconnectAiActions != null && postDisconnectAiActions.Count > 0)
            {
                var aiMsgBase = ReserveMetaGameplayMsgNos(postDisconnectAiActions.Count + 4);
                TryBroadcastAiTurnActions(null, peer, coopGroupName, 5UL, aiMsgBase, postDisconnectAiActions, simForPostDisconnectAi);
            }

            if (!deferMissionLogClose && !IsNullOrWhiteSpace(activeMissionInstanceId))
            {
                _logger.DetachPeerFromMissionLog(activeMissionInstanceId, peer);
            }

            TryStopEmptyCoopMissionGroup(coopGroupName, "participant-empty", deferMissionLogClose, out deferredCloseMissionInstanceId, out deferredCloseEndSummary);
        }

        private void TryBroadcastCoopParticipantLeaveMission(string coopGroupName, string departingPeer, ulong participantId)
        {
            if (IsNullOrWhiteSpace(coopGroupName) || IsNullOrWhiteSpace(departingPeer) || participantId == 0UL)
            {
                return;
            }

            try
            {
                const ulong gameworldEntityId = 5UL;
                var msgNo = ReserveMetaGameplayMsgNos(1);
                var leavePayload = BitConverter.GetBytes(participantId);
                var leaveCore = BuildCoreDirectSystem(1, BuildApSharedFieldEvent(5, gameworldEntityId, 3, leavePayload), msgNo);

                BroadcastToCoopMissionPeers(
                    coopGroupName,
                    departingPeer,
                    PrefixLength(leaveCore),
                    "sent GameworldCommunicationObject LeaveMission (disconnect coop bcast, participantId=" + participantId + ")");
            }
            catch
            {
            }
        }

        private bool TryMarkCoopMissionReadyAndCheckAllReady(string coopGroupName, string peer, out CoopMissionSessionState session, out int readyCount, out int expectedCount, out int participantCount)
        {
            session = null;
            readyCount = 0;
            expectedCount = 0;
            participantCount = 0;

            if (IsNullOrWhiteSpace(coopGroupName) || IsNullOrWhiteSpace(peer))
            {
                return false;
            }

            lock (_coopMissionLock)
            {
                if (!_coopMissionSessions.TryGetValue(coopGroupName, out session) || session == null)
                {
                    return false;
                }

                List<CoopMissionParticipant> list;
                if (_coopMissionParticipants.TryGetValue(coopGroupName, out list) && list != null)
                {
                    participantCount = list.Count;
                }

                lock (session.SyncRoot)
                {
                    if (session.ReadyPeers == null)
                    {
                        session.ReadyPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    session.ReadyPeers.Add(peer);
                    readyCount = session.ReadyPeers.Count;
                    expectedCount = session.ExpectedParticipantCount > 0 ? session.ExpectedParticipantCount : participantCount;

                    if (session.StartMissionForClientsSent)
                    {
                        return false;
                    }

                    if (expectedCount > 0 && participantCount >= expectedCount && readyCount >= expectedCount)
                    {
                        session.StartMissionForClientsSent = true;
                        return true;
                    }
                }
            }

            return false;
        }

        private void TryStopEmptyCoopMissionGroup(string coopGroupName, string reason)
        {
            string unusedMissionId;
            object unusedSummary;
            TryStopEmptyCoopMissionGroup(coopGroupName, reason, false, out unusedMissionId, out unusedSummary);
        }

        private void TryStopEmptyCoopMissionGroup(
            string coopGroupName,
            string reason,
            bool deferMissionLogClose,
            out string closedMissionInstanceId,
            out object closedEndSummary)
        {
            closedMissionInstanceId = null;
            closedEndSummary = null;

            if (IsNullOrWhiteSpace(coopGroupName))
            {
                return;
            }

            CoopMissionSessionState session = null;
            lock (_coopMissionLock)
            {
                List<CoopMissionParticipant> list;
                if (_coopMissionParticipants.TryGetValue(coopGroupName, out list) && list != null && list.Count > 0)
                {
                    return;
                }

                _coopMissionParticipants.Remove(coopGroupName);
                _coopMissionHenchSelections.Remove(coopGroupName);

                if (_coopMissionSessions.TryGetValue(coopGroupName, out session) && session != null)
                {
                    _coopMissionSessions.Remove(coopGroupName);
                }
            }

            if (session == null)
            {
                if (_debugMissionRegistry != null)
                {
                    _debugMissionRegistry.UnregisterMission(coopGroupName);
                }
                MissionRuntimeRegistry.MarkCoopMissionEnded(coopGroupName);
                return;
            }

            string missionInstanceId = null;
            object endSummary = null;

            try
            {
                lock (session.SyncRoot)
                {
                    missionInstanceId = session.MissionInstanceId;
                    if (session.Simulation != null)
                    {
                        endSummary = BuildMissionEndSummary(session.Simulation);
                        session.Simulation.Stop();
                        session.Simulation = null;
                    }
                }
            }
            catch
            {
            }

            try
            {
                if (session.SelectionUpdatedEvent != null)
                {
                    session.SelectionUpdatedEvent.Close();
                }
            }
            catch
            {
            }

            if (_debugMissionRegistry != null)
            {
                _debugMissionRegistry.UnregisterMission(coopGroupName);
            }

            if (!IsNullOrWhiteSpace(session.ExtendedLobbyId))
            {
                ResetExtendedLobbyAfterMission(session.ExtendedLobbyId);
            }

            CloseSpectatableMission(null, coopGroupName);
            MissionRuntimeRegistry.MarkCoopMissionEnded(coopGroupName);

            try
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "sim-cleanup",
                    coopGroupName = coopGroupName,
                    missionInstanceId = missionInstanceId,
                    reason = reason ?? string.Empty,
                });
            }
            catch
            {
            }

            if (!IsNullOrWhiteSpace(missionInstanceId))
            {
                if (deferMissionLogClose)
                {
                    closedMissionInstanceId = missionInstanceId;
                    closedEndSummary = endSummary;
                }
                else
                {
                    _logger.EndMissionLog(missionInstanceId, reason ?? "coop-stop", endSummary);
                }
            }
        }

        private void BroadcastToCoopMissionPeers(string coopGroupName, string senderPeer, byte[] decoded, string note)
        {
            if (IsNullOrWhiteSpace(coopGroupName) || decoded == null || decoded.Length == 0)
            {
                return;
            }

            CoopMissionParticipant[] targets = null;
            lock (_coopMissionLock)
            {
                List<CoopMissionParticipant> list;
                if (!_coopMissionParticipants.TryGetValue(coopGroupName, out list) || list == null || list.Count == 0)
                {
                    return;
                }
                targets = list.ToArray();
            }

            for (var i = 0; i < targets.Length; i++)
            {
                var t = targets[i];
                if (t == null || t.Stream == null)
                {
                    continue;
                }
                if (!IsNullOrWhiteSpace(senderPeer) && string.Equals(t.Peer, senderPeer, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    SendRawFrame(t.Stream, t.Peer, decoded, note);
                }
                catch
                {
                }
            }
        }
    }
}
