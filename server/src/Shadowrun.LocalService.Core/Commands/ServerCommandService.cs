using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay.Changes;
using Shadowrun.LocalService.Core.Metagameplay;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Protocols;

namespace Shadowrun.LocalService.Core.Commands
{
    public sealed class ServerCommandService
    {
        public const int ResetSkillsCooldownDays = 28;
        public const long ResetSkillsCooldownTicks = 28L * 24L * 60L * 60L * 10000000L;
        public const int DeleteAccountPinExpiryMinutes = 10;

        private static readonly RNGCryptoServiceProvider DeleteAccountPinRng = new RNGCryptoServiceProvider();
        private static readonly object ItemValidationDataLock = new object();
        private static ItemValidationData _itemValidationData;
        private static string _itemValidationDataSourceDir;
        private static readonly object MainCampaignStorylineLock = new object();
        private static MainCampaignStoryline _mainCampaignStoryline;
        private static string _mainCampaignStorylineSourceDir;

        private readonly LocalServiceOptions _options;
        private readonly RequestLogger _logger;
        private readonly LocalUserStore _userStore;
        private readonly ISessionIdentityMap _sessionIdentityMap;
        private readonly CharacterStatePushBroker _characterStatePushBroker;
        private readonly HubPresenceRegistry _hubPresenceRegistry;
        private readonly AccountConnectionTerminator _accountConnectionTerminator;
        private readonly CheatAuthorizationPolicy.ChatAdminConfigLoadResult _adminConfig;
        private readonly bool _chatAdminOpenMode;
        private readonly bool _allowInsecureOpenAdminApi;

        private readonly object _socialRuntimeLock = new object();
        private ISocialRuntimeBridge _socialRuntime;

        private readonly object _deleteAccountPinsLock = new object();
        private readonly Dictionary<Guid, PendingDeleteAccountPin> _deleteAccountPinsByAccountId = new Dictionary<Guid, PendingDeleteAccountPin>();

        public ServerCommandService(
            LocalServiceOptions options,
            RequestLogger logger,
            LocalUserStore userStore,
            ISessionIdentityMap sessionIdentityMap,
            CharacterStatePushBroker characterStatePushBroker,
            HubPresenceRegistry hubPresenceRegistry,
            AccountConnectionTerminator accountConnectionTerminator)
        {
            _options = options;
            _logger = logger;
            _userStore = userStore;
            _sessionIdentityMap = sessionIdentityMap;
            _characterStatePushBroker = characterStatePushBroker ?? CharacterStatePushBroker.Shared;
            _hubPresenceRegistry = hubPresenceRegistry;
            _accountConnectionTerminator = accountConnectionTerminator;
            _adminConfig = CheatAuthorizationPolicy.LoadChatAdminConfig(options, LogAdminEvent);
            _chatAdminOpenMode = CheatAuthorizationPolicy.ResolveAdminOpenMode(_adminConfig != null ? _adminConfig.AdminAccountIds : null);
            _allowInsecureOpenAdminApi = options != null && options.AllowInsecureOpenAdminApi;
        }

        public void AttachSocialRuntime(ISocialRuntimeBridge socialRuntime)
        {
            lock (_socialRuntimeLock)
            {
                _socialRuntime = socialRuntime;
            }
        }

        private ISocialRuntimeBridge GetSocialRuntime()
        {
            lock (_socialRuntimeLock)
            {
                return _socialRuntime;
            }
        }

        public bool IsChatAdminAuthorized(Guid accountId)
        {
            return CheatAuthorizationPolicy.IsAccountAuthorized(
                accountId,
                _adminConfig != null ? _adminConfig.AdminAccountIds : null,
                _chatAdminOpenMode);
        }

        public bool IsHttpAdminAuthorized(Guid accountId, SessionAuthMethod authMethod, out string denyReason)
        {
            denyReason = null;

            if (accountId == Guid.Empty)
            {
                denyReason = "Missing or invalid authenticated account.";
                return false;
            }

            if (authMethod != SessionAuthMethod.CliffhangerPassword
                && authMethod != SessionAuthMethod.WebGatewaySteamOpenId)
            {
                denyReason = "Admin API requires a credential-verified session (Cliffhanger login or WebGateway Steam OpenID).";
                return false;
            }

            if (_adminConfig == null || !_adminConfig.LoadSucceeded)
            {
                denyReason = "Admin authorization configuration failed to load.";
                return false;
            }

            if (!CheatAuthorizationPolicy.IsHttpAdminAuthorized(accountId, _adminConfig, _allowInsecureOpenAdminApi))
            {
                denyReason = "Account is not authorized for admin commands.";
                return false;
            }

            return true;
        }

        public Dictionary<string, object> GetCapabilities(Guid callerAccountId, SessionAuthMethod authMethod)
        {
            string denyReason;
            var isAdmin = IsHttpAdminAuthorized(callerAccountId, authMethod, out denyReason);
            var identityHash = callerAccountId.ToString("D");
            var displayName = ResolveAccountDisplayName(identityHash);
            var activeCareerIndex = ResolveActiveCareerIndex(callerAccountId, identityHash);
            var slotLimit = _userStore != null ? _userStore.GetCareerSlotLimit(identityHash) : 4;
            var inMission = IsAccountInMission(callerAccountId);
            var careers = BuildCareerDtosForAccount(callerAccountId, identityHash, activeCareerIndex, inMission);

            return new Dictionary<string, object>
            {
                { "accountId", identityHash },
                { "displayName", displayName },
                { "isAdmin", isAdmin },
                { "adminDenyReason", isAdmin ? string.Empty : (denyReason ?? string.Empty) },
                { "authMethod", authMethod.ToString() },
                { "activeCareerIndex", activeCareerIndex },
                { "careerSlotLimit", slotLimit },
                { "inMission", inMission },
                { "careers", careers },
                { "serverTimeUtc", RequestLogger.UtcNowIso() },
            };
        }

        public CommandActionResult SubmitBugReport(Guid callerAccountId, string channel, string message, string contextNote, string source)
        {
            if (callerAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail("Unable to resolve active account.");
            }

            var trimmed = message != null ? message.Trim() : string.Empty;
            if (IsNullOrEmpty(trimmed))
            {
                return CommandActionResult.Fail("Bug report message is required.");
            }

            if (trimmed.Length > 2000)
            {
                trimmed = trimmed.Substring(0, 2000);
            }

            var identityHash = callerAccountId.ToString("D");
            var activeCareerIndex = ResolveActiveCareerIndex(callerAccountId, identityHash);
            var slot = TryGetOccupiedCareerSlot(identityHash, activeCareerIndex);
            var characterName = ResolveCharacterName(callerAccountId, null, slot);

            var payload = new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "player-bug-report",
                action = "reported",
                source = source ?? "http-ui",
                playerId = identityHash,
                accountId = identityHash,
                careerIndex = activeCareerIndex,
                characterName = !IsNullOrEmpty(characterName) ? characterName : "UnknownCharacter",
                channel = channel ?? string.Empty,
                contextNote = contextNote ?? string.Empty,
                message = trimmed,
            };

            if (_logger != null)
            {
                _logger.Log(payload);
                _logger.LogLow(payload);
                _logger.LogPlayerBug(payload);
            }

            return CommandActionResult.Ok("Thanks. Your bug report has been logged.", null);
        }

