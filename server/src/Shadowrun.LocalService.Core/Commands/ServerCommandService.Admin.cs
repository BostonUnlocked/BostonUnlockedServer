using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Protocols;

namespace Shadowrun.LocalService.Core.Commands
{
    public sealed partial class ServerCommandService
    {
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
            var trimmed = TruncateTrimmed(message, MaxAnnouncementLength);
            if (IsNullOrEmpty(trimmed))
            {
                return CommandActionResult.Fail(400, "Announcement message is required.");
            }

            var social = GetSocialRuntime();
            if (social == null)
            {
                return CommandActionResult.Fail(503, "Chat service is unavailable.");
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
                return CommandActionResult.Fail(503, "Unable to resolve active account.");
            }

            if (IsNullOrEmpty(missionId))
            {
                return CommandActionResult.Fail(400, "Mission id is required.");
            }

            var identityHash = callerAccountId.ToString("D");
            var careerIndex = requestedCareerIndex.HasValue
                ? requestedCareerIndex.Value
                : ResolveActiveCareerIndex(callerAccountId, identityHash);

            if (careerIndex < 0)
            {
                return CommandActionResult.Fail(400, "careerIndex must be a non-negative integer.");
            }

            if (IsTargetActiveCareerInMission(callerAccountId, careerIndex))
            {
                return CommandActionResult.Fail(409, "Cannot change campaign mission state while that character is in an active mission.");
            }

            MainCampaignMissionPlan plan;
            string resolveError;
            if (!TryResolveMainCampaignMissionPlan(missionId.Trim(), targetState, out plan, out resolveError) || plan == null)
            {
                var status = !IsNullOrEmpty(resolveError) && resolveError.IndexOf("unavailable", StringComparison.OrdinalIgnoreCase) >= 0 ? 503 : 400;
                return CommandActionResult.Fail(status, IsNullOrEmpty(resolveError) ? ("Unknown mission '" + missionId + "'.") : resolveError);
            }

            CareerSlot updatedSlot;
            var mutated = _userStore.TryMutateOccupiedCareer(identityHash, careerIndex, delegate (CareerSlot slot)
            {
                slot.MainCampaignCurrentChapter = plan.TargetChapterIndex;
                slot.MainCampaignMissionStates = new Dictionary<string, string>(plan.MissionStates, StringComparer.OrdinalIgnoreCase);
                slot.MainCampaignInteractedNpcs = new List<string>();
                if (!IsNullOrEmpty(plan.TargetHub))
                {
                    slot.HubId = plan.TargetHub;
                }
                return true;
            }, out updatedSlot);

