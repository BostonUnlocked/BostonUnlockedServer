using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Protocols;

namespace Shadowrun.LocalService.Core.Commands
{
    public sealed partial class ServerCommandService
    {
        public const int ResetSkillsCooldownDays = 28;
        public const long ResetSkillsCooldownTicks = 28L * 24L * 60L * 60L * 10000000L;
        public const int DeleteAccountPinExpiryMinutes = 10;
        public const int DeleteAccountPinMaxFailedAttempts = 5;
        public const int MaxBugMessageLength = 2000;
        public const int MaxBugChannelLength = 64;
        public const int MaxBugContextNoteLength = 512;
        public const int MaxAnnouncementLength = 1000;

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
        private readonly object _extendedRuntimeLock = new object();
        private IExtendedMissionRuntimeBridge _extendedMissionRuntime;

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
            _chatAdminOpenMode = _adminConfig != null
                && _adminConfig.LoadSucceeded
                && CheatAuthorizationPolicy.ResolveAdminOpenMode(_adminConfig.AdminAccountIds);
            _allowInsecureOpenAdminApi = options != null && options.AllowInsecureOpenAdminApi;
        }

        public void AttachSocialRuntime(ISocialRuntimeBridge socialRuntime)
        {
            lock (_socialRuntimeLock)
            {
                _socialRuntime = socialRuntime;
            }
        }

        public void AttachExtendedMissionRuntime(IExtendedMissionRuntimeBridge extendedRuntime)
        {
            lock (_extendedRuntimeLock)
            {
                _extendedMissionRuntime = extendedRuntime;
            }
        }

        public IExtendedMissionRuntimeBridge GetExtendedMissionRuntime()
        {
            lock (_extendedRuntimeLock)
            {
                return _extendedMissionRuntime;
            }
        }

        public bool RequireAdminForExtendedFeatures
        {
            get { return _options == null || _options.RequireAdminForExtendedFeatures; }
        }

        public bool IsExtendedFeatureAuthorized(Guid callerAccountId, SessionAuthMethod authMethod, string featureName, out string denyReason)
        {
            denyReason = null;

            if (callerAccountId == Guid.Empty)
            {
                denyReason = "Missing or invalid authenticated account.";
                return false;
            }

            if (!IsCredentialVerifiedSession(authMethod))
            {
                denyReason = "Extended features require a credential-verified session.";
                return false;
            }

            if (RequireAdminForExtendedFeatures)
            {
                string adminDeny;
                if (!IsHttpAdminAuthorized(callerAccountId, authMethod, out adminDeny))
                {
                    denyReason = !string.IsNullOrEmpty(adminDeny)
                        ? adminDeny
                        : "Extended features are currently restricted to administrators.";
                    return false;
                }
            }

            var capSnap = ClientCapabilityRegistry.Shared.GetSnapshot(callerAccountId);
            if (capSnap.ClientKind != ClientKind.BostonRecompiled)
            {
                denyReason = "This feature requires the Boston Recompiled client.";
                return false;
            }

            if (!string.IsNullOrEmpty(featureName) && !capSnap.HasCapability(featureName))
            {
                denyReason = string.Format("Client does not advertise required capability '{0}'.", featureName);
                return false;
            }

            return true;
        }