        public CommandActionResult SetAccountDisplayName(Guid callerAccountId, string requestedDisplayName, string source)
        {
            if (callerAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("Unable to resolve active account.");
            }

            var identityHash = callerAccountId.ToString("D");
            string normalizedDisplayName;
            string errorMessage;
            if (!_userStore.TrySetDisplayName(identityHash, requestedDisplayName, out normalizedDisplayName, out errorMessage))
            {
                return CommandActionResult.Fail(IsNullOrEmpty(errorMessage) ? "Unable to update account display name." : errorMessage);
            }

            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "set-account-display-name",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                senderIdentity = identityHash,
                displayName = normalizedDisplayName ?? string.Empty,
            });

            return CommandActionResult.Ok(
                "Account display name set to '" + normalizedDisplayName + "'. Note: changes take full effect for other players after your next full login.",
                new Dictionary<string, object>
                {
                    { "displayName", normalizedDisplayName ?? string.Empty },
                });
        }

        public CommandActionResult ResetOwnSkills(Guid callerAccountId, int? requestedCareerIndex, bool bypassCooldown, string source)
        {
            if (callerAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("Unable to resolve active account.");
            }

            var identityHash = callerAccountId.ToString("D");
            var careerIndex = requestedCareerIndex.HasValue
                ? requestedCareerIndex.Value
                : ResolveActiveCareerIndex(callerAccountId, identityHash);

            var slot = TryGetOccupiedCareerSlot(identityHash, careerIndex);
            if (slot == null)
            {
                return CommandActionResult.Fail("Character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            return ResetSkillsInternal(callerAccountId, callerAccountId, careerIndex, slot, bypassCooldown, source, false);
        }

        public DeleteAccountPinIssue CreateDeleteAccountPin(Guid accountId)
        {
            var issue = new DeleteAccountPinIssue();
            if (accountId == Guid.Empty)
            {
                return issue;
            }

            var now = DateTime.UtcNow;
            issue.Pin = GenerateDeleteAccountPin();
            issue.ExpiresUtc = now.AddMinutes(DeleteAccountPinExpiryMinutes);

            lock (_deleteAccountPinsLock)
            {
                _deleteAccountPinsByAccountId[accountId] = new PendingDeleteAccountPin
                {
                    Pin = issue.Pin,
                    CreatedUtc = now,
                    ExpiresUtc = issue.ExpiresUtc,
                };
            }

            return issue;
        }

        public bool TryConsumeDeleteAccountPin(Guid accountId, string pin, out string message)
        {
            message = null;
            if (accountId == Guid.Empty)
            {
                message = "Unable to resolve active account.";
                return false;
            }

            if (!IsFourDigitPin(pin))
            {
                message = "A 4-digit confirmation PIN is required.";
                return false;
            }

            lock (_deleteAccountPinsLock)
            {
                PendingDeleteAccountPin pending;
                if (!_deleteAccountPinsByAccountId.TryGetValue(accountId, out pending) || pending == null)
                {
                    message = "No account deletion PIN is active. Request a new PIN first.";
                    return false;
                }

                if (pending.ExpiresUtc <= DateTime.UtcNow)
                {
                    _deleteAccountPinsByAccountId.Remove(accountId);
                    message = "That account deletion PIN has expired. Request a new PIN.";
                    return false;
                }

                if (!string.Equals(pending.Pin, pin, StringComparison.Ordinal))
                {
                    message = "Invalid account deletion PIN.";
                    return false;
                }

                _deleteAccountPinsByAccountId.Remove(accountId);
                return true;
            }
        }

        public void ExecuteConfirmedAccountDeletion(Guid accountId, string identityHash, string connectionHash, string source)
        {
            if (accountId == Guid.Empty || IsNullOrEmpty(identityHash))
            {
                return;
            }

            AccountConnectionTerminator.TerminationResult termination = null;
            AccountTransportLivenessRegistry.AccountLivenessSnapshot previousLiveness;
            AccountDeletionResult deletionResult = null;
            string errorMessage = null;

            try
            {
                if (_logger != null)
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = "account-deletion-started",
                        source = source ?? "http-ui",
                        accountId = accountId,
                        identityHash = identityHash,
                        connectionHash = connectionHash ?? string.Empty,
                    });
                }
            }
            catch
            {
            }

            var transientSessionsRemoved = 0;
            try
            {
                if (_sessionIdentityMap != null)
                {
                    transientSessionsRemoved = _sessionIdentityMap.RemoveIdentity(identityHash);
                }
            }
            catch
            {
            }

            previousLiveness = AccountTransportLivenessRegistry.ForceOffline(accountId);

            try
            {
                if (_accountConnectionTerminator != null)
                {
                    termination = _accountConnectionTerminator.TerminateAccount(accountId);
                }
            }
            catch
            {
                termination = null;
            }

            try
            {
                AccountTransportLivenessRegistry.NotifyHardOffline(accountId);
            }
            catch
            {
            }

            var success = false;
            try
            {
                success = _userStore != null && _userStore.DeleteAccount(identityHash, out deletionResult, out errorMessage);
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                deletionResult = new AccountDeletionResult { Failed = true, ErrorMessage = ex.Message };
                success = false;
            }

            try
            {
                if (_logger != null)
                {
                    _logger.Log(new
                    {
                        ts = RequestLogger.UtcNowIso(),
                        type = success ? "account-deletion-completed" : "account-deletion-failed",
                        source = source ?? "http-ui",
                        accountId = accountId,
                        identityHash = identityHash,
                        connectionHash = connectionHash ?? string.Empty,
                        previousPhotonConnections = previousLiveness.PhotonConnections,
                        previousAPlayConnections = previousLiveness.APlayConnections,
                        terminationRequested = termination != null ? termination.Requested : 0,
                        terminationClosed = termination != null ? termination.Closed : 0,
                        transientSessionsRemoved = transientSessionsRemoved,
                        persistentSessionsRemoved = deletionResult != null ? deletionResult.SessionRowsDeleted : 0,
                        accountsDeleted = deletionResult != null ? deletionResult.AccountRowsDeleted : 0,
                        steamIdentitiesDeleted = deletionResult != null ? deletionResult.SteamIdentityRowsDeleted : 0,
                        credentialIdentitiesDeleted = deletionResult != null ? deletionResult.CredentialIdentityRowsDeleted : 0,
                        playerInfoRowsDeleted = deletionResult != null ? deletionResult.PlayerInfoRowsDeleted : 0,
                        friendshipRowsDeleted = deletionResult != null ? deletionResult.FriendshipRowsDeleted : 0,
                        error = errorMessage ?? string.Empty,
                    });
                }
            }
            catch
            {
            }
        }

        public Dictionary<string, object> GetAdminOverview()
        {
            var activeMissions = MissionRuntimeRegistry.GetActiveMissionCount();
            var social = GetSocialRuntime();
            var onlinePlayers = social != null ? social.GetOnlineAccountCount() : 0;

            var totalAccounts = 0;
            var steamAccounts = 0;
            var nonSteamAccounts = 0;
            if (_userStore != null)
            {
                _userStore.TryGetAccountAuthenticationStats(out totalAccounts, out steamAccounts, out nonSteamAccounts);
            }

            return new Dictionary<string, object>
            {
                { "activeMissions", activeMissions },
                { "onlinePlayers", onlinePlayers },
                {
                    "accounts",
                    new Dictionary<string, object>
                    {
                        { "total", totalAccounts },
                        { "steam", steamAccounts },
                        { "nonSteam", nonSteamAccounts },
                    }
                },
                { "generatedUtc", RequestLogger.UtcNowIso() },
            };
        }

        public CommandActionResult BroadcastAnnouncement(Guid callerAccountId, string message, string source)
        {
            var trimmed = message != null ? message.Trim() : string.Empty;
            if (IsNullOrEmpty(trimmed))
            {
                return CommandActionResult.Fail("Announcement message is required.");
            }

            var social = GetSocialRuntime();
            if (social == null)
            {
                return CommandActionResult.Fail("Chat service is unavailable.");
            }

            var formatted = "[ANNOUNCEMENT] " + trimmed;
            var channelCount = social.BroadcastAnnouncement(callerAccountId, formatted);
            var popupRecipientCount = social.BroadcastGlobalMessage(
                "SRO",
                "localservice.announce",
                "Server Announcement",
                trimmed);

            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "announce-broadcast",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                channels = channelCount,
                popupRecipients = popupRecipientCount,
                text = trimmed,
            });

            return CommandActionResult.Ok(
                "Announcement sent to "
                + channelCount.ToString(CultureInfo.InvariantCulture)
                + " channel(s) and "
                + popupRecipientCount.ToString(CultureInfo.InvariantCulture)
                + " popup recipient(s).",
                new Dictionary<string, object>
                {
                    { "channelCount", channelCount },
                    { "popupRecipientCount", popupRecipientCount },
                });
        }

        public CommandActionResult SetSelfAvailableMission(
            Guid callerAccountId,
            int? requestedCareerIndex,
            string missionId,
            StoryMissionstate targetState,
            string source)
        {
            if (callerAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("Unable to resolve active account.");
            }

            if (IsNullOrEmpty(missionId))
            {
                return CommandActionResult.Fail("Mission id is required.");
            }

            var identityHash = callerAccountId.ToString("D");
            var careerIndex = requestedCareerIndex.HasValue
                ? requestedCareerIndex.Value
                : ResolveActiveCareerIndex(callerAccountId, identityHash);

            MainCampaignMissionPlan plan;
            string resolveError;
            if (!TryResolveMainCampaignMissionPlan(missionId.Trim(), targetState, out plan, out resolveError) || plan == null)
            {
                return CommandActionResult.Fail(IsNullOrEmpty(resolveError) ? ("Unknown mission '" + missionId + "'.") : resolveError);
            }

            var slot = TryGetOccupiedCareerSlot(identityHash, careerIndex);
            if (slot == null)
            {
                return CommandActionResult.Fail("Character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            slot.MainCampaignCurrentChapter = plan.TargetChapterIndex;
            slot.MainCampaignMissionStates = new Dictionary<string, string>(plan.MissionStates, StringComparer.OrdinalIgnoreCase);
            slot.MainCampaignInteractedNpcs = new List<string>();
            if (!IsNullOrEmpty(plan.TargetHub))
            {
                slot.HubId = plan.TargetHub;
            }

            _userStore.UpsertCareer(identityHash, slot);
            var pushedLive = EnqueueCareerPush(
                callerAccountId,
                careerIndex,
                CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "set-available-mission",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                senderIdentity = identityHash,
                careerIndex = careerIndex,
                mission = plan.TargetMissionId,
                state = plan.TargetMissionState,
                pushedLive = pushedLive,
            });

            var message = "Set mission '" + plan.TargetMissionId + "' to " + plan.TargetMissionState
                + " for career slot " + careerIndex.ToString(CultureInfo.InvariantCulture)
                + " (completed prior missions: " + plan.CompletedBeforeCount.ToString(CultureInfo.InvariantCulture)
                + ", cleared later missions: " + plan.ClearedAfterCount.ToString(CultureInfo.InvariantCulture) + ").";

            return CommandActionResult.Ok(message, new Dictionary<string, object>
            {
                { "careerIndex", careerIndex },
                { "targetMissionId", plan.TargetMissionId },
                { "targetMissionState", plan.TargetMissionState },
                { "targetChapterIndex", plan.TargetChapterIndex },
                { "targetHub", plan.TargetHub ?? string.Empty },
                { "completedBefore", plan.CompletedBeforeCount },
                { "clearedAfter", plan.ClearedAfterCount },
                { "pushedLive", pushedLive },
            });
        }

        public Dictionary<string, object> SearchPlayers(Guid requesterAccountId, string query, bool includeOffline, int limit, int offset)
        {
            if (limit <= 0) limit = 30;
            if (limit > 100) limit = 100;
            if (offset < 0) offset = 0;

            var needle = query != null ? query.Trim() : string.Empty;
            var hasQuery = !IsNullOrEmpty(needle);

            var social = GetSocialRuntime();
            var onlineSet = new HashSet<Guid>();
            if (social != null)
            {
                var onlineIds = social.GetOnlineAccountIds();
                if (onlineIds != null)
                {
                    for (var i = 0; i < onlineIds.Length; i++)
                    {
                        if (onlineIds[i] != Guid.Empty)
                        {
                            onlineSet.Add(onlineIds[i]);
                        }
                    }
                }
            }

            var partySet = new HashSet<Guid>();
            if (social != null && requesterAccountId != Guid.Empty)
            {
                var partyIds = social.GetGroupMemberAccountIds(requesterAccountId);
                if (partyIds != null)
                {
                    for (var i = 0; i < partyIds.Length; i++)
                    {
                        if (partyIds[i] != Guid.Empty)
                        {
                            partySet.Add(partyIds[i]);
                        }
                    }
                }
            }

            var participantByAccount = BuildParticipantByAccountMap();
            var inMissionSet = BuildInMissionAccountSet();

            var requesterHubId = string.Empty;
            HubPresenceRegistry.Participant requesterParticipant;
            if (requesterAccountId != Guid.Empty
                && participantByAccount.TryGetValue(requesterAccountId, out requesterParticipant)
                && requesterParticipant != null
                && !IsNullOrEmpty(requesterParticipant.HubId))
            {
                requesterHubId = requesterParticipant.HubId;
            }

            var snapshots = _userStore != null
                ? _userStore.ListAccountCommandSnapshots()
                : new List<AccountCommandSnapshot>();

            var candidates = new List<PlayerSearchCandidate>(snapshots.Count);
            var onlineMatchCount = 0;

            for (var i = 0; i < snapshots.Count; i++)
            {
                var snap = snapshots[i];
                if (snap == null || IsNullOrEmpty(snap.IdentityHash))
                {
                    continue;
                }

                Guid accountId;
                if (!TryParseGuid(snap.IdentityHash, out accountId) || accountId == Guid.Empty)
                {
                    continue;
                }

                var isOnline = onlineSet.Contains(accountId) || AccountTransportLivenessRegistry.IsOnline(accountId);
                if (!includeOffline && !isOnline)
                {
                    continue;
                }

                HubPresenceRegistry.Participant participant;
                participantByAccount.TryGetValue(accountId, out participant);

                var activeCareerIndex = participant != null ? participant.CareerIndex : snap.LastCareerIndex;
                CareerSlot activeSlot = null;
                if (snap.OccupiedCareers != null)
                {
                    for (var c = 0; c < snap.OccupiedCareers.Count; c++)
                    {
                        if (snap.OccupiedCareers[c] != null && snap.OccupiedCareers[c].Index == activeCareerIndex)
                        {
                            activeSlot = snap.OccupiedCareers[c];
                            break;
                        }
                    }
                    if (activeSlot == null && snap.OccupiedCareers.Count > 0)
                    {
                        activeSlot = snap.OccupiedCareers[0];
                        activeCareerIndex = activeSlot.Index;
                    }
                }

                var displayName = !IsNullOrEmpty(snap.DisplayName) ? snap.DisplayName.Trim() : snap.IdentityHash;
                var activeCharacterName = participant != null && !IsNullOrEmpty(participant.CharacterName)
                    ? participant.CharacterName.Trim()
                    : (activeSlot != null && !IsNullOrEmpty(activeSlot.CharacterName) ? activeSlot.CharacterName.Trim() : string.Empty);

                var bestScore = 0;
                var matchedCharacterNames = new List<string>();
                if (hasQuery)
                {
                    bestScore = int.MaxValue;
                    bestScore = Math.Min(bestScore, ScoreMatch(displayName, needle));
                    bestScore = Math.Min(bestScore, ScoreMatch(snap.IdentityHash, needle));
                    if (!IsNullOrEmpty(activeCharacterName))
                    {
                        var activeScore = ScoreMatch(activeCharacterName, needle);
                        if (activeScore < int.MaxValue)
                        {
                            bestScore = Math.Min(bestScore, activeScore);
                        }
                    }

                    if (snap.OccupiedCareers != null)
                    {
                        for (var c = 0; c < snap.OccupiedCareers.Count; c++)
                        {
                            var career = snap.OccupiedCareers[c];
                            if (career == null || IsNullOrEmpty(career.CharacterName))
                            {
                                continue;
                            }

                            var charScore = ScoreMatch(career.CharacterName, needle);
                            if (charScore < int.MaxValue)
                            {
                                bestScore = Math.Min(bestScore, charScore);
                                matchedCharacterNames.Add(career.CharacterName.Trim());
                            }
                        }
                    }

                    if (bestScore == int.MaxValue)
                    {
                        continue;
                    }
                }

                var hubId = participant != null && !IsNullOrEmpty(participant.HubId)
                    ? participant.HubId
                    : (activeSlot != null ? (activeSlot.HubId ?? string.Empty) : string.Empty);

                int bucket;
                string bucketLabel;
                if (!isOnline)
                {
                    bucket = 3;
                    bucketLabel = "offline";
                }
                else if (partySet.Contains(accountId))
                {
                    bucket = 0;
                    bucketLabel = "party";
                }
                else if (!IsNullOrEmpty(requesterHubId)
                    && !IsNullOrEmpty(hubId)
                    && string.Equals(requesterHubId, hubId, StringComparison.OrdinalIgnoreCase))
                {
                    bucket = 1;
                    bucketLabel = "hub";
                }
                else
                {
                    bucket = 2;
                    bucketLabel = "online";
                }

                if (isOnline)
                {
                    onlineMatchCount++;
                }

                candidates.Add(new PlayerSearchCandidate
                {
                    AccountId = accountId,
                    IdentityHash = snap.IdentityHash,
                    DisplayName = displayName,
                    ActiveCharacterName = activeCharacterName,
                    ActiveCareerIndex = activeCareerIndex,
                    CareerSlotLimit = snap.CareerSlotLimit,
                    OccupiedCareerCount = snap.OccupiedCareers != null ? snap.OccupiedCareers.Count : 0,
                    IsOnline = isOnline,
                    InMission = isOnline && inMissionSet.Contains(accountId),
                    HubId = hubId,
                    Bucket = bucket,
                    BucketLabel = bucketLabel,
                    MatchScore = bestScore,
                    IsSelf = accountId == requesterAccountId,
                    MatchedCharacterNames = matchedCharacterNames.ToArray(),
                });
            }

            // Online-first deterministic ordering:
            // 1) Online before offline
            // 2) Proximity bucket (party -> hub -> online -> offline)
            // 3) Match quality (exact -> prefix -> contains)
            // 4) Self first within same bucket/score when no query
            // 5) DisplayName asc, AccountId asc
            var ordered = candidates
                .OrderBy(c => c.IsOnline ? 0 : 1)
                .ThenBy(c => c.Bucket)
                .ThenBy(c => c.MatchScore)
                .ThenBy(c => (!hasQuery && c.IsSelf) ? 0 : 1)
                .ThenBy(c => c.DisplayName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.AccountId)
                .ToList();

            var page = new List<object>();
            var end = Math.Min(ordered.Count, offset + limit);
            for (var i = offset; i < end; i++)
            {
                var item = ordered[i];
                page.Add(new Dictionary<string, object>
                {
                    { "accountId", item.IdentityHash },
                    { "displayName", item.DisplayName },
                    { "activeCharacterName", item.ActiveCharacterName },
                    { "activeCareerIndex", item.ActiveCareerIndex },
                    { "careerSlotLimit", item.CareerSlotLimit },
                    { "occupiedCareerCount", item.OccupiedCareerCount },
                    { "isOnline", item.IsOnline },
                    { "inMission", item.InMission },
                    { "hubId", item.HubId },
                    { "bucket", item.BucketLabel },
                    { "isSelf", item.IsSelf },
                    { "matchedCharacterNames", item.MatchedCharacterNames },
                });
            }

            return new Dictionary<string, object>
            {
                { "totalMatches", ordered.Count },
                { "onlineCount", onlineMatchCount },
                { "offset", offset },
                { "limit", limit },
                { "players", page.ToArray() },
            };
        }

        public bool TryGetPlayerDetail(Guid targetAccountId, out Dictionary<string, object> detail, out string error)
        {
            detail = null;
            error = "Account not found.";

            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                error = "AccountId must be a valid GUID.";
                return false;
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                error = "Account not found.";
                return false;
            }

            var isOnline = IsAccountOnline(targetAccountId);
            var inMission = isOnline && IsAccountInMission(targetAccountId);
            var activeCareerIndex = ResolveActiveCareerIndex(targetAccountId, identityHash);
            var hubId = ResolveHubId(targetAccountId, identityHash, activeCareerIndex);
            var slotLimit = _userStore.GetCareerSlotLimit(identityHash);
            var displayName = ResolveAccountDisplayName(identityHash);
            var careers = BuildCareerDtosForAccount(targetAccountId, identityHash, activeCareerIndex, inMission);

            detail = new Dictionary<string, object>
            {
                { "accountId", identityHash },
                { "displayName", displayName },
                { "isOnline", isOnline },
                { "inMission", inMission },
                { "hubId", hubId ?? string.Empty },
                { "activeCareerIndex", activeCareerIndex },
                { "careerSlotLimit", slotLimit },
                { "careers", careers },
            };
            error = null;
            return true;
        }

        public CommandActionResult SetAccountCareerSlots(Guid callerAccountId, Guid targetAccountId, int slotLimit, string source)
        {
            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("AccountId must be a valid GUID.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail("Target account not found.");
            }

            int appliedLimit;
            string message;
            if (!_userStore.TrySetCareerSlotLimit(identityHash, slotLimit, out appliedLimit, out message))
            {
                return CommandActionResult.Fail(IsNullOrEmpty(message) ? "Unable to update career slot count." : message);
            }

            var pushedLive = false;
            if (IsAccountOnline(targetAccountId) && _characterStatePushBroker != null)
            {
                _characterStatePushBroker.Enqueue(targetAccountId, CharacterStatePushPaths.CareerSummaries);
                pushedLive = true;
            }

            var displayName = ResolveAccountDisplayName(identityHash);
            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "target-career-slot-limit-write",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                targetAccountId = identityHash,
                targetDisplayName = displayName,
                value = slotLimit,
                appliedLimit = appliedLimit,
                pushedLive = pushedLive,
                success = true,
            });

            return CommandActionResult.Ok(
                "Set career slot count to " + appliedLimit.ToString(CultureInfo.InvariantCulture)
                + " for " + displayName + " (" + identityHash + ").",
                new Dictionary<string, object>
                {
                    { "accountId", identityHash },
                    { "appliedLimit", appliedLimit },
                    { "pushedLive", pushedLive },
                });
        }

        public CommandActionResult SetCharacterBalance(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            int? karma,
            int? nuyen,
            string source)
        {
            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("AccountId must be a valid GUID.");
            }

            if (!karma.HasValue && !nuyen.HasValue)
            {
                return CommandActionResult.Fail("At least one of karma or nuyen must be provided.");
            }

            if ((karma.HasValue && karma.Value < 0) || (nuyen.HasValue && nuyen.Value < 0))
            {
                return CommandActionResult.Fail("Karma and nuyen values must be non-negative integers.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail("Target account not found.");
            }

            var slot = TryGetOccupiedCareerSlot(identityHash, careerIndex);
            if (slot == null)
            {
                return CommandActionResult.Fail("Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            var previousKarma = slot.Karma;
            var previousNuyen = slot.Nuyen;
            if (karma.HasValue) slot.Karma = karma.Value;
            if (nuyen.HasValue) slot.Nuyen = nuyen.Value;

            _userStore.UpsertCareer(identityHash, slot);
            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Wallet | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(slot.CharacterName) ? slot.CharacterName.Trim() : "UnknownCharacter";
            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "target-balance-write",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                targetAccountId = identityHash,
                targetCareerIndex = careerIndex,
                targetCharacterName = charName,
                previousKarma = previousKarma,
                karma = slot.Karma,
                previousNuyen = previousNuyen,
                nuyen = slot.Nuyen,
                pushedLive = pushedLive,
                success = true,
            });

            var parts = new List<string>();
            if (karma.HasValue) parts.Add("karma=" + slot.Karma.ToString(CultureInfo.InvariantCulture));
            if (nuyen.HasValue) parts.Add("nuyen=" + slot.Nuyen.ToString(CultureInfo.InvariantCulture));

            return CommandActionResult.Ok(
                "Updated " + string.Join(", ", parts.ToArray()) + " for " + charName
                + " (slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + ")"
                + (pushedLive ? " — synced live." : " — saved for next login."),
                new Dictionary<string, object>
                {
                    { "accountId", identityHash },
                    { "careerIndex", careerIndex },
                    { "karma", slot.Karma },
                    { "nuyen", slot.Nuyen },
                    { "pushedLive", pushedLive },
                });
        }

        public CommandActionResult ResetCharacterSkillsAsAdmin(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            string source)
        {
            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("AccountId must be a valid GUID.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail("Target account not found.");
            }

            var slot = TryGetOccupiedCareerSlot(identityHash, careerIndex);
            if (slot == null)
            {
                return CommandActionResult.Fail("Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            return ResetSkillsInternal(callerAccountId, targetAccountId, careerIndex, slot, true, source, true);
        }

        public CommandActionResult AddCharacterItem(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            string itemCode,
            int? variantValue,
            int count,
            string source)
        {
            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                return CommandActionResult.Fail("AccountId must be a valid GUID.");
            }

            var trimmedCode = itemCode != null ? itemCode.Trim() : string.Empty;
            if (IsNullOrEmpty(trimmedCode))
            {
                return CommandActionResult.Fail("Item code is required.");
            }

            if (count < 1 || count > 99)
            {
                return CommandActionResult.Fail("Count must be between 1 and 99.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail("Target account not found.");
            }

            var slot = TryGetOccupiedCareerSlot(identityHash, careerIndex);
            if (slot == null)
            {
                return CommandActionResult.Fail("Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            bool isValidItemCode;
            int itemCategory;
            if (!TryResolveItemValidationInfo(trimmedCode, out isValidItemCode, out itemCategory))
            {
                return CommandActionResult.Fail("Unable to validate item data from static-data.");
            }

            if (!isValidItemCode)
            {
                return CommandActionResult.Fail("Unknown item code '" + trimmedCode + "'.");
            }

            var appliedVariant = -1;
            var quality = 0;
            if (variantValue.HasValue)
            {
                appliedVariant = variantValue.Value;
                if (appliedVariant < 2 || appliedVariant > 405)
                {
                    return CommandActionResult.Fail("Variant must be between 2 and 405.");
                }

                quality = appliedVariant <= 319 ? 1 : 2;
                if (itemCategory <= 0)
                {
                    return CommandActionResult.Fail("Item '" + trimmedCode + "' does not expose an item category for variant compatibility checks.");
                }

                bool variantExists;
                bool isCompatible;
                if (!TryResolveVariantCompatibility(appliedVariant, itemCategory, out variantExists, out isCompatible))
                {
                    return CommandActionResult.Fail("Unable to validate variant compatibility from static-data.");
                }

                if (!variantExists)
                {
                    return CommandActionResult.Fail("Unknown variant id '" + appliedVariant.ToString(CultureInfo.InvariantCulture) + "'.");
                }

                if (!isCompatible)
                {
                    return CommandActionResult.Fail("Variant " + appliedVariant.ToString(CultureInfo.InvariantCulture) + " is not compatible with item category " + itemCategory.ToString(CultureInfo.InvariantCulture) + ".");
                }
            }

            if (slot.ItemPossessions == null)
            {
                slot.ItemPossessions = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            var possessionKey = trimmedCode + "|" + quality.ToString(CultureInfo.InvariantCulture) + "|" + appliedVariant.ToString(CultureInfo.InvariantCulture);
            int existing;
            if (!slot.ItemPossessions.TryGetValue(possessionKey, out existing) || existing < 0)
            {
                existing = 0;
            }

            var next = existing;
            try
            {
                next = checked(existing + count);
            }
            catch
            {
                next = int.MaxValue;
            }

            slot.ItemPossessions[possessionKey] = next;
            _userStore.UpsertCareer(identityHash, slot);

            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Inventory | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(slot.CharacterName) ? slot.CharacterName.Trim() : "UnknownCharacter";
            LogAdminEvent(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "chat-command",
                action = "target-item-write",
                source = source ?? "http-ui",
                senderAccountId = callerAccountId,
                targetAccountId = identityHash,
                targetCareerIndex = careerIndex,
                targetCharacterName = charName,
                itemCode = trimmedCode,
                variant = appliedVariant,
                quality = quality,
                count = count,
                pushedLive = pushedLive,
                success = true,
            });

            var variantSuffix = appliedVariant >= 0
                ? (" (variant " + appliedVariant.ToString(CultureInfo.InvariantCulture) + ", quality " + quality.ToString(CultureInfo.InvariantCulture) + ")")
                : string.Empty;

            return CommandActionResult.Ok(
                "Added " + count.ToString(CultureInfo.InvariantCulture) + "x " + trimmedCode + variantSuffix
                + " to " + charName + " (slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + ")"
                + (pushedLive ? " — synced live." : " — saved for next login."),
                new Dictionary<string, object>
                {
                    { "accountId", identityHash },
                    { "careerIndex", careerIndex },
                    { "itemCode", trimmedCode },
                    { "appliedVariant", appliedVariant },
                    { "quality", quality },
                    { "count", count },
                    { "pushedLive", pushedLive },
                });
        }

        public Dictionary<string, object> SearchItemsCatalog(string query, int limit)
        {
            if (limit <= 0) limit = 50;
            if (limit > 200) limit = 200;

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return new Dictionary<string, object>
                {
                    { "items", new object[0] },
                    { "variants", new object[0] },
                    { "totalItems", 0 },
                };
            }

            var needle = query != null ? query.Trim() : string.Empty;
            var hasQuery = !IsNullOrEmpty(needle);

            var matched = new List<KeyValuePair<int, string>>();
            foreach (var code in data.ValidItemCodes)
            {
                if (IsNullOrEmpty(code))
                {
                    continue;
                }

                if (!hasQuery)
                {
                    matched.Add(new KeyValuePair<int, string>(0, code));
                    continue;
                }

                var score = ScoreMatch(code, needle);
                if (score < int.MaxValue)
                {
                    matched.Add(new KeyValuePair<int, string>(score, code));
                }
            }

            matched.Sort(delegate (KeyValuePair<int, string> left, KeyValuePair<int, string> right)
            {
                var cmp = left.Key.CompareTo(right.Key);
                return cmp != 0 ? cmp : string.Compare(left.Value, right.Value, StringComparison.OrdinalIgnoreCase);
            });

            var itemsOut = new List<object>();
            var usedCategories = new HashSet<int>();
            var take = Math.Min(limit, matched.Count);
            for (var i = 0; i < take; i++)
            {
                var code = matched[i].Value;
                var category = 0;
                data.ItemCategoryByCode.TryGetValue(code, out category);
                if (category > 0)
                {
                    usedCategories.Add(category);
                }

                itemsOut.Add(new Dictionary<string, object>
                {
                    { "itemCode", code },
                    { "itemCategory", category },
                });
            }

            var variantsOut = new List<object>();
            var sortedVariantIds = data.VariantCompatibleCategories.Keys.OrderBy(id => id).ToArray();
            for (var i = 0; i < sortedVariantIds.Length; i++)
            {
                var variantId = sortedVariantIds[i];
                if (variantId < 2 || variantId > 405)
                {
                    continue;
                }

                HashSet<int> cats;
                if (!data.VariantCompatibleCategories.TryGetValue(variantId, out cats) || cats == null || cats.Count == 0)
                {
                    continue;
                }

                if (hasQuery && usedCategories.Count > 0)
                {
                    var anyRelevant = false;
                    foreach (var c in cats)
                    {
                        if (usedCategories.Contains(c))
                        {
                            anyRelevant = true;
                            break;
                        }
                    }
                    if (!anyRelevant)
                    {
                        continue;
                    }
                }

                variantsOut.Add(new Dictionary<string, object>
                {
                    { "variantId", variantId },
                    { "quality", variantId <= 319 ? 1 : 2 },
                    { "compatibleCategories", cats.OrderBy(c => c).ToArray() },
                });
            }

            return new Dictionary<string, object>
            {
                { "totalItems", matched.Count },
                { "items", itemsOut.ToArray() },
                { "variants", variantsOut.ToArray() },
            };
        }

        public Dictionary<string, object> GetMainCampaignMissionsCatalog()
        {
            var storyline = GetOrLoadMainCampaignStoryline();
            if (storyline == null || storyline.OrderedMissionIds == null)
            {
                return new Dictionary<string, object>
                {
                    { "missions", new object[0] },
                };
            }

            var missionsOut = new List<object>(storyline.OrderedMissionIds.Count);
            for (var i = 0; i < storyline.OrderedMissionIds.Count; i++)
            {
                var missionId = storyline.OrderedMissionIds[i];
                var chapterIndex = 0;
                storyline.ChapterIndexByMissionId.TryGetValue(missionId, out chapterIndex);
                var hub = chapterIndex >= 0 && chapterIndex < storyline.Chapters.Count && storyline.Chapters[chapterIndex] != null
                    ? (storyline.Chapters[chapterIndex].Hub ?? string.Empty)
                    : string.Empty;
                var isSide = storyline.SideMissionIds.Contains(missionId);

                missionsOut.Add(new Dictionary<string, object>
                {
                    { "orderedIndex", i },
                    { "chapterIndex", chapterIndex },
                    { "hubId", hub },
                    { "missionId", missionId },
                    { "isSideMission", isSide },
                });
            }

            return new Dictionary<string, object>
            {
                { "missions", missionsOut.ToArray() },
            };
        }

        private CommandActionResult ResetSkillsInternal(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            CareerSlot slot,
            bool bypassCooldown,
            string source,
            bool logAdminAudit)
        {
            var identityHash = targetAccountId.ToString("D");
            var nowUtc = DateTime.UtcNow;
            var nowTicks = nowUtc.Ticks;
            var lastResetTicks = slot.LastResetSkillsUtcTicks < 0L ? 0L : slot.LastResetSkillsUtcTicks;

            var nextAllowedTicks = nowTicks;
            if (lastResetTicks > 0L)
            {
                var maxSafeStart = long.MaxValue - ResetSkillsCooldownTicks;
                nextAllowedTicks = lastResetTicks > maxSafeStart
                    ? long.MaxValue
                    : lastResetTicks + ResetSkillsCooldownTicks;
            }

            if (!bypassCooldown && lastResetTicks > 0L && nowTicks < nextAllowedTicks)
            {
                var nextIso = FormatUtcTicksIso(nextAllowedTicks);
                return CommandActionResult.Fail("Skill reset is on cooldown until " + nextIso + ".");
            }

            var purchaseService = new PortedSkillPurchaseService(_options);
            var requestedChanges = new SkillTreeChanges
            {
                ApplyReset = true,
                Purchases = new SkillPurchase[0],
            };

            var result = purchaseService.Apply(slot, requestedChanges);
            if (result == null)
            {
                return CommandActionResult.Fail("Unable to reset skill tree.");
            }

            var refundedKarma = result.KarmaRefunded;
            var nextAllowedResetUtc = string.Empty;
            if (!bypassCooldown)
            {
                slot.LastResetSkillsUtcTicks = nowTicks;
                nextAllowedTicks = nowTicks > long.MaxValue - ResetSkillsCooldownTicks
                    ? long.MaxValue
                    : nowTicks + ResetSkillsCooldownTicks;
                nextAllowedResetUtc = FormatUtcTicksIso(nextAllowedTicks);
            }

            _userStore.UpsertCareer(identityHash, slot);
            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Wallet | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(slot.CharacterName) ? slot.CharacterName.Trim() : "UnknownCharacter";
            if (logAdminAudit)
            {
                LogAdminEvent(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "chat-command",
                    action = "target-skills-reset",
                    source = source ?? "http-ui",
                    senderAccountId = callerAccountId,
                    targetAccountId = identityHash,
                    targetCareerIndex = careerIndex,
                    targetCharacterName = charName,
                    refundedKarma = refundedKarma,
                    adminBypass = bypassCooldown,
                    pushedLive = pushedLive,
                    success = true,
                });
            }

            var message = "Reset skills for " + charName
                + " (slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + ")."
                + " Refunded karma: " + refundedKarma.ToString(CultureInfo.InvariantCulture)
                + ". Spent karma is now 0.";
            if (!bypassCooldown && !IsNullOrEmpty(nextAllowedResetUtc))
            {
                message += " Next reset available: " + nextAllowedResetUtc + ".";
            }

            return CommandActionResult.Ok(message, new Dictionary<string, object>
            {
                { "accountId", identityHash },
                { "careerIndex", careerIndex },
                { "refundedKarma", refundedKarma },
                { "karma", slot.Karma },
                { "spentKarma", slot.SpentKarma },
                { "nextAllowedResetUtc", nextAllowedResetUtc },
                { "pushedLive", pushedLive },
            });
        }

        private bool EnqueueCareerPush(Guid targetAccountId, int modifiedCareerIndex, CharacterStatePushPaths activeCareerPaths)
        {
            if (targetAccountId == Guid.Empty || _characterStatePushBroker == null)
            {
                return false;
            }

            if (!IsAccountOnline(targetAccountId))
            {
                return false;
            }

            var identityHash = targetAccountId.ToString("D");
            var activeCareerIndex = ResolveActiveCareerIndex(targetAccountId, identityHash);
            if (modifiedCareerIndex == activeCareerIndex)
            {
                _characterStatePushBroker.Enqueue(targetAccountId, activeCareerPaths);
            }
            else
            {
                // Modifying an inactive character slot on an online account should only refresh CareerSummaries
                // so the character-select list updates without disturbing their active hub character.
                _characterStatePushBroker.Enqueue(targetAccountId, CharacterStatePushPaths.CareerSummaries);
            }

            return true;
        }

        private object[] BuildCareerDtosForAccount(Guid accountId, string identityHash, int activeCareerIndex, bool accountInMission)
        {
            var careers = _userStore != null ? _userStore.GetCareers(identityHash) : new List<CareerSlot>();
            var list = new List<object>();
            var nowTicks = DateTime.UtcNow.Ticks;

            for (var i = 0; i < careers.Count; i++)
            {
                var slot = careers[i];
                if (slot == null || !slot.IsOccupied)
                {
                    continue;
                }

                var lastResetTicks = slot.LastResetSkillsUtcTicks < 0L ? 0L : slot.LastResetSkillsUtcTicks;
                var nextAllowedTicks = 0L;
                if (lastResetTicks > 0L)
                {
                    var maxSafe = long.MaxValue - ResetSkillsCooldownTicks;
                    nextAllowedTicks = lastResetTicks > maxSafe ? long.MaxValue : lastResetTicks + ResetSkillsCooldownTicks;
                }

                var canResetNow = lastResetTicks == 0L || nowTicks >= nextAllowedTicks;
                var isActive = slot.Index == activeCareerIndex;

                list.Add(new Dictionary<string, object>
                {
                    { "careerIndex", slot.Index },
                    { "characterName", slot.CharacterName ?? string.Empty },
                    { "portrait", slot.Portrait ?? string.Empty },
                    { "portraitPath", slot.PortraitPath ?? string.Empty },
                    { "isActive", isActive },
                    { "inMission", isActive && accountInMission },
                    { "karma", slot.Karma },
                    { "spentKarma", slot.SpentKarma },
                    { "nuyen", slot.Nuyen },
                    { "hubId", slot.HubId ?? string.Empty },
                    { "mainCampaignCurrentChapter", slot.MainCampaignCurrentChapter },
                    { "lastResetSkillsUtc", lastResetTicks > 0L ? FormatUtcTicksIso(lastResetTicks) : string.Empty },
                    { "nextAllowedResetUtc", nextAllowedTicks > 0L ? FormatUtcTicksIso(nextAllowedTicks) : string.Empty },
                    { "canResetSkillsNow", canResetNow },
                });
            }

            return list.ToArray();
        }

        private CareerSlot TryGetOccupiedCareerSlot(string identityHash, int careerIndex)
        {
            if (_userStore == null || IsNullOrEmpty(identityHash) || careerIndex < 0)
            {
                return null;
            }

            var careers = _userStore.GetCareers(identityHash);
            for (var i = 0; i < careers.Count; i++)
            {
                var slot = careers[i];
                if (slot != null && slot.IsOccupied && slot.Index == careerIndex)
                {
                    return slot;
                }
            }

            return null;
        }

        private bool IsAccountOnline(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return false;
            }

            var social = GetSocialRuntime();
            if (social != null && social.IsAccountOnline(accountId))
            {
                return true;
            }

            return AccountTransportLivenessRegistry.IsOnline(accountId);
        }

        private static bool IsAccountInMission(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return false;
            }

            var participants = MissionRuntimeRegistry.SnapshotParticipants();
            if (participants == null)
            {
                return false;
            }

            for (var i = 0; i < participants.Length; i++)
            {
                if (participants[i].AccountId == accountId)
                {
                    return true;
                }
            }

            return false;
        }

        private static HashSet<Guid> BuildInMissionAccountSet()
        {
            var set = new HashSet<Guid>();
            var participants = MissionRuntimeRegistry.SnapshotParticipants();
            if (participants != null)
            {
                for (var i = 0; i < participants.Length; i++)
                {
                    if (participants[i].AccountId != Guid.Empty)
                    {
                        set.Add(participants[i].AccountId);
                    }
                }
            }
            return set;
        }

        private Dictionary<Guid, HubPresenceRegistry.Participant> BuildParticipantByAccountMap()
        {
            var map = new Dictionary<Guid, HubPresenceRegistry.Participant>();
            if (_hubPresenceRegistry == null)
            {
                return map;
            }

            var participants = _hubPresenceRegistry.SnapshotParticipants();
            if (participants == null)
            {
                return map;
            }

            for (var i = 0; i < participants.Length; i++)
            {
                var p = participants[i];
                if (p == null || p.AccountId == Guid.Empty)
                {
                    continue;
                }

                HubPresenceRegistry.Participant existing;
                if (!map.TryGetValue(p.AccountId, out existing) || CompareParticipantRichness(p, existing) > 0)
                {
                    map[p.AccountId] = p;
                }
            }

            return map;
        }

        private int ResolveActiveCareerIndex(Guid accountId, string identityHash)
        {
            if (_hubPresenceRegistry != null && accountId != Guid.Empty)
            {
                HubPresenceRegistry.Participant participant;
                if (_hubPresenceRegistry.TryGetParticipantForAccount(accountId, out participant) && participant != null)
                {
                    return participant.CareerIndex;
                }
            }

            if (_userStore != null && !IsNullOrEmpty(identityHash))
            {
                try
                {
                    return _userStore.GetLastCareerIndex(identityHash);
                }
                catch
                {
                }
            }

            return 0;
        }

        private string ResolveHubId(Guid accountId, string identityHash, int activeCareerIndex)
        {
            if (_hubPresenceRegistry != null && accountId != Guid.Empty)
            {
                HubPresenceRegistry.Participant participant;
                if (_hubPresenceRegistry.TryGetParticipantForAccount(accountId, out participant)
                    && participant != null
                    && !IsNullOrEmpty(participant.HubId))
                {
                    return participant.HubId;
                }
            }

            var slot = TryGetOccupiedCareerSlot(identityHash, activeCareerIndex);
            return slot != null ? (slot.HubId ?? string.Empty) : string.Empty;
        }

        private string ResolveAccountDisplayName(string identityHash)
        {
            if (_userStore != null && !IsNullOrEmpty(identityHash))
            {
                try
                {
                    var name = _userStore.GetDisplayName(identityHash);
                    if (!IsNullOrEmpty(name))
                    {
                        return name.Trim();
                    }
                }
                catch
                {
                }
            }

            return identityHash ?? string.Empty;
        }

        private string ResolveCharacterName(Guid accountId, HubPresenceRegistry.Participant participant, CareerSlot slot)
        {
            if (participant != null && !IsNullOrEmpty(participant.CharacterName))
            {
                return participant.CharacterName.Trim();
            }

            if (slot != null && !IsNullOrEmpty(slot.CharacterName))
            {
                return slot.CharacterName.Trim();
            }

            if (accountId != Guid.Empty)
            {
                var displayName = ResolveAccountDisplayName(accountId.ToString("D"));
                if (!IsNullOrEmpty(displayName))
                {
                    return displayName;
                }
            }

            return "UnknownCharacter";
        }

        private void LogAdminEvent(object payload)
        {
            if (_logger == null)
            {
                return;
            }

            try
            {
                _logger.LogAdmin(payload);
            }
            catch
            {
            }
        }

        private static int ScoreMatch(string haystack, string needle)
        {
            if (IsNullOrEmpty(haystack) || IsNullOrEmpty(needle))
            {
                return int.MaxValue;
            }

            if (string.Equals(haystack, needle, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (haystack.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 2;
            }

            return int.MaxValue;
        }

        private static int CompareParticipantRichness(HubPresenceRegistry.Participant left, HubPresenceRegistry.Participant right)
        {
            if (left == null && right == null) return 0;
            if (left == null) return -1;
            if (right == null) return 1;
            return ComputeParticipantRichness(left).CompareTo(ComputeParticipantRichness(right));
        }

        private static int ComputeParticipantRichness(HubPresenceRegistry.Participant participant)
        {
            if (participant == null) return -1;
            var score = 0;
            if (!IsNullOrEmpty(participant.CharacterName)) score += 4;
            if (!IsNullOrEmpty(participant.HubId)) score += 2;
            if (!IsNullOrEmpty(participant.CharacterId)) score += 1;
            return score;
        }

        private static string GenerateDeleteAccountPin()
        {
            var bytes = new byte[4];
            DeleteAccountPinRng.GetBytes(bytes);
            var value = ((int)bytes[0] << 24) | ((int)bytes[1] << 16) | ((int)bytes[2] << 8) | bytes[3];
            if (value < 0)
            {
                value = ~value;
            }

            return (value % 10000).ToString("D4", CultureInfo.InvariantCulture);
        }

        private static bool IsFourDigitPin(string value)
        {
            if (value == null || value.Length != 4)
            {
                return false;
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private static string FormatUtcTicksIso(long utcTicks)
        {
            if (utcTicks <= DateTime.MinValue.Ticks)
            {
                return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
            }

            if (utcTicks >= DateTime.MaxValue.Ticks)
            {
                return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
            }

            return new DateTime(utcTicks, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
        }

        private bool TryResolveItemValidationInfo(string itemCode, out bool isValidItemCode, out int itemCategory)
        {
            isValidItemCode = false;
            itemCategory = 0;

            if (IsNullOrEmpty(itemCode))
            {
                return false;
            }

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return false;
            }

            isValidItemCode = data.ValidItemCodes.Contains(itemCode);
            if (!isValidItemCode)
            {
                return true;
            }

            data.ItemCategoryByCode.TryGetValue(itemCode, out itemCategory);
            return true;
        }

        private bool TryResolveVariantCompatibility(int variantId, int itemCategory, out bool variantExists, out bool compatible)
        {
            variantExists = false;
            compatible = false;

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return false;
            }

            HashSet<int> categories;
            if (!data.VariantCompatibleCategories.TryGetValue(variantId, out categories) || categories == null)
            {
                return true;
            }

            variantExists = true;
            compatible = itemCategory > 0 && categories.Contains(itemCategory);
            return true;
        }

        private ItemValidationData GetOrLoadItemValidationData()
        {
            var staticDataDir = _options != null ? _options.StaticDataDir : null;
            if (IsNullOrEmpty(staticDataDir) || !Directory.Exists(staticDataDir))
            {
                return null;
            }

            lock (ItemValidationDataLock)
            {
                if (_itemValidationData != null && string.Equals(_itemValidationDataSourceDir, staticDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _itemValidationData;
                }

                var loaded = LoadItemValidationData(staticDataDir);
                _itemValidationData = loaded;
                _itemValidationDataSourceDir = staticDataDir;
                return loaded;
            }
        }

        private ItemValidationData LoadItemValidationData(string staticDataDir)
        {
            var result = new ItemValidationData();

            try
            {
                var path = Path.Combine(staticDataDir, "metagameplay.json");
                if (!File.Exists(path))
                {
                    return result;
                }

                var json = File.ReadAllText(path);
                if (IsNullOrEmpty(json))
                {
                    return result;
                }

                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = int.MaxValue;
                serializer.RecursionLimit = 100;

                var root = serializer.DeserializeObject(json);
                CollectItemValidationData(root, result);
            }
            catch (Exception ex)
            {
                LogAdminEvent(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "command-item-validation",
                    action = "load-failed",
                    staticDataDir = staticDataDir,
                    error = ex.Message,
                });
            }

            return result;
        }

        private static void CollectItemValidationData(object node, ItemValidationData result)
        {
            if (node == null || result == null)
            {
                return;
            }

            var dict = node as IDictionary;
            if (dict != null)
            {
                var typeName = GetStringValue(dict, "TypeName");
                var idText = GetStringValue(dict, "Id");
                if (!IsNullOrEmpty(typeName)
                    && typeName.IndexOf("ItemDefinition", StringComparison.OrdinalIgnoreCase) >= 0
                    && !IsNullOrEmpty(idText))
                {
                    result.ValidItemCodes.Add(idText);

                    var itemCategory = 0;
                    if (TryGetIntValue(dict, "ItemCategory", out itemCategory)
                        || TryGetIntValue(dict, "ItemCategoryId", out itemCategory)
                        || TryGetIntValue(dict, "ItemTypeId", out itemCategory)
                        || TryGetIntValue(dict, "SkillTreeId", out itemCategory))
                    {
                        result.ItemCategoryByCode[idText] = itemCategory;
                    }
                }

                var hasCompatible = dict.Contains("CompatibleCategories");
                var variantId = 0;
                if (hasCompatible && dict.Contains("Id") && TryGetInt(dict["Id"], out variantId))
                {
                    var compatibleCategories = ToIntSet(dict["CompatibleCategories"]);
                    if (compatibleCategories != null && compatibleCategories.Count > 0)
                    {
                        result.VariantCompatibleCategories[variantId] = compatibleCategories;
                    }
                }

                foreach (DictionaryEntry entry in dict)
                {
                    CollectItemValidationData(entry.Value, result);
                }

                return;
            }

            var array = node as object[];
            if (array != null)
            {
                for (var i = 0; i < array.Length; i++)
                {
                    CollectItemValidationData(array[i], result);
                }
                return;
            }

            var list = node as ArrayList;
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    CollectItemValidationData(list[i], result);
                }
            }
        }

        private bool TryResolveMainCampaignMissionPlan(string missionId, StoryMissionstate targetState, out MainCampaignMissionPlan plan, out string error)
        {
            plan = null;
            error = null;

            if (IsNullOrEmpty(missionId))
            {
                error = "Mission id is required.";
                return false;
            }

            var storyline = GetOrLoadMainCampaignStoryline();
            if (storyline == null || storyline.Chapters == null || storyline.Chapters.Count == 0 || storyline.OrderedMissionIds == null || storyline.OrderedMissionIds.Count == 0)
            {
                error = "Main campaign mission data is unavailable (static-data).";
                return false;
            }

            var missionKey = missionId.Trim();
            int targetOrderedIndex;
            if (!storyline.OrderedIndexByMissionId.TryGetValue(missionKey, out targetOrderedIndex) || targetOrderedIndex < 0)
            {
                error = "Unknown mission '" + missionId + "'.";
                return false;
            }

            int targetChapterIndex;
            if (!storyline.ChapterIndexByMissionId.TryGetValue(missionKey, out targetChapterIndex) || targetChapterIndex < 0 || targetChapterIndex >= storyline.Chapters.Count)
            {
                error = "Unable to resolve chapter for mission '" + missionId + "'.";
                return false;
            }

            var missionStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < storyline.OrderedMissionIds.Count; i++)
            {
                var currentMission = storyline.OrderedMissionIds[i];
                if (IsNullOrEmpty(currentMission))
                {
                    continue;
                }

                if (i < targetOrderedIndex)
                {
                    missionStates[currentMission] = StoryMissionstate.Completed.ToString();
                    continue;
                }

                if (i == targetOrderedIndex)
                {
                    missionStates[currentMission] = targetState.ToString();
                    break;
                }

                break;
            }

            var targetHub = storyline.Chapters[targetChapterIndex] != null ? storyline.Chapters[targetChapterIndex].Hub : null;
            var completedBefore = targetOrderedIndex;
            var clearedAfter = storyline.OrderedMissionIds.Count - targetOrderedIndex - 1;
            if (clearedAfter < 0) clearedAfter = 0;

            plan = new MainCampaignMissionPlan
            {
                TargetMissionId = storyline.OrderedMissionIds[targetOrderedIndex],
                TargetMissionState = targetState.ToString(),
                TargetChapterIndex = targetChapterIndex,
                TargetHub = targetHub,
                CompletedBeforeCount = completedBefore,
                ClearedAfterCount = clearedAfter,
                MissionStates = missionStates,
            };
            return true;
        }

        private MainCampaignStoryline GetOrLoadMainCampaignStoryline()
        {
            var staticDataDir = _options != null ? _options.StaticDataDir : null;
            if (IsNullOrEmpty(staticDataDir) || !Directory.Exists(staticDataDir))
            {
                return null;
            }

            lock (MainCampaignStorylineLock)
            {
                if (_mainCampaignStoryline != null && string.Equals(_mainCampaignStorylineSourceDir, staticDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _mainCampaignStoryline;
                }

                _mainCampaignStoryline = LoadMainCampaignStoryline(staticDataDir);
                _mainCampaignStorylineSourceDir = staticDataDir;
                return _mainCampaignStoryline;
            }
        }

        private static MainCampaignStoryline LoadMainCampaignStoryline(string staticDataDir)
        {
            var metagameplayPath = Path.Combine(staticDataDir, "metagameplay.json");
            if (!File.Exists(metagameplayPath))
            {
                return null;
            }

            object root;
            try
            {
                var json = File.ReadAllText(metagameplayPath);
                if (IsNullOrEmpty(json)) return null;
                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = int.MaxValue;
                serializer.RecursionLimit = 100;
                root = serializer.DeserializeObject(json);
            }
            catch
            {
                return null;
            }

            var components = CoerceObjectArray(root);
            if (components == null || components.Length == 0)
            {
                return null;
            }

            for (var i = 0; i < components.Length; i++)
            {
                var comp = components[i] as IDictionary;
                if (comp == null || !comp.Contains("Storylines") || comp["Storylines"] == null)
                {
                    continue;
                }

                var storylines = CoerceObjectArray(comp["Storylines"]);
                if (storylines == null) continue;

                for (var s = 0; s < storylines.Length; s++)
                {
                    var storylineDict = storylines[s] as IDictionary;
                    if (storylineDict == null) continue;

                    var technicalName = storylineDict.Contains("TechnicalName") ? (storylineDict["TechnicalName"] as string) : null;
                    if (!string.Equals(technicalName, "Main Campaign", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var result = new MainCampaignStoryline();
                    var chapters = CoerceObjectArray(storylineDict.Contains("Chapters") ? storylineDict["Chapters"] : null) ?? new object[0];
                    for (var c = 0; c < chapters.Length; c++)
                    {
                        var chapterDict = chapters[c] as IDictionary;
                        if (chapterDict == null) continue;

                        var chapter = new MainCampaignChapter
                        {
                            Index = c,
                            Hub = chapterDict.Contains("Hub") ? (chapterDict["Hub"] as string) : null,
                        };

                        var missionRefs = CoerceObjectArray(chapterDict.Contains("RequiredMissionsForNextChapter") ? chapterDict["RequiredMissionsForNextChapter"] : null);
                        if (missionRefs != null)
                        {
                            for (var m = 0; m < missionRefs.Length; m++)
                            {
                                var missionRef = missionRefs[m] as IDictionary;
                                var missionId = missionRef != null && missionRef.Contains("Mission") ? (missionRef["Mission"] as string) : null;
                                if (IsNullOrEmpty(missionId)) continue;

                                if (!result.ChapterIndexByMissionId.ContainsKey(missionId))
                                {
                                    result.ChapterIndexByMissionId[missionId] = c;
                                }
                                if (!result.OrderedIndexByMissionId.ContainsKey(missionId))
                                {
                                    result.OrderedIndexByMissionId[missionId] = result.OrderedMissionIds.Count;
                                    result.OrderedMissionIds.Add(missionId);
                                }
                            }
                        }

                        var sideMissionRefs = CoerceObjectArray(chapterDict.Contains("SideMissions") ? chapterDict["SideMissions"] : null);
                        if (sideMissionRefs != null)
                        {
                            for (var sm = 0; sm < sideMissionRefs.Length; sm++)
                            {
                                var sideMissionRef = sideMissionRefs[sm] as IDictionary;
                                var sideMissionId = sideMissionRef != null && sideMissionRef.Contains("Mission") ? (sideMissionRef["Mission"] as string) : null;
                                if (IsNullOrEmpty(sideMissionId)) continue;

                                result.SideMissionIds.Add(sideMissionId);
                                if (!result.ChapterIndexByMissionId.ContainsKey(sideMissionId))
                                {
                                    result.ChapterIndexByMissionId[sideMissionId] = c;
                                }
                                if (!result.OrderedIndexByMissionId.ContainsKey(sideMissionId))
                                {
                                    result.OrderedIndexByMissionId[sideMissionId] = result.OrderedMissionIds.Count;
                                    result.OrderedMissionIds.Add(sideMissionId);
                                }
                            }
                        }

                        result.Chapters.Add(chapter);
                    }

                    return result;
                }
            }

            return null;
        }

        private static object[] CoerceObjectArray(object raw)
        {
            if (raw == null) return null;
            var rootDict = raw as IDictionary;
            if (rootDict != null && rootDict.Contains("Components") && rootDict["Components"] != null)
            {
                raw = rootDict["Components"];
            }
            var arr = raw as object[];
            if (arr != null) return arr;
            var list = raw as ArrayList;
            if (list == null) return null;
            var copy = new object[list.Count];
            list.CopyTo(copy);
            return copy;
        }

        private static string GetStringValue(IDictionary dict, string key)
        {
            if (dict == null || IsNullOrEmpty(key) || !dict.Contains(key) || dict[key] == null) return null;
            return dict[key] as string;
        }

        private static bool TryGetIntValue(IDictionary dict, string key, out int value)
        {
            value = 0;
            if (dict == null || IsNullOrEmpty(key) || !dict.Contains(key)) return false;
            return TryGetInt(dict[key], out value);
        }

        private static bool TryGetInt(object rawValue, out int value)
        {
            value = 0;
            if (rawValue == null) return false;
            if (rawValue is int) { value = (int)rawValue; return true; }
            if (rawValue is long)
            {
                var l = (long)rawValue;
                if (l < int.MinValue || l > int.MaxValue) return false;
                value = (int)l;
                return true;
            }
            if (rawValue is double)
            {
                var d = (double)rawValue;
                if (d < int.MinValue || d > int.MaxValue) return false;
                value = (int)d;
                return true;
            }
            if (rawValue is decimal)
            {
                var dec = (decimal)rawValue;
                if (dec < int.MinValue || dec > int.MaxValue) return false;
                value = (int)dec;
                return true;
            }
            var asString = rawValue as string;
            return !IsNullOrEmpty(asString) && int.TryParse(asString, out value);
        }

        private static HashSet<int> ToIntSet(object raw)
        {
            var result = new HashSet<int>();
            if (raw == null) return result;
            var arr = raw as object[];
            if (arr != null)
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    int value;
                    if (TryGetInt(arr[i], out value)) result.Add(value);
                }
                return result;
            }
            var list = raw as ArrayList;
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    int value;
                    if (TryGetInt(list[i], out value)) result.Add(value);
                }
            }
            return result;
        }

        private static bool TryParseGuid(string value, out Guid parsed)
        {
            parsed = Guid.Empty;
            if (IsNullOrEmpty(value)) return false;
            try
            {
                parsed = new Guid(value);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsNullOrEmpty(string value)
        {
            return string.IsNullOrEmpty(value);
        }

        public sealed class CommandActionResult
        {
            public bool Success;
            public string Message;
            public Dictionary<string, object> Data;

            public static CommandActionResult Ok(string message, Dictionary<string, object> data)
            {
                return new CommandActionResult
                {
                    Success = true,
                    Message = message ?? string.Empty,
                    Data = data,
                };
            }

            public static CommandActionResult Fail(string message)
            {
                return new CommandActionResult
                {
                    Success = false,
                    Message = message ?? "Command failed.",
                    Data = null,
                };
            }
        }

        public sealed class DeleteAccountPinIssue
        {
            public string Pin;
            public DateTime ExpiresUtc;
        }

        private sealed class PendingDeleteAccountPin
        {
            public string Pin;
            public DateTime CreatedUtc;
            public DateTime ExpiresUtc;
        }

        private sealed class PlayerSearchCandidate
        {
            public Guid AccountId;
            public string IdentityHash;
            public string DisplayName;
            public string ActiveCharacterName;
            public int ActiveCareerIndex;
            public int CareerSlotLimit;
            public int OccupiedCareerCount;
            public bool IsOnline;
            public bool InMission;
            public string HubId;
            public int Bucket;
            public string BucketLabel;
            public int MatchScore;
            public bool IsSelf;
            public string[] MatchedCharacterNames;
        }

        private sealed class ItemValidationData
        {
            public readonly HashSet<string> ValidItemCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ItemCategoryByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<int, HashSet<int>> VariantCompatibleCategories = new Dictionary<int, HashSet<int>>();
        }

        private sealed class MainCampaignStoryline
        {
            public readonly List<MainCampaignChapter> Chapters = new List<MainCampaignChapter>();
            public readonly List<string> OrderedMissionIds = new List<string>();
            public readonly Dictionary<string, int> OrderedIndexByMissionId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ChapterIndexByMissionId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> SideMissionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class MainCampaignChapter
        {
            public int Index;
            public string Hub;
        }

        private sealed class MainCampaignMissionPlan
        {
            public string TargetMissionId;
            public string TargetMissionState;
            public int TargetChapterIndex;
            public string TargetHub;
            public int CompletedBeforeCount;
            public int ClearedAfterCount;
            public Dictionary<string, string> MissionStates;
        }
    }
}