            if (!mutated || updatedSlot == null)
            {
                return CommandActionResult.Fail(404, "Character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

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
            if (targetAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail(400, "AccountId must be a valid GUID.");
            }

            if (_userStore == null)
            {
                return CommandActionResult.Fail(503, "Persistence service is unavailable.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail(404, "Target account not found.");
            }

            int appliedLimit;
            string message;
            if (!_userStore.TrySetCareerSlotLimit(identityHash, slotLimit, out appliedLimit, out message))
            {
                return CommandActionResult.Fail(400, IsNullOrEmpty(message) ? "Unable to update career slot count." : message);
            }

            var pushedLive = EnqueueAccountCareerSummariesPush(targetAccountId);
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
            if (targetAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail(400, "AccountId must be a valid GUID.");
            }

            if (_userStore == null)
            {
                return CommandActionResult.Fail(503, "Persistence service is unavailable.");
            }

            if (!karma.HasValue && !nuyen.HasValue)
            {
                return CommandActionResult.Fail(400, "At least one of karma or nuyen must be provided.");
            }

            if ((karma.HasValue && karma.Value < 0) || (nuyen.HasValue && nuyen.Value < 0))
            {
                return CommandActionResult.Fail(400, "Karma and nuyen values must be non-negative integers.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail(404, "Target account not found.");
            }

            if (IsTargetActiveCareerInMission(targetAccountId, careerIndex))
            {
                return CommandActionResult.Fail(409, "Cannot modify karma or nuyen while that character is in an active mission.");
            }

            var previousKarma = 0;
            var previousNuyen = 0;
            CareerSlot updatedSlot;
            var mutated = _userStore.TryMutateOccupiedCareer(identityHash, careerIndex, delegate (CareerSlot slot)
            {
                previousKarma = slot.Karma;
                previousNuyen = slot.Nuyen;
                if (karma.HasValue) slot.Karma = karma.Value;
                if (nuyen.HasValue) slot.Nuyen = nuyen.Value;
                return true;
            }, out updatedSlot);

            if (!mutated || updatedSlot == null)
            {
                return CommandActionResult.Fail(404, "Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Wallet | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(updatedSlot.CharacterName) ? updatedSlot.CharacterName.Trim() : "UnknownCharacter";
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
                karma = updatedSlot.Karma,
                previousNuyen = previousNuyen,
                nuyen = updatedSlot.Nuyen,
                pushedLive = pushedLive,
                success = true,
            });

            var parts = new List<string>();
            if (karma.HasValue) parts.Add("karma=" + updatedSlot.Karma.ToString(CultureInfo.InvariantCulture));
            if (nuyen.HasValue) parts.Add("nuyen=" + updatedSlot.Nuyen.ToString(CultureInfo.InvariantCulture));

            return CommandActionResult.Ok(
                "Updated " + string.Join(", ", parts.ToArray()) + " for " + charName
                + " (slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + ")"
                + (pushedLive ? " - synced live." : " - saved for next login."),
                new Dictionary<string, object>
                {
                    { "accountId", identityHash },
                    { "careerIndex", careerIndex },
                    { "karma", updatedSlot.Karma },
                    { "nuyen", updatedSlot.Nuyen },
                    { "pushedLive", pushedLive },
                });
        }

        public CommandActionResult ResetCharacterSkillsAsAdmin(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            string source)
        {
            if (targetAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail(400, "AccountId must be a valid GUID.");
            }

            if (_userStore == null)
            {
                return CommandActionResult.Fail(503, "Persistence service is unavailable.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail(404, "Target account not found.");
            }

            return ResetSkillsInternal(callerAccountId, targetAccountId, careerIndex, true, source, true);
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
            if (targetAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail(400, "AccountId must be a valid GUID.");
            }

            if (_userStore == null)
            {
                return CommandActionResult.Fail(503, "Persistence service is unavailable.");
            }

            var trimmedCode = itemCode != null ? itemCode.Trim() : string.Empty;
            if (IsNullOrEmpty(trimmedCode))
            {
                return CommandActionResult.Fail(400, "Item code is required.");
            }

            if (count < 1 || count > 99)
            {
                return CommandActionResult.Fail(400, "Count must be between 1 and 99.");
            }

            var identityHash = targetAccountId.ToString("D");
            if (!_userStore.AccountExists(identityHash))
            {
                return CommandActionResult.Fail(404, "Target account not found.");
            }

            if (IsTargetActiveCareerInMission(targetAccountId, careerIndex))
            {
                return CommandActionResult.Fail(409, "Cannot add items to a character that is currently in an active mission.");
            }

            bool isValidItemCode;
            string canonicalItemCode;
            int itemCategory;
            if (!TryResolveItemValidationInfo(trimmedCode, out isValidItemCode, out canonicalItemCode, out itemCategory))
            {
                return CommandActionResult.Fail(503, "Unable to validate item data from static-data.");
            }

            if (!isValidItemCode || IsNullOrEmpty(canonicalItemCode))
            {
                return CommandActionResult.Fail(400, "Unknown item code '" + trimmedCode + "'.");
            }

            var appliedVariant = -1;
            var quality = 0;
            if (variantValue.HasValue)
            {
                appliedVariant = variantValue.Value;
                if (appliedVariant < 2 || appliedVariant > 405)
                {
                    return CommandActionResult.Fail(400, "Variant must be between 2 and 405.");
                }

                quality = appliedVariant <= 319 ? 1 : 2;
                if (itemCategory <= 0)
                {
                    return CommandActionResult.Fail(400, "Item '" + canonicalItemCode + "' does not expose an item category for variant compatibility checks.");
                }

                bool variantExists;
                bool isCompatible;
                if (!TryResolveVariantCompatibility(appliedVariant, itemCategory, out variantExists, out isCompatible))
                {
                    return CommandActionResult.Fail(503, "Unable to validate variant compatibility from static-data.");
                }

                if (!variantExists)
                {
                    return CommandActionResult.Fail(400, "Unknown variant id '" + appliedVariant.ToString(CultureInfo.InvariantCulture) + "'.");
                }

                if (!isCompatible)
                {
                    return CommandActionResult.Fail(400, "Variant " + appliedVariant.ToString(CultureInfo.InvariantCulture) + " is not compatible with item category " + itemCategory.ToString(CultureInfo.InvariantCulture) + ".");
                }
            }

            var possessionKey = canonicalItemCode + "|" + quality.ToString(CultureInfo.InvariantCulture) + "|" + appliedVariant.ToString(CultureInfo.InvariantCulture);
            CareerSlot updatedSlot;
            var mutated = _userStore.TryMutateOccupiedCareer(identityHash, careerIndex, delegate (CareerSlot slot)
            {
                if (slot.ItemPossessions == null)
                {
                    slot.ItemPossessions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                }

                int existing;
                if (!slot.ItemPossessions.TryGetValue(possessionKey, out existing) || existing < 0)
                {
                    existing = 0;
                }

                int next;
                try
                {
                    next = checked(existing + count);
                }
                catch
                {
                    next = int.MaxValue;
                }

                slot.ItemPossessions[possessionKey] = next;
                return true;
            }, out updatedSlot);

            if (!mutated || updatedSlot == null)
            {
                return CommandActionResult.Fail(404, "Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Inventory | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(updatedSlot.CharacterName) ? updatedSlot.CharacterName.Trim() : "UnknownCharacter";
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
                itemCode = canonicalItemCode,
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
                "Added " + count.ToString(CultureInfo.InvariantCulture) + "x " + canonicalItemCode + variantSuffix
                + " to " + charName + " (slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + ")"
                + (pushedLive ? " - synced live." : " - saved for next login."),
                new Dictionary<string, object>
                {
                    { "accountId", identityHash },
                    { "careerIndex", careerIndex },
                    { "itemCode", canonicalItemCode },
                    { "appliedVariant", appliedVariant },
                    { "quality", quality },
                    { "count", count },
                    { "pushedLive", pushedLive },
                });
        }
    }
}