        public bool IsAccountAllowedToBeSpectated(Guid targetAccountId)
        {
            if (targetAccountId == Guid.Empty || _userStore == null)
            {
                return true;
            }

            try
            {
                var info = _userStore.GetPlayerInfo(targetAccountId.ToString("D"), "SRO");
                string raw;
                if (info != null && info.TryGetValue("AllowSpectate", out raw) && !string.IsNullOrEmpty(raw))
                {
                    return !string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(raw.Trim(), "0", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
            }

            return true;
        }

        public Dictionary<string, object> SetAllowFriendsToSpectate(Guid callerAccountId, bool allow)
        {
            if (callerAccountId == Guid.Empty || _userStore == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "InvalidAccount" },
                    { "message", "Unable to update spectate preference." },
                };
            }

            var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            updates["AllowSpectate"] = allow ? "True" : "False";
            _userStore.SetPlayerInfo(callerAccountId.ToString("D"), "SRO", updates);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "allowFriendsToSpectate", allow },
            };
        }

        public Dictionary<string, object> GetPartyCapabilities(Guid callerAccountId)
        {
            var social = GetSocialRuntime();
            var members = social != null ? (social.GetGroupMemberAccountIds(callerAccountId) ?? new Guid[0]) : new Guid[0];
            if (members.Length == 0 && callerAccountId != Guid.Empty)
            {
                members = new[] { callerAccountId };
            }

            var eval = ClientCapabilityRegistry.Shared.EvaluateParty(members, null);
            var memberList = new List<object>();
            var legacyList = new List<string>();
            for (var i = 0; i < eval.MemberAccountIds.Length; i++)
            {
                var mid = eval.MemberAccountIds[i];
                var snap = ClientCapabilityRegistry.Shared.GetSnapshot(mid);
                var isLegacy = snap.ClientKind != ClientKind.BostonRecompiled;
                if (isLegacy)
                {
                    legacyList.Add(mid.ToString("D"));
                }
                memberList.Add(new Dictionary<string, object>
                {
                    { "accountId", mid.ToString("D") },
                    { "displayName", ResolveAccountDisplayName(mid.ToString("D")) },
                    { "clientKind", snap.ClientKind.ToString() },
                    { "clientVersion", snap.ClientVersion ?? string.Empty },
                    { "isLegacy", isLegacy },
                    { "capabilities", snap.Capabilities ?? new string[0] },
                });
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "allNewClients", eval.AllNewClients },
                { "memberCount", eval.MemberAccountIds.Length },
                { "legacyMemberAccountIds", legacyList.ToArray() },
                { "members", memberList.ToArray() },
                {
                    "featuresAllowed",
                    new Dictionary<string, object>
                    {
                        { ExtendedFeatureNames.Spectate, ClientCapabilityRegistry.Shared.HasCapability(callerAccountId, ExtendedFeatureNames.Spectate) },
                        { ExtendedFeatureNames.Adversarial, ClientCapabilityRegistry.Shared.EvaluateParty(members, ExtendedFeatureNames.Adversarial).Allowed },
                        { ExtendedFeatureNames.GameMaster, ClientCapabilityRegistry.Shared.EvaluateParty(members, ExtendedFeatureNames.GameMaster).Allowed },
                        { ExtendedFeatureNames.CustomLevels, ClientCapabilityRegistry.Shared.EvaluateParty(members, ExtendedFeatureNames.CustomLevels).Allowed },
                    }
                },
            };
        }

        public bool AreAccountsFriends(Guid accountIdA, Guid accountIdB)
        {
            var social = GetSocialRuntime();
            return social != null && social.AreFriends(accountIdA, accountIdB);
        }

        public Guid[] GetFriendAccountIds(Guid accountId)
        {
            var social = GetSocialRuntime();
            return social != null ? (social.GetFriendAccountIds(accountId) ?? new Guid[0]) : new Guid[0];
        }

        public Guid[] GetPartyMemberAccountIds(Guid accountId)
        {
            var social = GetSocialRuntime();
            return social != null ? (social.GetGroupMemberAccountIds(accountId) ?? new Guid[0]) : new Guid[0];
        }

        public string GetAccountDisplayName(Guid accountId)
        {
            return accountId != Guid.Empty ? ResolveAccountDisplayName(accountId.ToString("D")) : string.Empty;
        }

        public bool IsAccountAdminById(Guid accountId)
        {
            if (accountId == Guid.Empty || _adminConfig == null || !_adminConfig.LoadSucceeded)
            {
                return false;
            }
            return CheatAuthorizationPolicy.IsHttpAdminAuthorized(accountId, _adminConfig, _allowInsecureOpenAdminApi);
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
            if (_adminConfig == null || !_adminConfig.LoadSucceeded)
            {
                return false;
            }

            return CheatAuthorizationPolicy.IsAccountAuthorized(
                accountId,
                _adminConfig.AdminAccountIds,
                _chatAdminOpenMode);
        }

        public static bool IsCredentialVerifiedSession(SessionAuthMethod authMethod)
        {
            return authMethod == SessionAuthMethod.CliffhangerPassword
                || authMethod == SessionAuthMethod.WebGatewaySteamOpenId;
        }

        public bool IsHttpAdminAuthorized(Guid accountId, SessionAuthMethod authMethod, out string denyReason)
        {
            denyReason = null;

            if (accountId == Guid.Empty)
            {
                denyReason = "Missing or invalid authenticated account.";
                return false;
            }

            if (!IsCredentialVerifiedSession(authMethod))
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
            var slotLimit = _userStore != null
                ? _userStore.GetCareerSlotLimit(identityHash)
                : LocalUserStore.GetDefaultCareerSlotLimit();
            var isOnline = IsAccountOnline(callerAccountId);
            var inMission = isOnline && IsAccountInMission(callerAccountId);
            var careers = BuildCareerDtosForAccount(callerAccountId, identityHash, activeCareerIndex, inMission);

            var clientCapSnap = ClientCapabilityRegistry.Shared.GetSnapshot(callerAccountId);
            var extEnabled = clientCapSnap.ClientKind == ClientKind.BostonRecompiled
                && (!RequireAdminForExtendedFeatures || isAdmin);
            var grantedFeatures = extEnabled
                ? (clientCapSnap.Capabilities ?? new string[0])
                : new string[0];
            var allowSpectate = IsAccountAllowedToBeSpectated(callerAccountId);

            return new Dictionary<string, object>
            {
                { "accountId", identityHash },
                { "displayName", displayName },
                { "isAdmin", isAdmin },
                { "adminDenyReason", isAdmin ? string.Empty : (denyReason ?? string.Empty) },
                { "authMethod", authMethod.ToString() },
                { "activeCareerIndex", activeCareerIndex },
                { "careerSlotLimit", slotLimit },
                { "isOnline", isOnline },
                { "inMission", inMission },
                { "allowFriendsToSpectate", allowSpectate },
                {
                    "extendedFeatures",
                    new Dictionary<string, object>
                    {
                        { "enabled", extEnabled },
                        { "requireAdmin", RequireAdminForExtendedFeatures },
                        { "clientKind", clientCapSnap.ClientKind.ToString() },
                        { "clientVersion", clientCapSnap.ClientVersion ?? string.Empty },
                        { "features", grantedFeatures },
                    }
                },
                { "careers", careers },
                { "serverTimeUtc", RequestLogger.UtcNowIso() },
            };
        }

        private bool IsTargetActiveCareerInMission(Guid targetAccountId, int careerIndex)
        {
            if (targetAccountId == Guid.Empty || careerIndex < 0)
            {
                return false;
            }

            if (!IsAccountOnline(targetAccountId) || !IsAccountInMission(targetAccountId))
            {
                return false;
            }

            var activeIndex = ResolveActiveCareerIndex(targetAccountId, targetAccountId.ToString("D"));
            return careerIndex == activeIndex;
        }

        private bool EnqueueCareerPush(Guid targetAccountId, int modifiedCareerIndex, CharacterStatePushPaths activeCareerPaths)
        {
            if (targetAccountId == Guid.Empty || _characterStatePushBroker == null)
            {
                return false;
            }

            var liveness = AccountTransportLivenessRegistry.Evaluate(targetAccountId);
            if (liveness.APlayConnections <= 0)
            {
                return false;
            }

            var identityHash = targetAccountId.ToString("D");
            var activeCareerIndex = ResolveActiveCareerIndex(targetAccountId, identityHash);
            if (modifiedCareerIndex == activeCareerIndex)
            {
                _characterStatePushBroker.EnqueueForCareer(targetAccountId, modifiedCareerIndex, activeCareerPaths);
            }
            else
            {
                _characterStatePushBroker.Enqueue(targetAccountId, CharacterStatePushPaths.CareerSummaries);
            }

            return true;
        }

        private bool EnqueueAccountCareerSummariesPush(Guid targetAccountId)
        {
            if (targetAccountId == Guid.Empty || _characterStatePushBroker == null)
            {
                return false;
            }

            var liveness = AccountTransportLivenessRegistry.Evaluate(targetAccountId);
            if (liveness.APlayConnections <= 0)
            {
                return false;
            }

            _characterStatePushBroker.Enqueue(targetAccountId, CharacterStatePushPaths.CareerSummaries);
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

        private static string TruncateTrimmed(string value, int maxLength)
        {
            if (value == null) return string.Empty;
            var trimmed = value.Trim();
            if (maxLength > 0 && trimmed.Length > maxLength)
            {
                return trimmed.Substring(0, maxLength);
            }
            return trimmed;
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
            public int StatusCode;
            public string Message;
            public Dictionary<string, object> Data;

            public static CommandActionResult Ok(string message, Dictionary<string, object> data)
            {
                return new CommandActionResult
                {
                    Success = true,
                    StatusCode = 200,
                    Message = message ?? string.Empty,
                    Data = data,
                };
            }

            public static CommandActionResult Fail(string message)
            {
                return Fail(400, message);
            }

            public static CommandActionResult Fail(int statusCode, string message)
            {
                return new CommandActionResult
                {
                    Success = false,
                    StatusCode = statusCode > 0 ? statusCode : 400,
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
            public int FailedAttempts;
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
            public readonly Dictionary<string, string> CanonicalItemCodeByCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ItemCategoryByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<int, HashSet<int>> VariantCompatibleCategories = new Dictionary<int, HashSet<int>>();
        }

        internal sealed class MainCampaignStoryline
        {
            public readonly List<MainCampaignChapter> Chapters = new List<MainCampaignChapter>();
            public readonly List<string> OrderedMissionIds = new List<string>();
            public readonly Dictionary<string, int> OrderedIndexByMissionId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ChapterIndexByMissionId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> SideMissionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        internal sealed class MainCampaignChapter
        {
            public int Index;
            public string Hub;
        }

        internal sealed class MainCampaignMissionPlan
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
