using System;
using System.Collections.Generic;
using System.Globalization;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay.Changes;
using Shadowrun.LocalService.Core.Metagameplay;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Protocols;

namespace Shadowrun.LocalService.Core.Commands
{
    public sealed partial class ServerCommandService
    {
        public CommandActionResult SubmitBugReport(Guid callerAccountId, string channel, string message, string contextNote, string source)
        {
            if (callerAccountId == Guid.Empty)
            {
                return CommandActionResult.Fail(400, "Unable to resolve active account.");
            }

            var trimmed = TruncateTrimmed(message, MaxBugMessageLength);
            if (IsNullOrEmpty(trimmed))
            {
                return CommandActionResult.Fail(400, "Bug report message is required.");
            }

            var safeChannel = TruncateTrimmed(channel, MaxBugChannelLength);
            var safeContext = TruncateTrimmed(contextNote, MaxBugContextNoteLength);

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
                channel = safeChannel,
                contextNote = safeContext,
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
                return CommandActionResult.Fail(503, "Unable to resolve active account.");
            }

            var identityHash = callerAccountId.ToString("D");
            string normalizedDisplayName;
            string errorMessage;
            if (!_userStore.TrySetDisplayName(identityHash, requestedDisplayName, out normalizedDisplayName, out errorMessage))
            {
                return CommandActionResult.Fail(400, IsNullOrEmpty(errorMessage) ? "Unable to update account display name." : errorMessage);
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
                return CommandActionResult.Fail(503, "Unable to resolve active account.");
            }

            var identityHash = callerAccountId.ToString("D");
            var careerIndex = requestedCareerIndex.HasValue
                ? requestedCareerIndex.Value
                : ResolveActiveCareerIndex(callerAccountId, identityHash);

            if (careerIndex < 0)
            {
                return CommandActionResult.Fail(400, "careerIndex must be a non-negative integer.");
            }

            return ResetSkillsInternal(callerAccountId, callerAccountId, careerIndex, bypassCooldown, source, false);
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
                    FailedAttempts = 0,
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
                    pending.FailedAttempts++;
                    if (pending.FailedAttempts >= DeleteAccountPinMaxFailedAttempts)
                    {
                        _deleteAccountPinsByAccountId.Remove(accountId);
                        message = "Too many invalid PIN attempts. That PIN has been invalidated; request a new PIN.";
                    }
                    else
                    {
                        message = "Invalid account deletion PIN.";
                    }
                    return false;
                }

                _deleteAccountPinsByAccountId.Remove(accountId);
                return true;
            }
        }

        public bool ExecuteConfirmedAccountDeletion(Guid accountId, string identityHash, string connectionHash, string source, out string errorMessage)
        {
            errorMessage = null;
            if (accountId == Guid.Empty || IsNullOrEmpty(identityHash))
            {
                errorMessage = "Unable to resolve active account.";
                return false;
            }

            AccountConnectionTerminator.TerminationResult termination = null;
            AccountTransportLivenessRegistry.AccountLivenessSnapshot previousLiveness;
            AccountDeletionResult deletionResult = null;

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

            return success;
        }

        private CommandActionResult ResetSkillsInternal(
            Guid callerAccountId,
            Guid targetAccountId,
            int careerIndex,
            bool bypassCooldown,
            string source,
            bool logAdminAudit)
        {
            if (IsTargetActiveCareerInMission(targetAccountId, careerIndex))
            {
                return CommandActionResult.Fail(409, "Cannot reset skills for a character that is currently in an active mission.");
            }

            var identityHash = targetAccountId.ToString("D");
            var nowTicks = DateTime.UtcNow.Ticks;

            var refundedKarma = 0;
            var nextAllowedResetUtc = string.Empty;
            var failureStatus = 0;
            string failureMessage = null;
            CareerSlot updatedSlot;

            var mutated = _userStore.TryMutateOccupiedCareer(identityHash, careerIndex, delegate (CareerSlot slot)
            {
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
                    failureStatus = 409;
                    failureMessage = "Skill reset is on cooldown until " + FormatUtcTicksIso(nextAllowedTicks) + ".";
                    return false;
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
                    failureStatus = 500;
                    failureMessage = "Unable to reset skill tree.";
                    return false;
                }

                refundedKarma = result.KarmaRefunded;
                if (!bypassCooldown)
                {
                    slot.LastResetSkillsUtcTicks = nowTicks;
                    nextAllowedTicks = nowTicks > long.MaxValue - ResetSkillsCooldownTicks
                        ? long.MaxValue
                        : nowTicks + ResetSkillsCooldownTicks;
                    nextAllowedResetUtc = FormatUtcTicksIso(nextAllowedTicks);
                }

                return true;
            }, out updatedSlot);

            if (!mutated || updatedSlot == null)
            {
                if (!IsNullOrEmpty(failureMessage))
                {
                    return CommandActionResult.Fail(failureStatus > 0 ? failureStatus : 400, failureMessage);
                }
                return CommandActionResult.Fail(404, "Target character slot " + careerIndex.ToString(CultureInfo.InvariantCulture) + " does not exist.");
            }

            var pushedLive = EnqueueCareerPush(
                targetAccountId,
                careerIndex,
                CharacterStatePushPaths.Wallet | CharacterStatePushPaths.MetaSnapshot | CharacterStatePushPaths.CareerSummaries);

            var charName = !IsNullOrEmpty(updatedSlot.CharacterName) ? updatedSlot.CharacterName.Trim() : "UnknownCharacter";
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
                { "karma", updatedSlot.Karma },
                { "spentKarma", updatedSlot.SpentKarma },
                { "nextAllowedResetUtc", nextAllowedResetUtc },
                { "pushedLive", pushedLive },
            });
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
    }
}
